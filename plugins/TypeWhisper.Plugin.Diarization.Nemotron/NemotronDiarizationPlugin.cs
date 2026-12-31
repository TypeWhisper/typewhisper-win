using System.Diagnostics;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Diarization.Nemotron;

/// <summary>
/// Local speaker diarization with NVIDIA Nemotron 3 Diarization (Streaming Sortformer, up to 8 speakers) through ONNX
/// Runtime on the CPU. Audio never leaves the device.
/// </summary>
public sealed partial class NemotronDiarizationPlugin : IAudioDiarizationProvider
{
    internal const string Id = "com.typewhisper.nemotron-diarization";
    internal const string Engine = "nemotron3-onnx";
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(5);
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<NemotronModelAssets, INemotronStep> _openStep;
    private readonly IReadOnlyList<NemotronModelFile>? _files;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPluginHostServices? _host;
    private NemotronModelAssets? _assets;
    private INemotronStep? _step;
    private Timer? _idle;

    /// <summary>Creates the plugin with its own HTTP client for model downloads.</summary>
    public NemotronDiarizationPlugin() : this(new HttpClient(new StalledDownloadHandler()) { Timeout = TimeSpan.FromHours(2) }, ownsHttp: true) { }

    internal NemotronDiarizationPlugin(HttpClient http, bool ownsHttp = false, Func<NemotronModelAssets, INemotronStep>? openStep = null,
        IReadOnlyList<NemotronModelFile>? files = null)
    {
        _http = http;
        _ownsHttp = ownsHttp;
        _openStep = openStep ?? (assets => NemotronOnnxSession.Open(assets.Model));
        _files = files;
    }

    /// <inheritdoc />
    public string PluginId => Id;
    /// <inheritdoc />
    public string PluginName => "NVIDIA Nemotron Diarization";
    /// <inheritdoc />
    public string PluginVersion => "1.1.0";
    /// <inheritdoc />
    public string DiarizationProviderId => Id;
    /// <inheritdoc />
    public string DiarizationProviderDisplayName => "NVIDIA Nemotron 3 Diarization";
    /// <inheritdoc />
    public bool AreDiarizationModelsInstalled => _assets?.IsInstalled == true;
    /// <inheritdoc />
    public PluginModelInfo DiarizationModel => new("nemotron-3-diarization", "NVIDIA Nemotron 3 Diarization")
    {
        Publisher = "NVIDIA", SizeDescription = "~380 MB", EstimatedSizeMB = 380
    };

    /// <summary>Whether the model is in memory.</summary>
    internal bool IsLoaded => _step is not null;

    /// <inheritdoc />
    public Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _assets = new NemotronModelAssets(Path.Join(host.PluginAssetDirectory, "Models"), _files);
        _voiceAssets = NemotronModelAssets.ForVoices(Path.Join(host.PluginAssetDirectory, "Models"), _voiceFiles);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task DeactivateAsync()
    {
        await UnloadDiarizationModelsAsync().ConfigureAwait(false);
        _host = null;
    }

    /// <inheritdoc />
    public async Task PrepareDiarizationModelsAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var assets = RequireAssets();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await assets.DownloadAsync(_http, progress, cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
        _host?.NotifyCapabilitiesChanged();
    }

    /// <inheritdoc />
    public async Task DeleteDiarizationModelsAsync(CancellationToken cancellationToken)
    {
        var assets = RequireAssets();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ReleaseStep();
            assets.Delete();
            _voiceAssets?.Delete();
        }
        finally { _gate.Release(); }
        _host?.NotifyCapabilitiesChanged();
    }

    /// <inheritdoc />
    public async Task UnloadDiarizationModelsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { ReleaseStep(); }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async Task<PluginDiarizationResult> DiarizeAsync(PluginDiarizationRequest request, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SampleRate != MelFrontend.SampleRate)
            throw new PluginDiarizationException("Nemotron diarization needs 16 kHz audio.", PluginDiarizationFailureKind.UnsupportedAudio);
        if (request.SpeakerCount is not null)
            throw new PluginDiarizationException("Nemotron diarization detects the number of speakers itself.", PluginDiarizationFailureKind.UnsupportedSpeakerCount);
        var assets = RequireAssets();
        if (!assets.IsInstalled)
            throw new PluginDiarizationException("Download the Nemotron diarization model first.", PluginDiarizationFailureKind.ModelsNotInstalled);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _idle?.Change(Timeout.Infinite, Timeout.Infinite);
            var started = Stopwatch.GetTimestamp();
            float[] probabilities;
            try
            {
                probabilities = await Task.Run(() => new NemotronStreamingDiarizer(_step ??= _openStep(assets), NemotronProfile.Offline)
                    .Run(request.Samples, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            // A session that failed is not kept: the next call opens the model again.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ReleaseStep();
                throw;
            }

            var turns = SpeakerTurns.FromProbabilities(probabilities);
            _host?.Log(PluginLogLevel.Info, $"Diarized {request.DurationSeconds:0.0} s into {turns.Select(turn => turn.SpeakerLabel).Distinct().Count()} speakers "
                + $"in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s.");
            return new PluginDiarizationResult(turns, Engine) { ModelVersion = NemotronModelAssets.Revision[..12] + "/" + NemotronProfile.Offline.Id };
        }
        finally
        {
            _idle ??= new Timer(_ => _ = UnloadDiarizationModelsAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _idle.Change(IdleUnload, Timeout.InfiniteTimeSpan);
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _idle?.Dispose();
        _idle = null;
        ReleaseStep();
        if (_ownsHttp) _http.Dispose();
    }

    private void ReleaseStep()
    {
        (_step as IDisposable)?.Dispose();
        _step = null;
    }

    private NemotronModelAssets RequireAssets() =>
        _assets ?? throw new PluginDiarizationException("The plugin is not active.", PluginDiarizationFailureKind.Configuration);
}
