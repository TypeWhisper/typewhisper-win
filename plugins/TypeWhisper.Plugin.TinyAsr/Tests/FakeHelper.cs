using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Stands in for tinyasr-helper and speaks its protocol. A model file holds the languages it knows, the detector file the
/// language it hears. A file named crash or hang beside the model makes the next audio end the program or stay unanswered.
/// </summary>
internal static class FakeHelper
{
    internal static string Path => System.IO.Path.Join(AppContext.BaseDirectory, "TypeWhisper.Plugin.TinyAsr.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    private sealed record Session(string Folder, string Language, bool Live, string[] Terms) { internal long Samples; }

    private static int Main()
    {
        using var input = new BufferedStream(Console.OpenStandardInput());
        using var output = Console.OpenStandardOutput();
        var models = new Dictionary<ulong, string>();
        var sessions = new Dictionary<ulong, Session>();
        Write(new { protocol = 1, helper = "fake", library = 0 });
        while (ReadLine(input) is { } line)
        {
            var request = JsonNode.Parse(line)!;
            var audio = new byte[(request["samples"]?.GetValue<int>() ?? 0) * 4];
            input.ReadExactly(audio);
            var samples = audio.Length / 4;
            var id = request["id"]?.GetValue<ulong>() ?? 0;
            switch (request["op"]!.GetValue<string>())
            {
                case "load" or "loadDetector":
                    var path = request["model"]!.GetValue<string>();
                    if (!File.Exists(path) || File.ReadAllText(path) == "broken") { Fail(id, "load"); break; }
                    models[id] = path;
                    Write(new { id, languages = Languages(path) });
                    break;
                case "open":
                    var model = models[request["model"]!.GetValue<ulong>()];
                    var language = request["language"]!.GetValue<string>();
                    if (!Languages(model).Contains(language)) { Fail(id, "language"); break; }
                    sessions[id] = new(Path_(model), language, request["mode"]!.GetValue<string>() == "live",
                        [.. request["terms"]?.AsArray().Select(term => term!.GetValue<string>()) ?? []]);
                    Write(new { id, opened = true });
                    break;
                case "push":
                    var pushed = sessions[request["session"]!.GetValue<ulong>()];
                    if (Told(pushed.Folder, "crash")) return 3;
                    if (Told(pushed.Folder, "hang")) break;
                    pushed.Samples += samples;
                    if (pushed.Live) Write(new { id, events = new[] { new { type = "partial", open = Words(pushed.Language), tail = Words($"{pushed.Samples}") } } });
                    else Write(new { id, words = Words() });
                    break;
                case "finish":
                    var done = sessions[request["session"]!.GetValue<ulong>()];
                    var words = Words([done.Language, .. done.Terms.Select(term => term.ToLowerInvariant()), $"{done.Samples}."]);
                    if (done.Live) Write(new { id, events = new[] { new { type = "replace", words } } }); else Write(new { id, words });
                    break;
                case "speech": Write(new { id, speech = samples / 16000d }); break;
                case "detect":
                    var heard = Languages(models[request["detector"]!.GetValue<ulong>()])[0];
                    Write(heard == "nothing" ? new { id, detected = (object?)null } : new { id, detected = (object?)new { language = heard, probability = 0.95 } });
                    break;
            }
        }
        return 0;

        void Write(object value) { output.Write(JsonSerializer.SerializeToUtf8Bytes(value)); output.WriteByte((byte)'\n'); output.Flush(); }
        void Fail(ulong id, string code) => Write(new { id, error = new { code, message = "refused" } });
    }

    private static string Path_(string model) => System.IO.Path.GetDirectoryName(model)!;
    private static string[] Languages(string model) => File.ReadAllText(model).Split(' ');
    private static object[] Words(params string[] texts) => [.. texts.Select((text, index) => (object)new { text, start = index * 0.5, end = index * 0.5 + 0.5 })];

    private static bool Told(string folder, string what)
    {
        var file = System.IO.Path.Join(folder, what);
        if (!File.Exists(file)) return false;
        File.Delete(file);
        return true;
    }

    private static string? ReadLine(Stream input)
    {
        var line = new List<byte>();
        for (int next; (next = input.ReadByte()) >= 0;)
        {
            if (next == '\n') return System.Text.Encoding.UTF8.GetString([.. line]);
            line.Add((byte)next);
        }
        return null;
    }
}
