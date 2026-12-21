using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Speechify;

/// <summary>Speechify Homer 1: English dictation over Speechify's dictation WebSocket, live and for finished audio.</summary>
public sealed partial class SpeechifyPlugin : ITranscriptionEnginePlugin, IApiKeyPlugin,
    IPluginProfileSettings, IPluginSettingsActions, IPluginConnectionSettings
{
    internal const string ModelId = "homer-1.0";
    internal const string ModelName = "Homer 1";
    /// <summary>Homer 1 transcribes English only and has no language setting.</summary>
    internal const string LanguageCode = "en";
    internal const string EnglishOnly =
        "Speechify Homer transcribes English only. Choose English or automatic detection as the language, or another engine for other languages.";

    /// <summary>
    /// 270 seconds of 16 kHz PCM16 WAV, below Speechify's five minutes per dictation. The host splits longer audio at quiet
    /// points into pieces of this size.
    /// </summary>
    internal const int MaximumWavBytes = 44 + 270 * SpeechifyDictation.SampleRate * 2;
    /// <summary>Finished audio goes out in frames of four seconds, as fast as the socket takes them; 270 s took 3.2 s in our tests.</summary>
    internal const int BatchFrameBytes = 4 * SpeechifyDictation.SampleRate * 2;

    /// <summary>Opens a dictation socket with a key and a <c>formatting_style</c>.</summary>
    internal delegate Task<ISpeechifySocket> SocketFactory(string key, string formattingStyle, CancellationToken ct);

    private readonly SocketFactory _connect;
    private readonly Func<Func<CancellationToken, Task<SpeechifyField?>>?> _fieldReader;
    private IPluginHostServices? _host;
    private string? _apiKey;
    private Configuration _configuration = new(SpeechifyStyles.Formal, false, "api-key");
    private sealed record Configuration(string? Style, bool SendsFieldContext, string? SecretName);

    /// <summary>Creates the provider with its own WebSocket connections.</summary>
    public SpeechifyPlugin() : this(SpeechifyWebSocket.ConnectAsync) { }
    internal SpeechifyPlugin(SocketFactory connect, Func<Func<CancellationToken, Task<SpeechifyField?>>?>? fieldReader = null)
    {
        _connect = connect;
        _fieldReader = fieldReader ?? SpeechifyContext.HostFieldReader;
    }

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.speechify";
    /// <inheritdoc />
    public string PluginName => "Speechify";
    /// <inheritdoc />
    public string PluginVersion => "1.0.0";
    /// <inheritdoc />
    public string ProviderId => "speechify";
    /// <inheritdoc />
    public string ProviderDisplayName => PluginName;
    /// <inheritdoc />
    public bool IsConfigured => _host is not null && !string.IsNullOrWhiteSpace(_apiKey);
    /// <inheritdoc />
    public int MaximumAudioUploadBytes => MaximumWavBytes;
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
        [new(ModelId, ModelName) { LanguageCodes = [LanguageCode], LanguageCount = 1, IsRecommended = true }];
    /// <inheritdoc />
    public string? SelectedModelId => ModelId;
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    /// <remarks>Dictations stream while they are recorded.</remarks>
    public bool SupportsStreaming => true;
    /// <inheritdoc />
    public bool SupportsStreamingCompletion => true;
    /// <inheritdoc />
    public bool SupportsDictionaryTerms => true;
    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;
    /// <inheritdoc />
    public DictionaryTermsBudget DictionaryTermsBudget => SpeechifyContext.TermsBudget;
    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages { get; } = [LanguageCode];
    internal string Style => SpeechifyStyles.Normalize(_configuration.Style);
    internal bool SendsFieldContext => _configuration.SendsFieldContext;

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginHostServices host)
    {
        var saved = host.GetSetting<Configuration>("configuration") ?? new(SpeechifyStyles.Formal, false, "api-key");
        var normalized = saved with { Style = SpeechifyStyles.Normalize(saved.Style) };
        var key = normalized.SecretName is null ? null : await host.LoadSecretAsync(normalized.SecretName);
        if (saved != normalized) host.SetSetting("configuration", normalized);
        _configuration = normalized;
        _apiKey = NormalizeKey(key);
        _host = host;
    }

    /// <inheritdoc />
    public Task DeactivateAsync() { _host = null; _apiKey = null; return Task.CompletedTask; }

    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        if (modelId != ModelId) throw new ArgumentException("Unknown Speechify model.", nameof(modelId));
    }

    /// <inheritdoc />
    /// <remarks>Every dictionary the host clips to the budget fits a live dictation.</remarks>
    public bool SupportsStreamingForPrompt(string? prompt) => true;

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) => StartStreamAsync([language], null, ct);
    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamAsync(languageHints, null, ct);
    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct) =>
        StartStreamAsync(languageHints, prompt, ct);

    private async Task<IStreamingSession> StartStreamAsync(IReadOnlyList<string?> languageHints, string? prompt, CancellationToken ct)
    {
        // Read before the first await: the host offers the field only during this call.
        var readField = SendsFieldContext ? _fieldReader() : null;
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        CheckLanguages(languageHints);
        var style = Style;
        var terms = SpeechifyContext.Terms(prompt);
        // The field is read once, while the first dictation opens; later dictations of a long recording send the same context.
        var field = readField is null ? null : ReadFieldOnceAsync(readField);
        _host?.Log(PluginLogLevel.Info, $"Speechify live session: style {style}, {terms.Count} term(s), field context {field is not null}.");
        var session = await SpeechifyStreamingSession.StartAsync((onPartial, onSpeech, token) => SpeechifyDictation.OpenAsync(
            connect => _connect(key, SpeechifyStyles.FormattingStyle(style), connect),
            async contextToken => SpeechifyContext.Message(terms, field is null ? null : await field.WaitAsync(contextToken).ConfigureAwait(false)),
            onPartial, onSpeech, ct: token), style == SpeechifyStyles.Verbatim, ct).ConfigureAwait(false);
        return session;
    }

    /// <summary>One read of the field; a failed or late read sends no field.</summary>
    private static async Task<SpeechifyField?> ReadFieldOnceAsync(Func<CancellationToken, Task<SpeechifyField?>> read)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { return await read(limit.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Recordings, files and dictations without a live session go over the same WebSocket, faster than real time. A
    /// dictation gets the formatted text, everything else the words as spoken.
    /// </remarks>
    public async Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
    {
        var verbatim = Style == SpeechifyStyles.Verbatim || TranscriptionRequestContext.Purpose != TranscriptionPurpose.Dictation;
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (translate) throw new NotSupportedException("Speechify does not support translation.");
        CheckLanguages([language]);
        var pcm = Pcm16(wavAudio);
        var style = Style;
        var context = SpeechifyContext.Message(SpeechifyContext.Terms(prompt), null);
        var started = Stopwatch.StartNew();
        var texts = new List<string>();
        // The host splits long audio; anything longer still stays below Speechify's five minutes per dictation.
        for (var offset = 0; offset < pcm.Length; offset += MaximumWavBytes - 44)
        {
            var piece = pcm.AsMemory(offset, Math.Min(MaximumWavBytes - 44, pcm.Length - offset));
            await using var dictation = await SpeechifyDictation.OpenAsync(token => _connect(key, SpeechifyStyles.FormattingStyle(style), token),
                _ => Task.FromResult(context), ct: ct).ConfigureAwait(false);
            await dictation.SendAudioAsync(piece, BatchFrameBytes, ct).ConfigureAwait(false);
            texts.Add((await dictation.FinishAsync(FinishTimeout(piece.Length), ct).ConfigureAwait(false)).Output(verbatim));
        }
        _host?.Log(PluginLogLevel.Info, $"Speechify returned the {(verbatim ? "transcript" : "text")} of {pcm.Length / 32_000.0:0.0} s after {started.ElapsedMilliseconds} ms.");
        return new(SpeechifyStreamingSession.Joined(texts), LanguageCode, pcm.Length / 32_000.0, NoSpeechProbability: null);
    }

    /// <summary>Thirty seconds plus a quarter of the audio's duration.</summary>
    internal static TimeSpan FinishTimeout(int pcmBytes) => TimeSpan.FromSeconds(30 + pcmBytes / 2.0 / SpeechifyDictation.SampleRate / 4);

    /// <summary>
    /// Homer 1 writes English and has no language setting. Another language asked for by name fails instead of coming back
    /// as English words; automatic detection and no language pass.
    /// </summary>
    internal static void CheckLanguages(IReadOnlyList<string?> languages)
    {
        var named = languages.Select(language => language?.Trim()).Where(language => !string.IsNullOrEmpty(language)
            && !string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 0 || named.Any(language => language!.Split('-', '_')[0].Equals(LanguageCode, StringComparison.OrdinalIgnoreCase))) return;
        throw new PluginRequestException(EnglishOnly, PluginRequestFailureKind.InvalidRequest, isTransient: false);
    }

    /// <summary>The samples of a 16 kHz mono PCM16 WAV, which the host always sends.</summary>
    internal static byte[] Pcm16(byte[] wav)
    {
        if (wav.Length < 12 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" || Encoding.ASCII.GetString(wav, 8, 4) != "WAVE")
            throw new ArgumentException("Audio must be a 16 kHz mono PCM16 WAV file.", nameof(wav));
        var offset = 12;
        var format = false;
        while (offset + 8 <= wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, offset, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 4));
            offset += 8;
            // An open data size (streamed WAV) and a size past the end both mean the data runs to the end.
            var length = size < 0 ? wav.Length - offset : Math.Min(size, wav.Length - offset);
            if (id == "fmt " && length >= 16)
            {
                var span = wav.AsSpan(offset);
                format = BinaryPrimitives.ReadInt16LittleEndian(span) == 1 && BinaryPrimitives.ReadInt16LittleEndian(span[2..]) == 1
                    && BinaryPrimitives.ReadInt32LittleEndian(span[4..]) == SpeechifyDictation.SampleRate && BinaryPrimitives.ReadInt16LittleEndian(span[14..]) == 16;
            }
            else if (id == "data")
            {
                if (!format) break;
                return wav.AsSpan(offset, length - length % 2).ToArray();
            }
            offset += length + (length % 2);
        }
        throw new ArgumentException("Audio must be a 16 kHz mono PCM16 WAV file.", nameof(wav));
    }

    private string RequireKey() => IsConfigured ? _apiKey! : throw new PluginRequestException("Configure a Speechify API key first.", PluginRequestFailureKind.Configuration);

    /// <inheritdoc />
    public void Dispose() { _apiKey = null; _host = null; }
}

/// <summary>Which text of a dictation TypeWhisper uses.</summary>
internal static class SpeechifyStyles
{
    /// <summary>Homer's formatted text in the <c>formal</c> style: full sentences, filler words and false starts removed, numbers and lists formatted.</summary>
    internal const string Formal = "formal";
    internal const string Casual = "casual";
    internal const string VeryCasual = "very_casual";
    /// <summary>The words as heard (<c>transcript</c>), punctuated but not reworded.</summary>
    internal const string Verbatim = "verbatim";
    internal static readonly IReadOnlyList<string> All = [Formal, Casual, VeryCasual, Verbatim];

    internal static string Normalize(string? style) => style is not null && All.Contains(style) ? style : Formal;

    /// <summary><c>formatting_style</c> of the dictation. The verbatim transcript does not depend on it.</summary>
    internal static string FormattingStyle(string style) => style is Casual or VeryCasual ? style : Formal;
}
