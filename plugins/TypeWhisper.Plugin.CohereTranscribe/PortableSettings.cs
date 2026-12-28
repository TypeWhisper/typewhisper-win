using System.Buffers.Binary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.CohereTranscribe;

public sealed partial class CohereTranscribePlugin
{
    internal const string HuggingFaceTokenSettingId = "huggingFaceToken";
    internal const string RemoveHuggingFaceTokenActionId = "remove-hugging-face-token";

    private string L(string en, string de) => PluginLocalization.Get(_host, en, de);

    /// <inheritdoc />
    public IReadOnlyList<PluginSettingsAction> SettingsActions
    {
        get
        {
            var actions = new List<PluginSettingsAction>();
            if (_assets?.HasPartialDownloads == true)
                actions.Add(new("discard-partial-downloads", L("Discard incomplete downloads", "Unvollständige Downloads verwerfen"),
                    L("Removes unfinished model and runtime downloads. Completed models are kept.",
                      "Entfernt unvollständige Modell- und Laufzeitdownloads. Vollständige Modelle bleiben erhalten."))
                    { Section = PluginSettingsSection.Transcription });
            if (_huggingFaceToken is not null)
                actions.Add(new(RemoveHuggingFaceTokenActionId, L("Remove Hugging Face token", "Hugging-Face-Token entfernen"),
                    L("Model downloads continue without a token.", "Modelldownloads laufen danach ohne Token weiter."))
                    { Section = PluginSettingsSection.Transcription });
            // The host's model rows remove downloaded models, including the selected one.
            return actions;
        }
    }

    /// <inheritdoc />
    public async Task<string?> ExecuteSettingsActionAsync(string id, CancellationToken cancellationToken)
    {
        if (id == RemoveHuggingFaceTokenActionId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await SetHuggingFaceTokenAsync(null);
            _host?.NotifyCapabilitiesChanged();
            return L("Hugging Face token removed.", "Hugging-Face-Token entfernt.");
        }
        if (id != "discard-partial-downloads") throw new InvalidOperationException("Unknown Cohere Transcribe settings action.");
        await _gate.WaitAsync(cancellationToken);
        try { await GetAssets().DiscardPartialDownloadsAsync(cancellationToken); }
        finally { _gate.Release(); }
        _host?.NotifyCapabilitiesChanged();
        return L("Incomplete downloads removed.", "Unvollständige Downloads entfernt.");
    }

    /// <inheritdoc />
    public IReadOnlyList<PluginTextSetting> TextSettings =>
    [
        new("acceleration", L("Processing device", "Verarbeitungsgerät"),
            L("Transcription and live preview run locally. Choose the processor used when the model next loads.",
              "Transkription und Live-Vorschau laufen lokal. Wähle den Prozessor für das nächste Laden des Modells.")
                + (MissingRuntimeNote() is { } note ? " " + note : ""), _accelerationPreference.ToString())
        {
            Section = PluginSettingsSection.Transcription,
            Choices = [new("Auto", L("Automatic", "Automatisch")), new("Cpu", "CPU"), new("NvidiaCuda", "NVIDIA CUDA"), new("AmdVulkan", "Vulkan")]
        },
        // The host shows a masked field that starts empty (plugin API 1.3.2); an empty field keeps the stored token.
        new(HuggingFaceTokenSettingId, L("Hugging Face token (optional)", "Hugging-Face-Token (optional)"),
            L("Not needed, the models are public. A token from your Hugging Face account can help when downloads are rate limited. " +
              "It is checked with Hugging Face, stored encrypted and sent only to huggingface.co.",
              "Nicht nötig, die Modelle sind öffentlich. Ein Token aus deinem Hugging-Face-Konto kann helfen, wenn Downloads gebremst werden. " +
              "Er wird bei Hugging Face geprüft, verschlüsselt gespeichert und nur an huggingface.co geschickt."),
            "", MaxLength: 512)
        {
            Section = PluginSettingsSection.Transcription, Kind = PluginTextSettingKind.Secret,
            Placeholder = _huggingFaceToken is null ? null : L("Token saved - enter a replacement", "Token gespeichert – Ersatz eingeben")
        }
    ];

    /// <inheritdoc />
    public async Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var host = _host ?? throw new InvalidOperationException("Activate the plugin first.");
        if (id == HuggingFaceTokenSettingId)
        {
            // An empty field means nothing was typed; the stored token stays until it is removed with the action.
            if (string.IsNullOrWhiteSpace(value)) return;
            if (!await PluginHuggingFaceTokenHelper.ValidateTokenAsync(value, _huggingFaceTokenValidationClient, cancellationToken))
                throw new ArgumentException(L("Hugging Face did not accept this token.", "Hugging Face hat diesen Token nicht angenommen."));
            await SetHuggingFaceTokenAsync(value);
            host.NotifyCapabilitiesChanged();
            return;
        }
        if (id != "acceleration" || !Enum.TryParse<TranscriptionAccelerationPreference>(value, out var preference)
            || !TextSettings.Single(setting => setting.Id == "acceleration").Choices.Any(choice => choice.Value == value))
            throw new ArgumentException("Invalid processing device.");
        host.SetSetting("acceleration", value);
        SetAccelerationPreference(preference);
        host.NotifyCapabilitiesChanged();
    }

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples,
        string? language, bool translate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var length = checked(samples.Length * 2);
        var wav = new byte[checked(44 + length)];
        "RIFF"u8.CopyTo(wav); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8)); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1); BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 16000); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 32000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2); BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36)); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), length);
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples.Span[i];
            if (!float.IsFinite(sample)) throw new ArgumentException("PCM samples must be finite.", nameof(samples));
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2), (short)Math.Clamp((int)Math.Round(Math.Clamp(sample, -1f, 1f) * 32768), short.MinValue, short.MaxValue));
        }
        return TranscribeAsync(wav, language, translate, null, cancellationToken);
    }
}
