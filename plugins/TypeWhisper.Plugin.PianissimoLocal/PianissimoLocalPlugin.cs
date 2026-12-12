using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.PianissimoLocal;

/// <summary>
/// Local Norwegian speech recognition with KlangAI's Pianissimo-no (Parakeet TDT fine-tuned for
/// Bokmål and Nynorsk), running on CPU through ONNX Runtime. Model files are the published
/// KlangAI/pianissimo-no-onnx INT8 set (CC BY 4.0), downloaded once from Hugging Face.
/// </summary>
public sealed class PianissimoLocalPlugin : IPcmTranscriptionEnginePlugin
{
    internal const string ModelId = "pianissimo-no-int8";

    private static readonly IReadOnlyDictionary<string, string> Languages = new Dictionary<string, string>
    {
        ["nb"] = "nb",
        ["nn"] = "nn",
    };

    private readonly SemaphoreSlim _gate = new(1);
    private readonly HttpClient _http;
    private readonly PianissimoAssets _assets;
    private readonly Func<string, PianissimoRecognizer> _factory;
    private IPluginHostServices? _host;
    private PianissimoRecognizer? _recognizer;
    private bool _loaded;
    private bool _selected;
    private bool _disposed;

    /// <summary>Creates the Pianissimo provider with the production recognizer factory.</summary>
    public PianissimoLocalPlugin()
        : this(new HttpClient { Timeout = TimeSpan.FromHours(2) }, path => new PianissimoRecognizer(path))
    {
    }

    internal PianissimoLocalPlugin(HttpClient http, Func<string, PianissimoRecognizer> factory)
    {
        _http = http;
        _factory = factory;
        _assets = new PianissimoAssets(http);
    }

    /// <inheritdoc />
    public string PluginId => "no.olewol.typewhisper.pianissimo-local";

    /// <inheritdoc />
    public string PluginName => "Pianissimo NO (Local)";

    /// <inheritdoc />
    public string PluginVersion => "1.0.0";

    /// <inheritdoc />
    public string ProviderId => "pianissimo-local";

    /// <inheritdoc />
    public string ProviderDisplayName => PluginName;

    /// <inheritdoc />
    public bool IsConfigured => _selected && IsModelDownloaded(ModelId);

    /// <inheritdoc />
    public string? SelectedModelId => _selected ? ModelId : null;

    /// <inheritdoc />
    public bool SupportsTranslation => false;

    /// <inheritdoc />
    public bool SupportsModelDownload => true;

    /// <inheritdoc />
    public bool SupportsModelRemoval => true;

    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => Languages.Keys.ToArray();

    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
    [
        new(ModelId, "Pianissimo NO INT8 (ONNX)")
        {
            Publisher = "KlangAI",
            SizeDescription = $"Norwegian Bokmål/Nynorsk · ~720 MB download · ~720 MB installed · CPU (ONNX Runtime)",
            EstimatedSizeMB = 687,
            IsRecommended = true,
            LanguageCount = Languages.Count,
            LanguageCodes = Languages.Keys.ToArray(),
        },
    ];

    /// <inheritdoc />
    public Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _host = host;
        _selected = host.GetSetting<string>("selectedModel") == ModelId;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task DeactivateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
            _host = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        ValidateModel(modelId);
        EnsureActive();
        _host!.SetSetting("selectedModel", modelId);
        _selected = true;
    }

    /// <inheritdoc />
    public bool IsModelDownloaded(string modelId) =>
        modelId == ModelId && _host is not null && _assets.IsReady(ModelDirectory(modelId));

    /// <inheritdoc />
    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureActive();
            await _assets.DownloadAsync(ModelDirectory(modelId), progress, ct).ConfigureAwait(false);
            _host!.NotifyCapabilitiesChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureActive();
            ct.ThrowIfCancellationRequested();
            Release();
            var directory = ModelDirectory(modelId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            _selected = false;
            _host!.SetSetting<string?>("selectedModel", null);
            _host.NotifyCapabilitiesChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task UnloadModelAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return TranscribePcmAsync(PianissimoAudio.DecodeWav(wavAudio), language, translate, ct);
    }

    /// <inheritdoc />
    public async Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples, string? language, bool translate, CancellationToken cancellationToken)
    {
        if (translate)
        {
            throw new NotSupportedException("Pianissimo transcribes Norwegian speech; translation is not supported.");
        }

        var lang = NormalizeLanguage(language);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            cancellationToken.ThrowIfCancellationRequested();
            if (samples.Span.ContainsAnyExceptInRange(-1f, 1f))
            {
                throw new ArgumentException("PCM samples must be finite and normalized to [-1, 1].", nameof(samples));
            }

            if (samples.IsEmpty)
            {
                return new("", null, 0, null);
            }

            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            return await Task.Run(() =>
            {
                var segments = new List<PluginTranscriptionSegment>();
                foreach (var (start, length) in PianissimoAudio.QuietCuts(samples.Span))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunk = samples.Slice(start, length);
                    var text = chunk.Span.IndexOfAnyExcept(0f) < 0 ? "" : _recognizer!.Decode(chunk.Span, lang);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (text.Length > 0)
                    {
                        segments.Add(new(
                            text,
                            (double)start / PianissimoAudio.SampleRate,
                            (double)(start + length) / PianissimoAudio.SampleRate));
                    }
                }

                return new PluginTranscriptionResult(
                    string.Join(" ", segments.Select(segment => segment.Text)),
                    lang,
                    (double)samples.Length / PianissimoAudio.SampleRate,
                    null) { Segments = segments };
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string ModelDirectory(string modelId) => Path.Join(_host!.PluginAssetDirectory, "Models", modelId);

    private void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host is null)
        {
            throw new InvalidOperationException("Pianissimo plugin is not active.");
        }
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        EnsureActive();
        ct.ThrowIfCancellationRequested();
        if (_loaded)
        {
            return;
        }

        if (!_assets.IsReady(ModelDirectory(ModelId)))
        {
            throw new InvalidOperationException("Download the Pianissimo model before using it.");
        }

        var loaded = await Task.Run(() => _factory(ModelDirectory(ModelId)), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            loaded.Dispose();
            ct.ThrowIfCancellationRequested();
        }

        _recognizer = loaded;
        _loaded = true;
    }

    private void Release()
    {
        _recognizer?.Dispose();
        _recognizer = null;
        _loaded = false;
    }

    private static void ValidateModel(string modelId)
    {
        if (modelId != ModelId)
        {
            throw new ArgumentException("Unknown Pianissimo model.", nameof(modelId));
        }
    }

    internal static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return "nb";
        }

        return language.Trim().ToLowerInvariant().Split('-', '_')[0] switch
        {
            "nb" or "no" => "nb",
            "nn" => "nn",
            var code => throw new ArgumentException($"Unsupported Pianissimo language: {code}.", nameof(language)),
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Release();
            _host = null;
            _http.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }
}
