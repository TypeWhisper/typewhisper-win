using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

// "--dlls <file>...": loads each native file as .NET does for a full path, one process per file from the caller.
if (args[0] == "--dll")
{
    if (System.Runtime.InteropServices.NativeLibrary.TryLoad(Path.GetFullPath(args[1]), out _)) { Console.WriteLine("loads"); return; }
    try { System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(args[1])); } catch (Exception ex) { Console.WriteLine(ex.GetType().Name + " " + ex.Message.Replace(Path.GetFullPath(args[1]), "...")[..Math.Min(90, ex.Message.Replace(Path.GetFullPath(args[1]), "...").Length)]); }
    return;
}
// args: profile directory, history entries, plugin ids. Synthetic data only. "--local <profile>" adds the Parakeet and vocabulary models.
if (args[0] == "--local")
{
    var profile = Path.GetFullPath(args[1]); using var downloads = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    var models = Path.Combine(profile, "PluginData", "com.typewhisper.sherpa-onnx", "Models", "parakeet-tdt-0.6b"); Directory.CreateDirectory(models);
    await Parallel.ForEachAsync(new[] { "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt" }, async (name, ct) =>
    {
        await using var input = await downloads.GetStreamAsync("https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8/resolve/2bda32ec70b097a55adaa07d9a7173915b43cc78/" + name, ct);
        await using var output = File.Create(Path.Combine(models, name)); await input.CopyToAsync(output, ct);
    });
    await new TypeWhisper.Plugin.ParakeetCtc.CtcModelAssets(downloads).EnsureAsync(Path.Combine(profile, "PluginData", "com.typewhisper.parakeet-ctc", "model"), default, Console.WriteLine);
    new VocabularyHostServices(Path.Combine(profile, "PluginData", "com.typewhisper.sherpa-onnx")).SetSetting("SelectedModelId", "parakeet-tdt-0.6b");
    new DictionaryService(Path.Combine(profile, "dictionary.json")).AddEntry(new() { Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term, Original = "TypeWhisper" });
    return;
}
// "--select <profile> <provider> <plugin>": the saved dictation provider. "--api <profile>": the HTTP interface is on.
if (args[0] == "--select")
{
    var dictation = new VocabularyHostServices(Path.Combine(Path.GetFullPath(args[1]), "Dictation"));
    dictation.SetSetting("Provider", args[2]); dictation.SetSetting("ProviderPluginId", args[3]);
    return;
}
// "--install <profile> <plugin> <zip>": a package built here, installed by the app's own store.
if (args[0] == "--install")
{
    var target = Path.GetFullPath(args[1]); var package = File.ReadAllBytes(args[3]);
    using var feed = new HttpClient(); var listed = (await new PortablePluginCatalog(feed).FetchAsync()).Single(e => e.Id == args[2]);
    using var local = new HttpClient(new LocalPackage(package));
    var target2 = new PortablePluginStore(Path.Combine(target, "PluginPackages"), new Version(1, 4, 2), local, id => new VocabularyHostServices(Path.Combine(target, "PluginData", id)));
    await target2.InitializeAsync();
    using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(package))) using (var manifest = zip.GetEntry("manifest.json")!.Open()) using (var json = System.Text.Json.JsonDocument.Parse(manifest)) listed = listed with { Version = json.RootElement.GetProperty("version").GetString()! };
    await target2.InstallAsync(listed with { Size = package.Length, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(package)) });
    new VocabularyHostServices(Path.Combine(target, "PluginData", args[2])).SetSetting("Enabled", true);
    Console.WriteLine($"{args[2]} built here {target2.InstalledVersion(args[2])} {package.Length:N0} bytes, published {listed.Size:N0} bytes");
    return;
}
// "--run <profile> <plugin>...": the app's own plugin host uses each plugin for real, all of them in this process.
if (args[0] == "--run")
{
    var profile = Path.GetFullPath(args[1]); using var web = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
    var packages = new PortablePluginStore(Path.Combine(profile, "PluginPackages"), new Version(1, 4, 2), web, id => new VocabularyHostServices(Path.Combine(profile, "PluginData", id)));
    await packages.InitializeAsync();
    await using var registry = new PortablePluginRuntimeRegistry(packages, new Version(1, 4, 2), id => new VocabularyHostServices(Path.Combine(profile, "PluginData", id)));
    await registry.InitializeAsync();
    foreach (var id in args.Skip(2))
    {
        if (id.StartsWith('-')) { Console.WriteLine($"== {Environment.GetEnvironmentVariable("RUN_LABEL")} | {id[1..]} disabled {await registry.SetEnabledAsync(id[1..], false)}"); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); continue; }
        var clock = System.Diagnostics.Stopwatch.StartNew(); string answer;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(9)); var ct = limit.Token;
            if (id.Contains("gemma") || id.Contains("llm"))
            {
                var model = id.Contains("gemma") ? "gemma3-4b-q4" : "qwen3.5-2b-q4";
                await registry.UseConfigurationAsync(id, async (plugin, token) =>
                {
                    var local = (TypeWhisper.PluginSDK.ILocalLlmModelManagement)plugin;
                    if (!local.LocalModels.Single(m => m.Model.Id == model).Downloaded) await local.DownloadModelAsync(model, null, token);
                    await local.LoadModelAsync(model, token); return true;
                }, ct);
                var provider = registry.LlmProviders.Single(p => p.PluginId == id);
                answer = "text: " + (await registry.UseLlmAsync(provider.SelectionId, (llm, token) => llm.ProcessAsync("Answer with one word.", "What is the capital of France?", model, token), ct)).ReplaceLineEndings(" ");
                if (Environment.GetEnvironmentVariable("PROMPTS") == "1")
                    foreach (var (system, user) in new[] {
                        ("Correct spelling and punctuation. Return only the corrected text.", "hey tom can you send me the the report untill friday i want to look at it before the meeting on monday"),
                        ("Fasse den Text in einem Satz zusammen.", "Wir haben heute im Team besprochen, dass die neue Version erst im Januar erscheint, weil die Tests mit den Kunden noch laufen und zwei Fehler offen sind. Bis dahin soll niemand die alte Version abschalten."),
                        ("Translate the text to English. Return only the translation.", "Der Zug kommt zwölf Minuten später, wir treffen uns deshalb erst um halb neun am Eingang.") })
                    {
                        var each = System.Diagnostics.Stopwatch.StartNew();
                        var said = await registry.UseLlmAsync(provider.SelectionId, (llm, token) => llm.ProcessAsync(system, user, model, token), ct);
                        Console.WriteLine($"==    {each.Elapsed.TotalSeconds:0.0} s: {said.ReplaceLineEndings(" ")}");
                    }
                await registry.UseConfigurationAsync(id, async (plugin, token) => { await ((TypeWhisper.PluginSDK.ILocalLlmModelManagement)plugin).UnloadModelAsync(token); return true; }, ct);
            }
            else if (id.Contains("supertonic"))
                answer = await registry.UseConfigurationAsync(id, async (plugin, token) =>
                {
                    var requirements = (TypeWhisper.PluginSDK.IModelDownloadRequirementsProvider)plugin; var local = (TypeWhisper.PluginSDK.ILocalTtsModelManagement)plugin;
                    await requirements.SetModelDownloadLicenseAcceptanceAsync(local.LocalModel.Id, "model-license", true, token);
                    await local.DownloadAndLoadModelAsync(null, token);
                    try
                    {
                        var playback = await ((TypeWhisper.PluginSDK.ITtsProviderPlugin)plugin).SpeakAsync(new("The quick brown fox jumps over the lazy dog.", "en"), token);
                        await Task.Delay(200, token); var said = $"speech made, playback {playback.GetType().Name}, active {playback.IsActive}, error {playback.Error ?? "none"}"; playback.Stop(); return said;
                    }
                    catch (Exception ex) { return $"model loaded, speech: {ex.GetType().Name} {ex.Message} at {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"; }
                }, ct);
            else if (id.Contains("nemotron"))
            {
                var provider = registry.DiarizationProviders.Single(p => p.PluginId == id);
                if (!provider.ModelsInstalled) await registry.PrepareDiarizationModelsAsync(provider.ProviderId, cancellationToken: ct);
                var bytes = File.ReadAllBytes(@"C:\two.wav").AsSpan(44); var samples = new float[bytes.Length / 2];
                for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes[(i * 2)..]) / 32768f;
                var result = await registry.DiarizeAsync(provider.ProviderId, new(samples), cancellationToken: ct);
                answer = "turns: " + string.Join(", ", result.Turns.Select(t => $"{t.SpeakerLabel} {t.Start:0.0}-{t.End:0.0}"));
            }
            else
                answer = await registry.UseConfigurationAsync(id, async (plugin, token) =>
                {
                    var actions = (TypeWhisper.PluginSDK.IPluginSettingsActions)plugin; var action = actions.SettingsActions.First();
                    return $"action {action.Id}: {await actions.ExecuteSettingsActionAsync(action.Id, token)}";
                }, ct);
        }
        catch (Exception ex) { answer = $"FAILED {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")} | {ex.InnerException?.GetType().Name} {ex.InnerException?.Message.ReplaceLineEndings(" ")}"; }
        var state = registry.Snapshot().SingleOrDefault(s => s.PluginId == id);
        Console.WriteLine($"== {Environment.GetEnvironmentVariable("RUN_LABEL")} | {id} {packages.InstalledVersion(id)} | {clock.Elapsed.TotalSeconds:0} s | {answer[..Math.Min(420, answer.Length)]}{(state?.Error is { } error ? " | state: " + error : "")}");
    }
    using var self = System.Diagnostics.Process.GetCurrentProcess();
    foreach (System.Diagnostics.ProcessModule module in self.Modules)
        if (System.Text.RegularExpressions.Regex.IsMatch(module.ModuleName, "^(ggml|llama|onnxruntime|directml)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            Console.WriteLine($"==    uses {module.FileVersionInfo.FileVersion} {module.FileName}");
    return;
}
// "--set <profile> <plugin> <name> <value>": one plugin setting.
if (args[0] == "--set") { new VocabularyHostServices(Path.Combine(Path.GetFullPath(args[1]), "PluginData", args[2])).SetSetting(args[3], args[4]); return; }
if (args[0] == "--api")
{
    File.WriteAllText(Path.Combine(Path.GetFullPath(args[1]), "http-api.json"), "{\"Enabled\":true,\"Port\":8978,\"RequireAuthentication\":false,\"Version\":2}");
    return;
}
// "--server <profile>": the configurable plugin talks to the test server below. "--serve": runs it.
if (args[0] == "--server")
{
    new VocabularyHostServices(Path.Combine(Path.GetFullPath(args[1]), "PluginData", "com.typewhisper.openai-compatible")).SetSetting("profiles", new[]
    { new { Id = "openai-compatible", Name = "Test server", BaseUrl = "http://127.0.0.1:9911", TranscriptionTransport = "batch", SelectedModelId = "test-asr", FetchedModels = new[] { new { Id = "test-asr", OwnedBy = "test" } } } });
    return;
}
if (args[0] == "--serve")
{
    using var listener = new System.Net.HttpListener(); listener.Prefixes.Add("http://127.0.0.1:9911/"); listener.Start();
    while (true)
    {
        var context = await listener.GetContextAsync();
        await context.Request.InputStream.CopyToAsync(Stream.Null);
        var body = System.Text.Encoding.UTF8.GetBytes(context.Request.Url!.AbsolutePath.EndsWith("models") ? "{\"data\":[{\"id\":\"test-asr\"}]}" : "{\"text\":\"This is the cloud text.\"}");
        context.Response.ContentType = "application/json"; await context.Response.OutputStream.WriteAsync(body); context.Response.Close();
    }
}
var root = Path.GetFullPath(args[0]); Directory.CreateDirectory(root);
File.WriteAllText(Path.Combine(root, "setup.json"), "{\"Step\":4,\"Completed\":true}");
File.WriteAllText(Path.Combine(root, "whats-new.json"), "{\"LastSeenContentVersion\":100000}");
var words = "the quick brown fox jumps over a lazy dog while seven old friends drink warm tea near the river".Split(' ');
var random = new Random(7);
var records = Enumerable.Range(0, int.Parse(args[1])).Select(i =>
{
    var text = string.Join(' ', Enumerable.Range(0, random.Next(8, 60)).Select(_ => words[random.Next(words.Length)]));
    var at = DateTime.UtcNow.AddMinutes(-10 - i);
    return new TranscriptionRecord { Id = Guid.NewGuid().ToString(), RawText = text, FinalText = text, Timestamp = at, CreatedAt = at, SourceKind = "dictation", DurationSeconds = 5, EngineUsed = "test", AppProcessName = "notepad" };
}).ToArray();
Console.WriteLine("history " + new HistoryService(Path.Combine(root, "history.json")).TryReplaceAll(records));
using var http = new HttpClient();
var catalog = await new PortablePluginCatalog(http).FetchAsync();
var store = new PortablePluginStore(Path.Combine(root, "PluginPackages"), new Version(1, 4, 2), http, id => new VocabularyHostServices(Path.Combine(root, "PluginData", id)));
await store.InitializeAsync();
foreach (var id in args.Skip(2))
{
    var entry = catalog.Single(e => e.Id == id);
    var installed = await store.InstallAsync(entry);
    new VocabularyHostServices(Path.Combine(root, "PluginData", id)).SetSetting("Enabled", true);
    Console.WriteLine($"{id} {entry.Version} {installed} {store.InstalledVersion(id)}");
}

sealed class LocalPackage(byte[] package) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(package) });
}
