using System.Diagnostics;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Diarization.Nemotron;

// Voice prints with WeSpeaker's ResNet34-LM on the CPU. The host asks for them only when the user wants voices to be
// recognized, so the model is a download of its own.
public sealed partial class NemotronDiarizationPlugin
{
    private NemotronModelAssets? _voiceAssets;
    private readonly IReadOnlyList<NemotronModelFile>? _voiceFiles;
    private readonly Func<string, IVoicePrintModel> _openVoices = VoicePrintSession.Open;

    internal NemotronDiarizationPlugin(HttpClient http, IReadOnlyList<NemotronModelFile> voiceFiles, Func<string, IVoicePrintModel> openVoices) : this(http)
    {
        _voiceFiles = voiceFiles;
        _openVoices = openVoices;
    }

    /// <inheritdoc cref="IAudioDiarizationProvider.SpeakerVoiceFingerprint" />
    public string? SpeakerVoiceFingerprint => VoicePrintSession.Fingerprint;

    /// <inheritdoc cref="IAudioDiarizationProvider.SpeakerVoiceModel" />
    public PluginModelInfo? SpeakerVoiceModel => new("wespeaker-voxceleb-resnet34-lm", "WeSpeaker ResNet34-LM")
    {
        Publisher = "WeSpeaker", SizeDescription = "~25 MB", EstimatedSizeMB = 25
    };

    /// <inheritdoc cref="IAudioDiarizationProvider.IsSpeakerVoiceModelInstalled" />
    public bool IsSpeakerVoiceModelInstalled => _voiceAssets?.IsInstalled == true;

    /// <inheritdoc cref="IAudioDiarizationProvider.PrepareSpeakerVoiceModelAsync" />
    public async Task PrepareSpeakerVoiceModelAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var assets = RequireVoiceAssets();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await assets.DownloadAsync(_http, progress, cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
        _host?.NotifyCapabilitiesChanged();
    }

    /// <inheritdoc cref="IAudioDiarizationProvider.DescribeSpeakerVoicesAsync" />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<float>>> DescribeSpeakerVoicesAsync(PluginDiarizationRequest request,
        IReadOnlyList<PluginSpeakerTurn> turns, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(turns);
        if (request.SampleRate != MelFrontend.SampleRate)
            throw new PluginDiarizationException("Voice prints need 16 kHz audio.", PluginDiarizationFailureKind.UnsupportedAudio);
        var assets = RequireVoiceAssets();
        if (!assets.IsInstalled)
            throw new PluginDiarizationException("Download the model for voices first.", PluginDiarizationFailureKind.ModelsNotInstalled);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var started = Stopwatch.GetTimestamp();
            var prints = await Task.Run(() =>
            {
                // Opened for each recording: it takes a moment only, and nothing stays in memory between recordings.
                var model = _openVoices(Path.Join(assets.Directory, VoicePrintSession.FileName));
                try { return VoicePrints.Describe(model, request.Samples, turns, progress, cancellationToken); }
                finally { (model as IDisposable)?.Dispose(); }
            }, cancellationToken).ConfigureAwait(false);
            _host?.Log(PluginLogLevel.Info, $"Described {prints.Count} voices in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s.");
            return prints;
        }
        finally { _gate.Release(); }
    }

    private NemotronModelAssets RequireVoiceAssets() =>
        _voiceAssets ?? throw new PluginDiarizationException("The plugin is not active.", PluginDiarizationFailureKind.Configuration);
}
