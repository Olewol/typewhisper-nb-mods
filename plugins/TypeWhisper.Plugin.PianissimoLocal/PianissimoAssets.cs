using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TypeWhisper.Plugin.PianissimoLocal;

/// <summary>
/// Downloads the pinned KlangAI/pianissimo-no-onnx INT8 files from Hugging Face and verifies
/// every file's size and SHA-256 before the set is marked ready (same receipt pattern as the
/// Qwen3 Local plugin). Revision: 787efb7be7493f05df20fa8693772d68ce1f3304.
/// </summary>
internal sealed class PianissimoAssets(HttpClient http)
{
    internal sealed record AssetFile(string Name, string Sha256, long Size);

    internal const string BaseUrl =
        "https://huggingface.co/KlangAI/pianissimo-no-onnx/resolve/787efb7be7493f05df20fa8693772d68ce1f3304";

    internal static readonly IReadOnlyList<AssetFile> Files =
    [
        new("nemo128.onnx", "5b4a84c52eeaa615dc46d781cc7e4598f9b432184831d57493c48adcd01371a9", 138824),
        new("encoder-model.int8.onnx", "dda868690225e5348ac1c2cc31957959afe1970119bd6542559f6845a111309a", 648153975),
        new("decoder_joint-model.int8.onnx", "073abf9dfd0ce7b6599dd601d42282b2f080da10afae634f2c7989b153295314", 53639765),
        new("prompt.onnx", "fecaff2a6e3a95e2f7c441263062f7f04d33ea80bdcee308f7e93c4c4dbc2879", 17839475),
        new("vocab.txt", "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d", 93939),
    ];

    internal static readonly long TotalSize = Files.Sum(file => file.Size);

    private static readonly string SetHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("\n", Files.Select(file => $"{file.Name} {file.Sha256} {file.Size}")))));

    internal bool IsReady(string directory)
    {
        try
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(Path.Combine(directory, "ready.json")));
            return receipt?.Sha256 == SetHash && receipt.Files is not null
                && Files.All(file => receipt.Files.TryGetValue(file.Name, out var size) && size == file.Size
                    && new FileInfo(Path.Combine(directory, file.Name)) is { Exists: true } info && info.Length == file.Size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal async Task DownloadAsync(string directory, IProgress<double>? progress, CancellationToken ct)
    {
        if (IsReady(directory))
        {
            progress?.Report(1);
            return;
        }

        var parent = Path.GetDirectoryName(directory) ?? throw new InvalidOperationException("Model directory has no parent.");
        Directory.CreateDirectory(parent);
        RemoveStaleStaging(directory);
        var staging = directory + ".download-" + Guid.NewGuid().ToString("N");
        var extracted = Path.Combine(staging, "model");
        Directory.CreateDirectory(extracted);
        try
        {
            long downloaded = 0;
            foreach (var file in Files)
            {
                ct.ThrowIfCancellationRequested();
                await DownloadFileAsync(file, extracted, chunk =>
                {
                    progress?.Report((double)(downloaded + chunk) / TotalSize);
                }, ct).ConfigureAwait(false);
                downloaded += file.Size;
            }

            var receipt = new Receipt(SetHash, Files.ToDictionary(file => file.Name, file => file.Size));
            await File.WriteAllTextAsync(Path.Combine(extracted, "ready.json"), JsonSerializer.Serialize(receipt), ct)
                .ConfigureAwait(false);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            Directory.Move(extracted, directory);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private async Task DownloadFileAsync(AssetFile file, string directory, Action<long> onChunk, CancellationToken ct)
    {
        var destination = Path.Combine(directory, file.Name);
        using var response = await http.GetAsync($"{BaseUrl}/{file.Name}", HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != file.Size)
        {
            throw new InvalidDataException($"Unexpected download size for {file.Name}: {length} (expected {file.Size}).");
        }

        long written = 0;
        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = File.Create(destination))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                written += read;
                onChunk(written);
            }
        }

        if (written != file.Size)
        {
            throw new InvalidDataException($"Incomplete download of {file.Name}: {written} of {file.Size} bytes.");
        }

        await using var stream = File.OpenRead(destination);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        if (!hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SHA-256 mismatch for {file.Name}.");
        }
    }

    private static void RemoveStaleStaging(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        var name = Path.GetFileName(directory);
        if (parent is null || !Directory.Exists(parent))
        {
            return;
        }

        foreach (var stale in Directory.EnumerateDirectories(parent, name + ".download-*"))
        {
            Directory.Delete(stale, recursive: true);
        }
    }

    private sealed record Receipt(string Sha256, IReadOnlyDictionary<string, long>? Files);
}
