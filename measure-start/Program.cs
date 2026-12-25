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
if (args[0] == "--word") { new DictionaryService(Path.Combine(Path.GetFullPath(args[1]), "dictionary.json")).AddEntry(new() { Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term, Original = args[2] }); return; }
// "--select <profile> <provider> <plugin>": the saved dictation provider. "--api <profile>": the HTTP interface is on.
if (args[0] == "--select")
{
    var dictation = new VocabularyHostServices(Path.Combine(Path.GetFullPath(args[1]), "Dictation"));
    dictation.SetSetting("Provider", args[2]); dictation.SetSetting("ProviderPluginId", args[3]);
    return;
}
// "--proxy": passes connections on. While C:\silent exists, each one stops delivering after 30 MB but stays open.
if (args[0] == "--proxy")
{
    var proxy = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 9920); proxy.Start();
    while (true) _ = Tunnel(await proxy.AcceptTcpClientAsync());
    static async Task Tunnel(System.Net.Sockets.TcpClient client)
    {
        try
        {
            using var _ = client; var near = client.GetStream(); var head = new List<byte>(); var one = new byte[1];
            while (!(head.Count > 3 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)) { if (await near.ReadAsync(one) == 0) return; head.Add(one[0]); }
            var target = System.Text.Encoding.ASCII.GetString([.. head]).Split(' ')[1].Split(':');
            using var server = new System.Net.Sockets.TcpClient(); await server.ConnectAsync(target[0], int.Parse(target[1])); var far = server.GetStream(); Console.WriteLine($"{DateTime.Now:HH:mm:ss} {target[0]} connected");
            await near.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
            var up = near.CopyToAsync(far); var buffer = new byte[1 << 20]; long total = 0; int read;
            while ((read = await far.ReadAsync(buffer)) > 0)
            {
                await near.WriteAsync(buffer.AsMemory(0, read)); if (total / 10_000_000 != (total += read) / 10_000_000) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {target[0]} {total:N0} bytes");
                if (total > 3_000_000) await Task.Delay(Math.Max(1, read / 15_000));
                if (total > 30_000_000 && File.Exists("C:\\silent")) { Console.WriteLine($"{DateTime.Now:HH:mm:ss} {target[0]} goes silent after {total:N0} bytes"); await Task.Delay(-1); }
            }
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} {target[0]} done after {total:N0} bytes");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { Console.WriteLine($"{DateTime.Now:HH:mm:ss} closed: {ex.Message}"); }
    }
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
