using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TypeWhisper.Plugin.TinyAsr;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

public sealed class TinyAsrTests : IDisposable
{
    private const int Second = 16_000;
    private static readonly TinyAsrFile Voice = File_("voice", "vad"), Lid = File_("lid", "en");
    private static readonly TinyAsrPack German = new("fr-de", File_("fr-de.tzf", "de fr"), [new("de"), new("fr")]);
    private static readonly TinyAsrPack English = new("en-ru-uk", File_("en-ru-uk.tzf", "en ru uk"), [new("en"), new("ru"), new("uk")]);
    private readonly string _root = Path.Join(Path.GetTempPath(), "tinyasr-" + Guid.NewGuid().ToString("N"));
    private readonly Server _server = new();
    private readonly Host _host;
    private readonly TinyAsrPlugin _plugin;

    public TinyAsrTests()
    {
        Directory.CreateDirectory(_root);
        _host = new(_root);
        var http = new HttpClient(_server);
        _plugin = new(http, FakeHelper.Path, (directory, refusal) => new(http, directory, refusal, "https://models.test/", Voice, Lid, [German, English]));
        _plugin.ActivateAsync(_host).GetAwaiter().GetResult();
    }

    private string Models => Path.Join(_root, "Models", TinyAsrCatalog.Revision[..12]);
    private static TinyAsrFile File_(string name, string content) { var data = Zip(content); return new(name, data.Length, Convert.ToHexString(SHA256.HashData(data))); }
    private static byte[] Zip(string content)
    {
        using var data = new MemoryStream();
        using (var zip = new GZipStream(data, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(Encoding.UTF8.GetBytes(content));
        return data.ToArray();
    }

    private async Task InstallAsync(params TinyAsrPack[] packs)
    {
        foreach (var pack in packs) await _plugin.DownloadModelAsync(pack.Id, null, default);
        _plugin.SelectModel(packs[0].Id);
    }

    private Task<PluginTranscriptionResult> TranscribeAsync(string? language, int seconds = 2, CancellationToken ct = default) =>
        _plugin.TranscribePcmAsync(new float[seconds * Second], language, false, ct);

    // Languages --------------------------------------------------------------------------------

    [Theory]
    [InlineData("de", "fr-de", "de")]
    [InlineData("de-AT", "fr-de", "de")]
    [InlineData("en_US", "en-ru-uk", "en")]
    [InlineData("pt-BR", "en-es-it-pt", "pt")]
    [InlineData("nb-NO", "nl-sv-no-da-is-af", "no-Bokmål")]
    [InlineData("zh", "zh", "zh-Hans")]
    [InlineData("zh-TW", "zh", "zh-Hant")]
    [InlineData("zh-Hant-HK", "zh", "zh-Hant")]
    [InlineData("sr-Latn-RS", "bg-sr-hr-bs-sl-mk", "sr_latn")]
    [InlineData("uz-Cyrl", "uz", "uz-Cyrl")]
    public void A_language_finds_its_pack(string code, string pack, string engine)
    {
        var target = TinyAsrCatalog.Target(code, TinyAsrCatalog.Packs)!;
        Assert.Equal((pack, engine), (target.Pack.Id, target.Language.EngineCode));
    }

    [Fact]
    public void The_catalog_names_every_file_once()
    {
        Assert.Null(TinyAsrCatalog.Target("tlh", TinyAsrCatalog.Packs));
        Assert.Null(TinyAsrCatalog.Target("", TinyAsrCatalog.Packs));
        var files = TinyAsrCatalog.Packs.Select(pack => pack.File).Append(TinyAsrCatalog.VoiceActivity).Append(TinyAsrCatalog.LanguageDetector).ToArray();
        Assert.All(files, file => Assert.True(file.Sha256.Length == 64 && file.Size > 1_000_000));
        Assert.Equal(files.Length, files.DistinctBy(file => file.Sha256).DistinctBy(file => file.Name).Count());
        Assert.Equal(TinyAsrCatalog.Packs.Count, TinyAsrCatalog.Packs.Select(pack => TinyAsrCatalog.Describe(pack, CultureInfo.GetCultureInfo("en"))).Distinct().Count());
        // Candidates of a language in two scripts or two packs would compete with themselves.
        var all = TinyAsrCatalog.Candidates([], TinyAsrCatalog.Packs).Select(target => target.Language.Code.Split('-')[0]).ToArray();
        Assert.Equal(all.Length, all.Distinct().Count());
    }

    [Fact]
    public void Packs_are_named_in_the_language_of_the_app()
    {
        Assert.Equal("German, French", TinyAsrCatalog.Describe(German, CultureInfo.GetCultureInfo("en")));
        Assert.Equal("Deutsch, Französisch", TinyAsrCatalog.Describe(German, CultureInfo.GetCultureInfo("de")));
        // None is recommended: other local models make fewer mistakes.
        Assert.Contains(_plugin.TranscriptionModels, model => model.DisplayName == "TinyASR · English, Russian, Ukrainian");
        Assert.DoesNotContain(_plugin.TranscriptionModels, model => model.IsRecommended);
        _host.CurrentLanguage = "de";
        Assert.Contains(_plugin.TranscriptionModels, model => model.DisplayName == "TinyASR · Deutsch, Französisch");
    }

    [Fact]
    public async Task The_app_gets_every_pack_with_its_languages_in_the_order_of_preference()
    {
        using var http = new HttpClient(_server, disposeHandler: false);
        using var plugin = new TinyAsrPlugin(http, FakeHelper.Path);
        await plugin.ActivateAsync(_host);
        Assert.True(plugin.ModelsAreLanguagePacks);
        Assert.Equal(TinyAsrCatalog.Packs.Select(pack => pack.Id), plugin.TranscriptionModels.Select(model => model.Id));
        Assert.All(plugin.TranscriptionModels, model => Assert.NotEmpty(model.LanguageCodes));
    }

    [Fact]
    public async Task Any_downloaded_pack_makes_the_plugin_ready()
    {
        await _plugin.DownloadModelAsync(German.Id, null, default);
        Assert.Equal((German.Id, true), (_plugin.SelectedModelId, _plugin.IsConfigured));
        await _plugin.DownloadModelAsync(English.Id, null, default);
        Assert.Equal(German.Id, _plugin.SelectedModelId);
        await _plugin.DeactivateAsync();
        _host.SetSetting<string?>("selectedModel", null);
        await _plugin.ActivateAsync(_host);
        Assert.True(_plugin.IsConfigured);
    }

    // Files ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pack_brings_the_shared_files_and_the_last_one_takes_them_along()
    {
        var progress = new List<double>();
        await _plugin.DownloadModelAsync(German.Id, new Reporter(progress.Add), default);
        Assert.Equal(["fr-de.tzf", "lid", "voice"], Directory.GetFiles(Models).Select(Path.GetFileName).Order());
        Assert.Equal("de fr", File.ReadAllText(Path.Join(Models, "fr-de.tzf")));
        Assert.Equal(1, progress[^1]);
        Assert.Equal(progress.Order(), progress);
        Assert.True(_plugin.IsModelDownloaded(German.Id));
        Assert.False(_plugin.IsModelDownloaded(English.Id));
        Assert.Equal(["de", "fr"], _plugin.SupportedLanguages);

        await InstallAsync(English);
        Assert.Equal(4, _server.Requests);
        await _plugin.RemoveModelAsync(English.Id, default);
        Assert.Equal((German.Id, true), (_plugin.SelectedModelId, _plugin.IsConfigured));
        await _plugin.RemoveModelAsync(German.Id, default);
        Assert.Null(_plugin.SelectedModelId);
        Assert.False(_plugin.IsConfigured);
        Assert.Empty(Directory.GetFiles(Models));
    }

    [Fact]
    public async Task A_damaged_or_refused_download_leaves_nothing()
    {
        _server.Damage = "fr-de.tzf";
        await Assert.ThrowsAsync<InvalidDataException>(() => _plugin.DownloadModelAsync(German.Id, null, default));
        Assert.Equal(["lid", "voice"], Directory.GetFiles(Models).Select(Path.GetFileName).Order());
        Assert.False(_plugin.IsModelDownloaded(German.Id));

        _host.SetSetting(PluginHostSettings.ModelDownloadRefusal, "Your organization does not allow it.");
        var before = _server.Requests;
        Assert.Equal("Your organization does not allow it.", (await Assert.ThrowsAsync<InvalidOperationException>(() => _plugin.DownloadModelAsync(German.Id, null, default))).Message);
        Assert.Equal(before, _server.Requests);
    }

    [Fact]
    public async Task Without_a_pack_the_user_is_told_what_is_missing()
    {
        Assert.Contains("language pack", (await Assert.ThrowsAsync<InvalidOperationException>(() => TranscribeAsync("de"))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _plugin.LoadModelAsync(German.Id, default));
        await InstallAsync(German);
        Assert.Contains("English", (await Assert.ThrowsAsync<InvalidOperationException>(() => TranscribeAsync("en"))).Message);
        Assert.Contains("does not support", (await Assert.ThrowsAsync<InvalidOperationException>(() => TranscribeAsync("eo"))).Message);
        Assert.Null(_plugin.HelperProcessId);
        await Assert.ThrowsAsync<NotSupportedException>(() => _plugin.TranscribePcmAsync(new float[Second], "de", true, default));

        // Removed or damaged behind the back of the app.
        File.WriteAllText(Path.Join(Models, German.File.Name), "broken");
        await Assert.ThrowsAsync<InvalidDataException>(() => TranscribeAsync("de"));
        File.Delete(Path.Join(Models, German.File.Name));
        Assert.False(_plugin.IsConfigured);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TranscribeAsync("de"));
    }

    // Recordings -------------------------------------------------------------------------------

    [Fact]
    public async Task A_recording_is_transcribed_with_the_pack_of_its_language()
    {
        await InstallAsync(German, English);
        var result = await TranscribeAsync("de", 70);
        Assert.Equal(("de 1120000.", "de", 70d), (result.Text, result.DetectedLanguage, result.DurationSeconds));
        Assert.Equal([" de", " 1120000."], result.TokenTimings.Select(word => word.Text));
        Assert.Equal(new(result.Text, 0, 1), Assert.Single(result.Segments));

        // The detector hears English.
        Assert.Equal("en", (await _plugin.TranscribePcmWithLanguageHintsAsync(new float[Second], ["de", "en"], false, null, default)).DetectedLanguage);
        Assert.Equal("en", (await TranscribeAsync(null)).DetectedLanguage);
        Assert.Equal("fr", (await _plugin.TranscribePcmWithLanguageHintsAsync(new float[Second], ["fr"], false, null, default)).DetectedLanguage);
        Assert.Equal("", (await _plugin.TranscribePcmAsync(ReadOnlyMemory<float>.Empty, "de", false, default)).Text);
    }

    [Fact]
    public async Task Without_speech_there_is_no_text()
    {
        await InstallAsync(German, English);
        File.WriteAllText(Path.Join(Models, "lid"), "nothing");
        Assert.Equal("", (await TranscribeAsync(null)).Text);
    }

    [Fact]
    public async Task Dictionary_terms_reach_the_engine_and_keep_their_spelling()
    {
        await InstallAsync(German);
        var prompt = PluginDictionaryTerms.CreateStructuredPrompt(["TypeWhisper", "Kafka"], _plugin.DictionaryTermsBudget);
        Assert.Equal("de TypeWhisper kafka 16000.", (await _plugin.TranscribePcmWithPromptAsync(new float[Second], "de", false, prompt, default)).Text);
        Assert.True(_plugin.DictionaryTermsBudget.MaxTerms == 64 && ((ITranscriptionEnginePlugin)_plugin).SupportsStreamingForPrompt(prompt));
    }

    [Fact]
    public void Only_terms_with_capitals_inside_are_respelled()
    {
        var terms = new TinyAsrTerms(["TypeWhisper", "PostgreSQL", "Notion", "IT", "Claude Code"]);
        string Spelled(string text) => TinyAsrText.Join(terms.Spell([.. text.Split(' ').Select(word => new TinyAsrWord(word, 0, 1))]));
        Assert.Equal("Mit TypeWhisper. Und TypeWhisper-App, \"TypeWhisper\"!", Spelled("Mit Typewhisper. Und typewhisper-App, \"Type Whisper\"!"));
        Assert.Equal("TypeWhispers Version von PostgreSQL", Spelled("Typewhispers Version von Postgresql"));
        Assert.Equal("a notion of it, I type, whisper and typewhisperer", Spelled("a notion of it, I type, whisper and typewhisperer"));
    }

    [Fact]
    public void Text_and_sentences_follow_the_words()
    {
        TinyAsrWord[] words = [new("Guten", 0, 1), new("Tag.", 1, 2), new("Wie", 3, 4), new("geht's?“", 4, 5), new("你", 5, 6), new("好", 6, 7, true)];
        var result = TinyAsrText.Result(words, "de", 8);
        Assert.Equal("Guten Tag. Wie geht's?“ 你好", result.Text);
        Assert.Equal([new("Guten Tag.", 0, 2), new("Wie geht's?“", 3, 5), new("你好", 5, 7)], result.Segments);
    }

    // Live -------------------------------------------------------------------------------------

    [Fact]
    public async Task Text_appears_while_the_user_speaks()
    {
        await InstallAsync(German);
        var (stream, seen) = await StreamAsync("de");
        await stream.SendAudioAsync(new byte[Second], default);
        await stream.SendAudioAsync(new byte[Second], default);
        await stream.FinalizeAsync(default);
        await stream.DisposeAsync();
        Assert.Equal([new("de 8000", false), new("de 16000", false), new("de 16000.", true) { DetectedLanguage = "de" }], seen);
    }

    [Fact]
    public async Task With_several_languages_the_stream_waits_until_one_is_clear()
    {
        await InstallAsync(German, English);
        var (stream, seen) = await StreamAsync("de", "en");
        for (var half = 0; half < 2; half++) await stream.SendAudioAsync(new byte[Second], default);
        Assert.Empty(seen);
        await stream.SendAudioAsync(new byte[Second], default);
        // Nothing of what was heard before is lost.
        Assert.Equal("en 24000", seen[^1].Text);
        await stream.FinalizeAsync(default);
        Assert.Equal(new("en 24000.", true) { DetectedLanguage = "en" }, seen[^1]);
        await stream.DisposeAsync();

        // A word that is over before the language is clear still gets its text.
        (stream, seen) = await StreamAsync("de", "en");
        await stream.SendAudioAsync(new byte[Second / 2], default);
        await stream.FinalizeAsync(default);
        await stream.DisposeAsync();
        Assert.Equal("en 4000.", Assert.Single(seen, update => update.IsFinal).Text);
    }

    private async Task<(IStreamingSession, List<StreamingTranscriptEvent>)> StreamAsync(params string[] languages)
    {
        var stream = await _plugin.StartStreamingWithLanguageHintsAndPromptAsync(languages, null, default);
        var seen = new List<StreamingTranscriptEvent>();
        stream.TranscriptReceived += seen.Add;
        return (stream, seen);
    }

    // The helper program -----------------------------------------------------------------------

    [Fact]
    public async Task A_crash_during_a_recording_starts_the_program_again()
    {
        await InstallAsync(German);
        await _plugin.LoadModelAsync(German.Id, default);
        var first = _plugin.HelperProcessId;
        Tell("crash");
        Assert.Equal("de 32000.", (await TranscribeAsync("de")).Text);
        Assert.NotNull(first);
        Assert.NotEqual(first, _plugin.HelperProcessId);
        await EndedAsync(first.Value);
    }

    [Fact]
    public async Task A_crash_while_speaking_fails_the_stream_and_the_recording_is_transcribed_afterwards()
    {
        await InstallAsync(German);
        var (stream, _) = await StreamAsync("de");
        Tell("crash");
        await Assert.ThrowsAsync<TinyAsrStoppedException>(() => stream.SendAudioAsync(new byte[Second], default));
        await stream.DisposeAsync();
        Assert.Equal("de 32000.", (await TranscribeAsync("de")).Text);
    }

    [Fact]
    public async Task A_missing_program_is_reported()
    {
        await InstallAsync(German);
        using var http = new HttpClient(_server, disposeHandler: false);
        using var plugin = new TinyAsrPlugin(http, Path.Join(_root, "gone.exe"), (directory, refusal) => new(http, directory, refusal, "https://models.test/", Voice, Lid, [German]));
        await plugin.ActivateAsync(_host);
        Assert.Contains("could not be started", (await Assert.ThrowsAsync<TinyAsrStoppedException>(() => plugin.TranscribePcmAsync(new float[Second], "de", false, default))).Message);
    }

    [Fact]
    public async Task Canceling_ends_a_transcription_at_once_and_the_next_one_works()
    {
        await InstallAsync(German);
        await _plugin.LoadModelAsync(German.Id, default);
        var process = _plugin.HelperProcessId;
        Tell("hang");
        using var cancel = new CancellationTokenSource(200);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TranscribeAsync("de", ct: cancel.Token));
        Assert.InRange(watch.ElapsedMilliseconds, 0, 5000);
        Assert.Equal("de 32000.", (await TranscribeAsync("de")).Text);
        Assert.Equal(process, _plugin.HelperProcessId);
    }

    [Fact]
    public async Task Ending_a_stream_ends_a_call_that_still_waits()
    {
        await InstallAsync(German);
        var (stream, _) = await StreamAsync("de");
        Tell("hang");
        var waiting = stream.SendAudioAsync(new byte[Second], default);
        await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task Unloading_ends_the_program_after_the_last_transcription()
    {
        await InstallAsync(German);
        var (stream, seen) = await StreamAsync("de");
        var process = _plugin.HelperProcessId!.Value;
        var unload = _plugin.UnloadModelAsync();
        await stream.SendAudioAsync(new byte[Second], default);
        await stream.FinalizeAsync(default);
        Assert.Equal("de 8000.", seen[^1].Text);
        Assert.False(unload.IsCompleted);
        await stream.DisposeAsync();
        await unload.WaitAsync(TimeSpan.FromSeconds(5));
        await EndedAsync(process);
        Assert.Null(_plugin.HelperProcessId);
        Assert.Equal("de 32000.", (await TranscribeAsync("de")).Text);
    }

    [Fact]
    public async Task Turning_the_plugin_off_ends_the_program()
    {
        await InstallAsync(German);
        await TranscribeAsync("de");
        var process = _plugin.HelperProcessId!.Value;
        await _plugin.DeactivateAsync();
        await EndedAsync(process);
        await _plugin.ActivateAsync(_host);
        Assert.Equal("fr-de", _plugin.SelectedModelId);
    }

    [Fact]
    public async Task Packs_of_the_revision_before_are_kept()
    {
        await InstallAsync(German);
        await _plugin.DeactivateAsync();
        Directory.Move(Models, Path.Join(_root, "Models", TinyAsrCatalog.PreviousRevision[..12]));
        var requests = _server.Requests;
        await _plugin.ActivateAsync(_host);
        Assert.True(_plugin.IsModelDownloaded("fr-de"));
        Assert.Equal(("fr-de", requests), (_plugin.SelectedModelId, _server.Requests));
        Assert.Equal([Models], Directory.GetDirectories(Path.Join(_root, "Models")));
    }

    // The package ------------------------------------------------------------------------------

    [Fact]
    public void The_package_carries_license_and_source_of_the_program()
    {
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "manifest.json")));
        Assert.Equal(_plugin.PluginVersion, manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal(_plugin.PluginId, manifest.RootElement.GetProperty("id").GetString());
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Helper", "LICENSE")));
        foreach (var file in new[] { "THIRD-PARTY-LICENSES.txt", "source/src/main.rs", "source/Cargo.lock", "source/PROTOCOL.md" })
            Assert.True(File.Exists(Path.Join(AppContext.BaseDirectory, "Helper", file)), file);
        var notices = File.ReadAllText(Path.Join(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md"));
        Assert.Contains(TinyAsrCatalog.Revision, notices);
        var licenses = File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Helper", "THIRD-PARTY-LICENSES.txt"));
        Assert.Contains("Apache License 2.0 (tinyasr and its models)", licenses);
        // The program names the same revision of TinyASR as its source.
        var revision = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Helper", "source", "Cargo.toml")), "rev = \"([0-9a-f]{40})\"").Groups[1].Value;
        Assert.Contains(revision, notices);
    }

    private void Tell(string what) => File.WriteAllText(Path.Join(Models, what), "");

    private static async Task EndedAsync(int process)
    {
        for (var i = 0; i < 100; i++)
        {
            try { using var running = Process.GetProcessById(process); if (running.HasExited) return; }
            catch (ArgumentException) { return; }
            await Task.Delay(50);
        }
        Assert.Fail("The helper program still runs.");
    }

    public void Dispose()
    {
        _plugin.UnloadModelAsync().Wait(TimeSpan.FromSeconds(5));
        _plugin.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Reporter(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }

    private sealed class Server : HttpMessageHandler
    {
        internal string? Damage { get; set; }
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var name = Path.GetFileNameWithoutExtension(request.RequestUri!.LocalPath);
            var content = name switch { "voice" => "vad", "lid" => "en", "fr-de.tzf" => "de fr", "en-ru-uk.tzf" => "en ru uk", _ => throw new InvalidOperationException(name) };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip(name == Damage ? "damaged" : content)) });
        }
    }

    private sealed class Host(string directory) : IPluginHostServices, IPluginLocalization
    {
        private readonly Dictionary<string, object?> _settings = [];
        public string PluginDataDirectory => directory;
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IReadOnlyList<string> AvailableProfileNames => [];
        public IPluginEventBus EventBus => throw new NotSupportedException();
        public IPluginLocalization Localization => this;
        public string CurrentLanguage { get; set; } = "en-DE";
        public IReadOnlyList<string> AvailableLanguages => ["en"];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) => string.Format(CultureInfo.InvariantCulture, key, args);
        public Task StoreSecretAsync(string key, string value) => throw new NotSupportedException();
        public Task<string?> LoadSecretAsync(string key) => throw new NotSupportedException();
        public Task DeleteSecretAsync(string key) => throw new NotSupportedException();
        public T? GetSetting<T>(string key) => _settings.TryGetValue(key, out var value) ? (T?)value : default;
        public void SetSetting<T>(string key, T value) => _settings[key] = value;
        public void Log(PluginLogLevel level, string message) { }
        public void NotifyCapabilitiesChanged() { }
    }
}
