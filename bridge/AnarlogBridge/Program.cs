using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Anarlog bridge: translates Anarlog's Deepgram-compatible Custom STT calls
// (POST /v1/listen with audio bytes) into TypeWhisper Windows HTTP API calls
// (POST /v1/transcribe), so Anarlog transcribes with the model already loaded
// in TypeWhisper (Pianissimo NO or Qwen3/Rumble). Batch only: Rumble and
// Pianissimo have no streaming mode, so Anarlog transcribes after recording.
//
// Configuration (environment variables):
//   ANARLOG_BRIDGE_PORT          listen port (default 8731, loopback only)
//   ANARLOG_BRIDGE_DEFAULT       default backend: pianissimo (default) or rumble
//   ANARLOG_BRIDGE_ENGINE        override TypeWhisper engine id
//   ANARLOG_BRIDGE_MODEL         override TypeWhisper model id
//   TW_DISCOVERY_FILE            explicit path to TypeWhisper's api-discovery.json
//   FFMPEG_PATH / FFPROBE_PATH   optional ffmpeg locations for stereo channel splitting

internal static class Program
{
    private static readonly HttpClient TwHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    sealed record Request(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, byte[] Body);
    sealed record BridgeResponse(int Status, byte[] Body);
    sealed record TypeWhisperInfo(string BaseUrl, string? Token);

    private static async Task Main()
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_PORT"), out var p) ? p : 8731;
    var listener = new TcpListener(IPAddress.Loopback, port);
    listener.Start();
    Console.WriteLine($"Anarlog bridge listening on http://localhost:{port}/v1");
    Console.WriteLine("Point Anarlog at it: Settings > Transcription > Custom, Base URL http://localhost:"
        + port + "/v1, model 'pianissimo-no' or 'rumble-2-flash'. Ctrl+C stops.");

    while (true)
    {
        var client = await listener.AcceptTcpClientAsync();
        _ = Task.Run(() => Handle(client));
    }

    static async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream);
                if (request is null)
                {
                    return;
                }

                if (request.Headers.TryGetValue("Upgrade", out var upgrade)
                    && upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 426, "Upgrade Required",
                        "text/plain", "Live streaming is not supported by this bridge; transcription runs after recording."u8.ToArray());
                    Log("refused websocket upgrade (batch only)");
                    return;
                }

                var path = request.Path;
                if (request.Method == "GET" && (path is "/" or "/health"))
                {
                    var tw = await ProbeTypeWhisperAsync();
                    var body = JsonSerializer.SerializeToUtf8Bytes(new { status = "ok", typewhisper = tw });
                    await WriteResponseAsync(stream, 200, "OK", "application/json", body);
                    return;
                }

                if (request.Method == "POST" && (path is "/v1/listen" or "/listen"))
                {
                    var response = await TranscribeAsync(request);
                    await WriteResponseAsync(stream, response.Status, Reason(response.Status), "application/json", response.Body);
                    return;
                }

                await WriteResponseAsync(stream, 404, "Not Found", "application/json",
                    "{\"error\":\"not found\"}"u8.ToArray());
            }
            catch (Exception ex)
            {
                Log($"handler error: {ex.Message}");
                try
                {
                    var stream = client.GetStream();
                    await WriteResponseAsync(stream, 502, "Bad Gateway", "application/json",
                        JsonSerializer.SerializeToUtf8Bytes(new { error = ex.Message }));
                }
                catch
                {
                    // Client already gone.
                }
            }
        }
    }


    static async Task<Request?> ReadRequestAsync(NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var headerBuffer = new List<byte>();
        var one = new byte[1];
        while (headerBuffer.Count < 65536)
        {
            var read = await stream.ReadAsync(one, timeout.Token);
            if (read == 0)
            {
                return null;
            }

            headerBuffer.Add(one[0]);
            if (headerBuffer.Count >= 4
                && headerBuffer[^4] == (byte)'\r' && headerBuffer[^3] == (byte)'\n'
                && headerBuffer[^2] == (byte)'\r' && headerBuffer[^1] == (byte)'\n')
            {
                break;
            }
        }

        var headerText = Encoding.ASCII.GetString(headerBuffer.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var parts = lines[0].Split(' ');
        var method = parts[0];
        var rawTarget = parts.Length > 1 ? parts[1] : "/";
        var qIndex = rawTarget.IndexOf('?');
        var path = qIndex >= 0 ? rawTarget[..qIndex] : rawTarget;
        var query = ParseQuery(qIndex >= 0 ? rawTarget[(qIndex + 1)..] : "");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        if (headers.TryGetValue("Transfer-Encoding", out var encoding)
            && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Chunked request bodies are not supported by this bridge (Anarlog sends Content-Length).");
        }

        var length = headers.TryGetValue("Content-Length", out var lengthText) && int.TryParse(lengthText, out var n) ? n : 0;
        var body = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset), timeout.Token);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return new Request(method, path, query, headers, body);
    }

    static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? Uri.UnescapeDataString(pair[..eq]) : Uri.UnescapeDataString(pair);
            var value = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : "";
            // Repeated keys (detect_language) are kept comma-joined; the caller splits again.
            result[key] = result.TryGetValue(key, out var existing) ? existing + "," + value : value;
        }

        return result;
    }


    static async Task<BridgeResponse> TranscribeAsync(Request request)
    {
        var started = DateTime.UtcNow;
        var modelParam = request.Query.GetValueOrDefault("model", "");
        var (engine, model) = SelectEngineModel(modelParam);
        var languages = CollectLanguages(request.Query);
        var hint = ChooseLanguageHint(engine, languages);
        var multichannel = request.Query.GetValueOrDefault("multichannel", "") is "true";
        var contentType = request.Headers.GetValueOrDefault("Content-Type", "audio/wav");

        Log($"transcribe: modelParam='{modelParam}' -> engine={engine} model={model} hint={hint ?? "auto"} "
            + $"multichannel={multichannel} bytes={request.Body.Length}");

        try
        {
            var channels = new List<string>();
            var split = multichannel ? await TrySplitStereoAsync(request.Body) : null;
            if (split is { Count: >= 2 })
            {
                foreach (var (bytes, fileName) in split)
                {
                    channels.Add(await TranscribeViaTypeWhisperAsync(bytes, fileName, engine, model, hint));
                }

                Log($"stereo split used ({split.Count} channels)");
            }
            else
            {
                channels.Add(await TranscribeViaTypeWhisperAsync(
                    request.Body, FileNameFor(contentType), engine, model, hint));
            }

            var channelsJson = new JsonArray();
            foreach (var transcript in channels)
            {
                channelsJson.Add(new JsonObject
                {
                    ["alternatives"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["transcript"] = transcript,
                            ["confidence"] = 0.9,
                            ["languages"] = new JsonArray(),
                            ["paragraphs"] = null,
                            ["words"] = new JsonArray(),
                        },
                    },
                });
            }

            var duration = await ProbeDurationAsync(request.Body);
            var payload = new JsonObject
            {
                ["metadata"] = new JsonObject
                {
                    ["transaction_key"] = "anarlog-bridge",
                    ["request_id"] = Guid.NewGuid().ToString(),
                    ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(request.Body)),
                    ["created_at"] = started.ToString("o"),
                    ["duration"] = duration,
                    ["channels"] = channels.Count,
                    ["models"] = new JsonArray(model),
                },
                ["results"] = new JsonObject { ["channels"] = channelsJson },
            };
            Log($"done in {(DateTime.UtcNow - started).TotalSeconds:0.0}s, chars={channels.Sum(c => c.Length)}");
            return new BridgeResponse(200, JsonSerializer.SerializeToUtf8Bytes(payload));
        }
        catch (Exception ex)
        {
            Log($"transcription failed: {ex.Message}");
            return new BridgeResponse(502, JsonSerializer.SerializeToUtf8Bytes(new { error = ex.Message }));
        }
    }

    static (string Engine, string Model) SelectEngineModel(string modelParam)
    {
        var forcedEngine = Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_ENGINE");
        var forcedModel = Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_MODEL");
        if (!string.IsNullOrWhiteSpace(forcedEngine) && !string.IsNullOrWhiteSpace(forcedModel))
        {
            return (forcedEngine, forcedModel);
        }

        var wanted = modelParam.ToLowerInvariant();
        if (wanted.Contains("rumble") || wanted.Contains("qwen"))
        {
            return ("qwen3-local", "rumble-2-flash-int8");
        }

        if (wanted.Contains("pianissimo") || wanted.Length == 0)
        {
            var fallback = Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_DEFAULT") ?? "pianissimo";
            return fallback.Equals("rumble", StringComparison.OrdinalIgnoreCase)
                ? ("qwen3-local", "rumble-2-flash-int8")
                : ("pianissimo-local", "pianissimo-no-int8");
        }

        return ("pianissimo-local", "pianissimo-no-int8");
    }

    static List<string> CollectLanguages(Dictionary<string, string> query)
    {
        var codes = new List<string>();
        foreach (var key in new[] { "language", "detect_language" })
        {
            if (!query.TryGetValue(key, out var raw))
            {
                continue;
            }

            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var code = part.ToLowerInvariant().Split('-', '_')[0];
                if (code is "" or "true" or "multi")
                {
                    continue;
                }

                if (!codes.Contains(code))
                {
                    codes.Add(code);
                }
            }
        }

        return codes;
    }

    static string? ChooseLanguageHint(string engine, List<string> languages)
    {
        var isPianissimo = engine.Contains("pianissimo", StringComparison.OrdinalIgnoreCase);
        if (isPianissimo && languages.Contains("nn"))
        {
            return "nn";
        }

        if (languages.Contains("nb") || languages.Contains("no") || languages.Contains("nn"))
        {
            return "nb";
        }

        if (languages.Count > 0)
        {
            return languages[0] == "no" ? "nb" : languages[0];
        }

        return null;
    }

    static string FileNameFor(string contentType) => contentType.ToLowerInvariant() switch
    {
        var ct when ct.Contains("mpeg") => "audio.mp3",
        var ct when ct.Contains("mp4") || ct.Contains("m4a") => "audio.m4a",
        var ct when ct.Contains("webm") => "audio.webm",
        var ct when ct.Contains("ogg") => "audio.ogg",
        _ => "audio.wav",
    };

    // ---------------------------------------------------------------- TypeWhisper API


    static TypeWhisperInfo? FindTypeWhisper()
    {
        var candidates = new List<string>();
        var explicitPath = Environment.GetEnvironmentVariable("TW_DISCOVERY_FILE");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            candidates.Add(explicitPath);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(localAppData, "TypeWhisper-WinUI", "api-discovery.json"));
        candidates.Add(Path.Combine(localAppData, "TypeWhisper", "api-discovery.json"));
        try
        {
            foreach (var dir in Directory.GetDirectories(localAppData, "TypeWhisper*"))
            {
                var hit = Directory.EnumerateFiles(dir, "api-discovery.json", SearchOption.AllDirectories)
                    .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                    .FirstOrDefault();
                if (hit is not null)
                {
                    candidates.Add(hit);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall through with the well-known candidates.
        }

        foreach (var candidate in candidates.Distinct())
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(candidate));
                var root = doc.RootElement;
                var port = root.TryGetProperty("port", out var portEl) ? portEl.GetInt32() : 8978;
                var host = root.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String
                    ? hostEl.GetString()
                    : "127.0.0.1";
                var token = root.TryGetProperty("token", out var tokenEl) && tokenEl.ValueKind == JsonValueKind.String
                    ? tokenEl.GetString()
                    : null;
                return new TypeWhisperInfo($"http://{host}:{port}", string.IsNullOrWhiteSpace(token) ? null : token);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                // Try the next candidate.
            }
        }

        return null;
    }


    static async Task<string> ProbeTypeWhisperAsync()
    {
        var info = FindTypeWhisper();
        if (info is null)
        {
            return "not found (enable the HTTP API in TypeWhisper: Settings > Advanced > API server)";
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(HttpMethod.Get, info.BaseUrl + "/v1/status");
            AddAuth(request, info);
            using var response = await TwHttp.SendAsync(request, cts.Token);
            return response.IsSuccessStatusCode ? "reachable" : $"status {(int)response.StatusCode}";
        }
        catch (Exception ex)
        {
            return $"unreachable ({ex.Message})";
        }
    }

    static async Task<string> TranscribeViaTypeWhisperAsync(byte[] audio, string fileName, string engine, string model, string? hint)
    {
        var info = FindTypeWhisper()
            ?? throw new InvalidOperationException(
                "TypeWhisper API discovery file not found. Enable the HTTP API in TypeWhisper "
                + "(Settings > Advanced > API server > Enable HTTP API) and keep TypeWhisper running.");

        for (var attempt = 0; ; attempt++)
        {
            using var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(audio);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(MimeFor(fileName));
            content.Add(fileContent, "file", fileName);
            content.Add(new StringContent(engine), "engine");
            content.Add(new StringContent(model), "model");
            content.Add(new StringContent("verbose_json"), "response_format");
            if (hint is not null)
            {
                content.Add(new StringContent(hint), "language_hint");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, info.BaseUrl + "/v1/transcribe") { Content = content };
            AddAuth(request, info);
            using var response = await TwHttp.SendAsync(request, CancellationToken.None);
            var body = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                return ExtractText(body);
            }

            // 409 = TypeWhisper is busy (dictating / another model operation); retry briefly.
            if ((int)response.StatusCode == 409 && attempt < 5)
            {
                Log("TypeWhisper busy (409), retrying in 1s...");
                await Task.Delay(1000);
                continue;
            }

            throw new InvalidOperationException(
                $"TypeWhisper /v1/transcribe returned {(int)response.StatusCode}: {Truncate(body, 300)}");
        }
    }

    static void AddAuth(HttpRequestMessage request, TypeWhisperInfo info)
    {
        if (!string.IsNullOrWhiteSpace(info.Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", info.Token);
        }
    }

    static string MimeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".webm" => "audio/webm",
        ".ogg" => "audio/ogg",
        _ => "audio/wav",
    };

    static string ExtractText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ExtractTextFromElement(doc.RootElement) ?? throw new InvalidOperationException($"No text in TypeWhisper response: {Truncate(json, 300)}");
    }

    static string? ExtractTextFromElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals("text", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals("segments", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var segment in prop.Value.EnumerateArray())
                {
                    var text = ExtractTextFromElement(segment);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        parts.Add(text.Trim());
                    }
                }

                if (parts.Count > 0)
                {
                    return string.Join(" ", parts);
                }
            }
        }

        foreach (var prop in element.EnumerateObject())
        {
            var nested = ExtractTextFromElement(prop.Value);
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- ffmpeg (optional stereo split)

    static string? FindTool(string envVar, string exeName)
    {
        var configured = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    static async Task<List<(byte[] Bytes, string FileName)>?> TrySplitStereoAsync(byte[] audio)
    {
        var ffmpeg = FindTool("FFMPEG_PATH", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        var ffprobe = FindTool("FFPROBE_PATH", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (ffmpeg is null || ffprobe is null)
        {
            return null;
        }

        var dir = Path.Combine(Path.GetTempPath(), "anarlog-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "input.bin");
            await File.WriteAllBytesAsync(input, audio);
            var probe = await RunToolAsync(ffprobe,
                $"-v error -select_streams a:0 -show_entries stream=channels -of csv=p=0 \"{input}\"");
            var channels = int.TryParse(probe.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var n) ? n : 0;
            if (channels < 2)
            {
                return null;
            }

            var result = new List<(byte[], string)>();
            for (var i = 0; i < channels; i++)
            {
                var output = Path.Combine(dir, $"ch{i}.wav");
                await RunToolAsync(ffmpeg,
                    $"-y -v error -i \"{input}\" -vn -af \"pan=mono|c0=c{i}\" -ar 16000 \"{output}\"");
                result.Add((await File.ReadAllBytesAsync(output), $"ch{i}.wav"));
            }

            return result;
        }
        catch (Exception ex)
        {
            Log($"stereo split failed ({ex.Message}); falling back to a single channel");
            return null;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    static async Task<double?> ProbeDurationAsync(byte[] audio)
    {
        var ffprobe = FindTool("FFPROBE_PATH", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (ffprobe is null || audio.Length == 0)
        {
            return null;
        }

        var tempFile = Path.Combine(Path.GetTempPath(), "anarlog-bridge-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllBytesAsync(tempFile, audio);
            var output = await RunToolAsync(ffprobe,
                $"-v error -show_entries format=duration -of csv=p=0 \"{tempFile}\"");
            return double.TryParse(output.Trim().Split('\n')[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var duration) ? duration : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(tempFile); } catch { /* best effort */ }
        }
    }

    static async Task<string> RunToolAsync(string exe, string arguments)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(exe)} exited {process.ExitCode}: {Truncate(stderr, 200)}");
        }

        return stdout;
    }

    // ---------------------------------------------------------------- HTTP plumbing

    static async Task WriteResponseAsync(NetworkStream stream, int status, string reason, string contentType, byte[] body)
    {
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    static string Reason(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        404 => "Not Found",
        426 => "Upgrade Required",
        502 => "Bad Gateway",
        _ => "Error",
    };

    static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "...";

    static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
    }
}
