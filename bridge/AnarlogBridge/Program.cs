using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Plugin.PianissimoLocal;

// Anarlog bridge: translates Anarlog's Deepgram-compatible Custom STT calls
// (POST /v1/listen with audio bytes) into local transcription. Pianissimo NO runs
// locally inside this process by default (embedded recognizer, independent of
// TypeWhisper); Rumble/Qwen goes through the TypeWhisper Windows HTTP API
// (POST /v1/transcribe) with the model loaded there. Neither model streams
// natively, so live meetings use pseudo-live chunking: WebSocket audio is
// transcribed in intervals (ANARLOG_BRIDGE_LIVE_INTERVAL, default 20s, or at
// quiet points) and sent back as final Results during the meeting.
// After-recording batch transcription works as before.
//
// Configuration (environment variables):
//   ANARLOG_BRIDGE_PORT          listen port (default 8731, loopback only)
//   ANARLOG_BRIDGE_DEFAULT       default model family: pianissimo (default) or rumble
//   ANARLOG_BRIDGE_BACKEND       local | typewhisper (forces Pianissimo backend)
//   ANARLOG_BRIDGE_PIANISSIMO_BACKEND  local (default) | typewhisper
//   ANARLOG_BRIDGE_MODEL_DIR     local Pianissimo model folder (default under
//                                %LOCALAPPDATA%\TypeWhisperNbMods\anarlog-bridge\models)
//   ANARLOG_BRIDGE_ENGINE        override TypeWhisper engine id (implies TypeWhisper backend)
//   ANARLOG_BRIDGE_MODEL         override TypeWhisper model id (implies TypeWhisper backend)
//   TW_DISCOVERY_FILE            explicit path to TypeWhisper's api-discovery.json
//   FFMPEG_PATH / FFPROBE_PATH   optional ffmpeg locations for stereo channel splitting
//                                and format conversion (built-in WAV fallback otherwise)

internal static class Program
{
    private static readonly HttpClient TwHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SemaphoreSlim LocalGate = new(1, 1);
    private static readonly HttpClient DownloadHttp = new() { Timeout = TimeSpan.FromHours(2) };
    private static PianissimoRecognizer? _localRecognizer;
    private static bool _localDownloadLogged;

    sealed record Request(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, byte[] Body);
    sealed record BridgeResponse(int Status, byte[] Body);
    sealed record TypeWhisperInfo(string BaseUrl, string? Token);

    sealed class LiveSession
    {
        public required List<short>[] Buffers;
        public required int Channels;
        public required int SampleRate;
        public double SegmentStartSec;
        public required bool UseLocal;
        public required string Engine;
        public required string Model;
        public string? Hint;
        public required string RequestId;
        public required string ModelUuid;
    }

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
                    // Pseudo-live: accept the upgrade; audio is transcribed in intervals
                    // and finals are streamed back as Results messages during the meeting.
                    await HandleLiveWebSocketAsync(stream, request);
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
        var (useLocal, engine, model) = SelectBackend(modelParam);
        var languages = CollectLanguages(request.Query);
        var hint = ChooseLanguageHint(engine, languages);
        var multichannel = request.Query.GetValueOrDefault("multichannel", "") is "true";
        var contentType = request.Headers.GetValueOrDefault("Content-Type", "audio/wav");

        Log($"transcribe: modelParam='{modelParam}' -> backend={(useLocal ? "local-pianissimo" : "typewhisper")} "
            + $"engine={engine} model={model} hint={hint ?? "auto"} "
            + $"multichannel={multichannel} bytes={request.Body.Length}");

        try
        {
            var channels = new List<string>();
            var split = multichannel ? await TrySplitStereoAsync(request.Body) : null;
            if (split is { Count: >= 2 })
            {
                foreach (var (bytes, fileName) in split)
                {
                    channels.Add(useLocal
                        ? await TranscribeLocalPianissimoAsync(bytes, hint)
                        : await TranscribeViaTypeWhisperAsync(bytes, fileName, engine, model, hint));
                }

                Log($"stereo split used ({split.Count} channels)");
            }
            else
            {
                channels.Add(useLocal
                    ? await TranscribeLocalPianissimoAsync(request.Body, hint)
                    : await TranscribeViaTypeWhisperAsync(request.Body, FileNameFor(contentType), engine, model, hint));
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

    // Backend selection:
    // - Pianissimo runs locally inside this bridge by default (embedded recognizer,
    //   independent of TypeWhisper, so dictation and meeting transcription do not queue
    //   behind each other). ANARLOG_BRIDGE_PIANISSIMO_BACKEND=typewhisper switches it back.
    // - Rumble/Qwen has no local backend yet and goes through the TypeWhisper API.
    // - ANARLOG_BRIDGE_BACKEND=local|typewhisper forces the backend for Pianissimo;
    //   ANARLOG_BRIDGE_ENGINE+ANARLOG_BRIDGE_MODEL force an explicit TypeWhisper target.
    static (bool UseLocal, string Engine, string Model) SelectBackend(string modelParam)
    {
        var forcedEngine = Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_ENGINE");
        var forcedModel = Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_MODEL");
        if (!string.IsNullOrWhiteSpace(forcedEngine) && !string.IsNullOrWhiteSpace(forcedModel))
        {
            return (false, forcedEngine, forcedModel);
        }

        var wanted = modelParam.ToLowerInvariant();
        var wantsRumble = wanted.Contains("rumble") || wanted.Contains("qwen")
            || (wanted.Length == 0
                && (Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_DEFAULT") ?? "pianissimo")
                    .Equals("rumble", StringComparison.OrdinalIgnoreCase));
        if (wantsRumble)
        {
            return (false, "qwen3-local", "rumble-2-flash-int8");
        }

        var pianissimoBackend = (
            Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_PIANISSIMO_BACKEND")
            ?? Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_BACKEND")
            ?? "local").ToLowerInvariant();
        return pianissimoBackend == "typewhisper"
            ? (false, "pianissimo-local", "pianissimo-no-int8")
            : (true, "pianissimo-local", "pianissimo-no-int8");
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

    // ---------------------------------------------------------------- Local Pianissimo backend


    static string LocalModelDir()
    {
        var configured = Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TypeWhisperNbMods", "anarlog-bridge", "models", "pianissimo-no-int8");
    }

    static async Task<string> TranscribeLocalPianissimoAsync(byte[] audio, string? hint) =>
        await TranscribeLocalPianissimoSamplesAsync(await DecodeToMono16kAsync(audio), hint);

    static async Task<string> TranscribeLocalPianissimoSamplesAsync(float[] samples, string? hint)
    {
        await LocalGate.WaitAsync();
        try
        {
            await EnsureLocalRecognizerAsync();
            var language = hint == "nn" ? "nn" : "nb";
            var parts = new List<string>();
            foreach (var (start, length) in PianissimoAudio.QuietCuts(samples))
            {
                var chunk = samples.AsSpan(start, length);
                if (chunk.IndexOfAnyExcept(0f) < 0)
                {
                    continue;
                }

                var text = _localRecognizer!.Decode(chunk, language);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text.Trim());
                }
            }

            return string.Join(" ", parts);
        }
        finally
        {
            LocalGate.Release();
        }
    }

    static async Task EnsureLocalRecognizerAsync()
    {
        if (_localRecognizer is not null)
        {
            return;
        }

        var directory = LocalModelDir();
        var assets = new PianissimoAssets(DownloadHttp);
        if (!assets.IsReady(directory))
        {
            if (!_localDownloadLogged)
            {
                Log("Pianissimo model not present locally - downloading INT8 set (~720 MB, once) from Hugging Face...");
                _localDownloadLogged = true;
            }

            await assets.DownloadAsync(directory, null, CancellationToken.None);
        }

        _localRecognizer = new PianissimoRecognizer(directory);
        Log($"local Pianissimo loaded from {directory}");
    }

    // Decodes any audio the bridge receives to mono 16 kHz float samples:
    // ffmpeg when available (any format/rate), else a built-in WAV reader with
    // downmix + linear resampling (PCM16/float32 only).
    static async Task<float[]> DecodeToMono16kAsync(byte[] audio)
    {
        var ffmpeg = FindTool("FFMPEG_PATH", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        if (ffmpeg is not null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "anarlog-bridge-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var input = Path.Combine(dir, "input.bin");
                var output = Path.Combine(dir, "mono16k.wav");
                await File.WriteAllBytesAsync(input, audio);
                await RunToolAsync(ffmpeg, $"-y -v error -i \"{input}\" -vn -ar 16000 -ac 1 \"{output}\"");
                return PianissimoAudio.DecodeWav(await File.ReadAllBytesAsync(output));
            }
            catch (Exception ex)
            {
                Log($"ffmpeg decode failed ({ex.Message}); falling back to the built-in WAV reader");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        return DecodeWavManual(audio);
    }

    static float[] DecodeWavManual(byte[] wav)
    {
        var data = wav.AsSpan();
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidOperationException(
                "Cannot decode this audio locally: install ffmpeg (winget install Gyan.FFmpeg) "
                + "or send 16 kHz WAV. The TypeWhisper backend handles any format.");
        }

        int? format = null;
        var channels = 0;
        var rate = 0;
        int? bits = null;
        ReadOnlySpan<byte> pcm = default;
        var position = 12;
        while (position + 8 <= data.Length)
        {
            var id = data.Slice(position, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(position + 4, 4));
            if (size < 0 || size > data.Length - position - 8)
            {
                break;
            }

            var chunk = data.Slice(position + 8, size);
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                format = BinaryPrimitives.ReadInt16LittleEndian(chunk);
                channels = BinaryPrimitives.ReadInt16LittleEndian(chunk[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(chunk[14..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                pcm = chunk;
            }

            position = checked(position + 8 + size + (size % 2));
        }

        if (format is not (1 or 3) || bits is null || channels < 1 || rate <= 0 || pcm.IsEmpty)
        {
            throw new InvalidOperationException(
                "Cannot decode this audio locally: install ffmpeg (winget install Gyan.FFmpeg) "
                + "or send 16 kHz WAV. The TypeWhisper backend handles any format.");
        }

        var bytesPerSample = bits.Value / 8;
        var frameBytes = bytesPerSample * channels;
        var frames = pcm.Length / frameBytes;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            var sum = 0f;
            for (var ch = 0; ch < channels; ch++)
            {
                var offset = (i * channels + ch) * bytesPerSample;
                sum += format == 1
                    ? BinaryPrimitives.ReadInt16LittleEndian(pcm[offset..]) / 32768f
                    : BinaryPrimitives.ReadSingleLittleEndian(pcm[offset..]);
            }

            mono[i] = sum / channels;
        }

        if (rate == 16000)
        {
            return mono;
        }

        var outLength = (int)((long)frames * 16000 / rate);
        var resampled = new float[outLength];
        for (var i = 0; i < outLength; i++)
        {
            var pos = i * (double)rate / 16000;
            var lo = (int)pos;
            var hi = Math.Min(lo + 1, frames - 1);
            var frac = (float)(pos - lo);
            resampled[i] = mono[lo] * (1 - frac) + mono[hi] * frac;
        }

        return resampled;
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

    // ---------------------------------------------------------------- WebSocket hold-open (batch-only live attempt)

    // ---------------------------------------------------------------- WebSocket pseudo-live



    static async Task HandleLiveWebSocketAsync(NetworkStream stream, Request request)
    {
        var key = request.Headers.GetValueOrDefault("Sec-WebSocket-Key", "");
        var accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.FlushAsync();

        var channels = int.TryParse(request.Query.GetValueOrDefault("channels", "1"), out var ch) && ch >= 1 ? Math.Min(ch, 2) : 1;
        var sampleRate = int.TryParse(request.Query.GetValueOrDefault("sample_rate", "16000"), out var sr) && sr > 0 ? sr : 16000;
        var modelParam = request.Query.GetValueOrDefault("model", "");
        var (useLocal, engine, model) = SelectBackend(modelParam);
        var hint = ChooseLanguageHint(engine, CollectLanguages(request.Query));
        var interval = int.TryParse(Environment.GetEnvironmentVariable("ANARLOG_BRIDGE_LIVE_INTERVAL"), out var iv)
            ? Math.Clamp(iv, 5, 120)
            : 20;
        var session = new LiveSession
        {
            Buffers = Enumerable.Range(0, channels).Select(_ => new List<short>()).ToArray(),
            Channels = channels,
            SampleRate = sampleRate,
            UseLocal = useLocal,
            Engine = engine,
            Model = model,
            Hint = hint,
            RequestId = Guid.NewGuid().ToString(),
            ModelUuid = Guid.NewGuid().ToString(),
        };

        var metadata = new JsonObject
        {
            ["type"] = "Metadata",
            ["request_id"] = session.RequestId,
            ["created"] = DateTime.UtcNow.ToString("o"),
            ["duration"] = 0,
            ["channels"] = channels,
        };
        await SendFrameAsync(stream, 0x1, JsonSerializer.SerializeToUtf8Bytes(metadata));
        Log($"websocket live connected backend={(useLocal ? "local-pianissimo" : "typewhisper")} "
            + $"engine={engine} model={model} hint={hint ?? "auto"} channels={channels} rate={sampleRate} interval={interval}s");

        try
        {
            while (true)
            {
                var frame = await ReadFrameAsync(stream);
                if (frame is null)
                {
                    await FlushLiveSegmentAsync(stream, session);
                    break;
                }

                var (opcode, payload) = frame.Value;
                if (opcode == 0x8)
                {
                    await FlushLiveSegmentAsync(stream, session, speechFinal: true);
                    await SendFrameAsync(stream, 0x8, []);
                    break;
                }

                if (opcode == 0x9)
                {
                    await SendFrameAsync(stream, 0xA, payload);
                    continue;
                }

                if (opcode == 0x1)
                {
                    var control = ParseControlType(payload);
                    if (control == "Finalize")
                    {
                        await FlushLiveSegmentAsync(stream, session, fromFinalize: true, speechFinal: true);
                    }
                    else if (control == "CloseStream")
                    {
                        await FlushLiveSegmentAsync(stream, session, fromFinalize: true, speechFinal: true);
                        await SendFrameAsync(stream, 0x8, []);
                        break;
                    }

                    continue;
                }

                if (opcode == 0x2)
                {
                    AppendPcm(session, payload);
                    if (ShouldFlushLive(session, interval))
                    {
                        await FlushLiveSegmentAsync(stream, session);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            Log($"websocket live ended: {ex.Message}");
        }

        Log($"websocket live closed (segmentStart={session.SegmentStartSec:0.0}s)");
    }

    static string? ParseControlType(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static void AppendPcm(LiveSession session, byte[] payload)
    {
        var shorts = payload.Length / 2;
        for (var i = 0; i < shorts; i++)
        {
            var value = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(i * 2));
            for (var ch = 0; ch < session.Channels; ch++)
            {
                var channelIndex = i % session.Channels;
                if (channelIndex == ch)
                {
                    session.Buffers[ch].Add(value);
                }
            }
        }
    }

    static bool ShouldFlushLive(LiveSession session, int intervalSeconds)
    {
        var buffered = session.Buffers[0].Count;
        var seconds = buffered / (double)session.SampleRate;
        if (seconds >= intervalSeconds)
        {
            return true;
        }

        if (seconds < 8)
        {
            return false;
        }

        var window = Math.Min(session.SampleRate, buffered);
        double sumSq = 0;
        for (var i = buffered - window; i < buffered; i++)
        {
            var value = session.Buffers[0][i] / 32768.0;
            sumSq += value * value;
        }

        var rms = Math.Sqrt(sumSq / window);
        return rms < 0.01;
    }

    static async Task FlushLiveSegmentAsync(NetworkStream stream, LiveSession session, bool fromFinalize = false, bool speechFinal = false)
    {
        var frames = session.Buffers[0].Count;
        if (frames == 0)
        {
            return;
        }

        var duration = frames / (double)session.SampleRate;
        var start = session.SegmentStartSec;
        for (var ch = 0; ch < session.Channels; ch++)
        {
            var shorts = session.Buffers[ch];
            if (shorts.Count == 0)
            {
                continue;
            }

            string text;
            try
            {
                var samples = ResampleTo16k(shorts, session.SampleRate);
                text = session.UseLocal
                    ? await TranscribeLocalPianissimoSamplesAsync(samples, session.Hint)
                    : await TranscribeViaTypeWhisperAsync(SamplesToWavBytes(samples), $"live-ch{ch}.wav", session.Engine, session.Model, session.Hint);
            }
            catch (Exception ex)
            {
                Log($"live segment ch{ch} failed: {ex.Message}");
                continue;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var words = new JsonArray();
            var tokens = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                words.Add(new JsonObject
                {
                    ["word"] = tokens[i],
                    ["start"] = start + duration * i / tokens.Length,
                    ["end"] = start + duration * (i + 1) / tokens.Length,
                    ["confidence"] = 0.9,
                    ["speaker"] = null,
                    ["punctuated_word"] = tokens[i],
                    ["language"] = null,
                });
            }

            var results = new JsonObject
            {
                ["type"] = "Results",
                ["start"] = start,
                ["duration"] = duration,
                ["is_final"] = true,
                ["speech_final"] = speechFinal,
                ["from_finalize"] = fromFinalize,
                ["channel"] = new JsonObject
                {
                    ["alternatives"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["transcript"] = text.Trim(),
                            ["words"] = words,
                            ["confidence"] = 0.9,
                            ["languages"] = new JsonArray(),
                        },
                    },
                },
                ["metadata"] = new JsonObject
                {
                    ["request_id"] = session.RequestId,
                    ["model_info"] = new JsonObject
                    {
                        ["name"] = session.Model,
                        ["version"] = "bridge",
                        ["arch"] = session.UseLocal ? "local" : "typewhisper",
                    },
                    ["model_uuid"] = session.ModelUuid,
                },
                ["channel_index"] = new JsonArray(ch, session.Channels),
            };
            await SendFrameAsync(stream, 0x1, JsonSerializer.SerializeToUtf8Bytes(results));
            var utteranceEnd = new JsonObject
            {
                ["type"] = "UtteranceEnd",
                ["channel"] = new JsonArray(ch),
                ["last_word_end"] = start + duration,
            };
            await SendFrameAsync(stream, 0x1, JsonSerializer.SerializeToUtf8Bytes(utteranceEnd));
            Log($"live ch{ch} segment start={start:0.0}s dur={duration:0.0}s chars={text.Trim().Length}");
        }

        foreach (var buffer in session.Buffers)
        {
            buffer.Clear();
        }

        session.SegmentStartSec += duration;
    }

    static float[] ResampleTo16k(List<short> shorts, int rate)
    {
        var mono = new float[shorts.Count];
        for (var i = 0; i < shorts.Count; i++)
        {
            mono[i] = shorts[i] / 32768f;
        }

        if (rate == 16000 || mono.Length == 0)
        {
            return mono;
        }

        var outLength = (int)((long)mono.Length * 16000 / rate);
        var resampled = new float[outLength];
        for (var i = 0; i < outLength; i++)
        {
            var pos = i * (double)rate / 16000;
            var lo = (int)pos;
            var hi = Math.Min(lo + 1, mono.Length - 1);
            var frac = (float)(pos - lo);
            resampled[i] = mono[lo] * (1 - frac) + mono[hi] * frac;
        }

        return resampled;
    }

    static byte[] SamplesToWavBytes(float[] samples)
    {
        using var stream = new MemoryStream();
        var dataBytes = samples.Length * 2;
        using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataBytes);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(16000);
            writer.Write(32000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataBytes);
            foreach (var sample in samples)
            {
                writer.Write((short)Math.Clamp((int)Math.Round(sample * 32767f), short.MinValue, short.MaxValue));
            }
        }

        return stream.ToArray();
    }

    static async Task<(byte Opcode, byte[] Payload)?> ReadFrameAsync(NetworkStream stream)
    {
        var assembled = new List<byte>();
        var opcode = (byte)0;
        while (true)
        {
            var header = new byte[2];
            if (!await ReadExactAsync(stream, header))
            {
                return null;
            }

            var fin = (header[0] & 0x80) != 0;
            var frameOpcode = (byte)(header[0] & 0x0F);
            var masked = (header[1] & 0x80) != 0;
            long length = header[1] & 0x7F;
            if (length == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactAsync(stream, ext))
                {
                    return null;
                }

                length = (ext[0] << 8) | ext[1];
            }
            else if (length == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactAsync(stream, ext))
                {
                    return null;
                }

                length = BinaryPrimitives.ReadInt64BigEndian(ext);
            }

            if (length > 16 * 1024 * 1024)
            {
                throw new InvalidOperationException($"WebSocket frame too large ({length} bytes).");
            }

            var mask = Array.Empty<byte>();
            if (masked)
            {
                mask = new byte[4];
                if (!await ReadExactAsync(stream, mask))
                {
                    return null;
                }
            }

            var payload = new byte[length];
            if (length > 0 && !await ReadExactAsync(stream, payload))
            {
                return null;
            }

            if (masked)
            {
                for (var i = 0; i < payload.Length; i++)
                {
                    payload[i] = (byte)(payload[i] ^ mask[i % 4]);
                }
            }

            if (frameOpcode == 0x0)
            {
                assembled.AddRange(payload);
            }
            else
            {
                opcode = frameOpcode;
                assembled.AddRange(payload);
            }

            if (fin)
            {
                return (opcode, assembled.ToArray());
            }
        }
    }

    static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..]);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    static async Task SendFrameAsync(NetworkStream stream, byte opcode, byte[] payload)
    {
        var head = payload.Length < 126
            ? new byte[] { (byte)(0x80 | opcode), (byte)payload.Length }
            : payload.Length <= 65535
                ? new byte[] { (byte)(0x80 | opcode), 126, (byte)(payload.Length >> 8), (byte)payload.Length }
                : throw new InvalidOperationException("Frame too large.");
        await stream.WriteAsync(head);
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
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
