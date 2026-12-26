using System.Text.RegularExpressions;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

/// <summary>The fields and reasons the app writes against the list of what the diagnostic log accepts.</summary>
public sealed class DiagnosticLogFieldsTests
{
    [Theory]
    [InlineData("dictation.start-refused", "reason", "not-ready", "the model is not ready")]
    [InlineData("dictation.start-refused", "reason", "phase-loadingmodel", "hello")]
    [InlineData("dictation.start-dropped", "waitedMs", "612", "long")]
    [InlineData("dictation.language-resolved", "language", "pt-BR", "Hello")]
    [InlineData("dictation.workflow-chosen", "submit", "Armed", "Send it now")]
    [InlineData("modules.panel.unavailable", "request", "show", "open")]
    [InlineData("modules.panel.unknown", "id", "sample.panel", "C:\\Users\\Ada")]
    public void AdmitKeepsKnownReasonsAndIdentifiersOnly(string name, string key, string valid, string freeText)
    {
        Dictionary<string, string> Data(string value) => new() { [key] = value };
        Assert.Equal(Data(valid), DiagnosticLogFile.Admit(new(DateTimeOffset.UnixEpoch, name, Data: Data(valid))).Data);
        Assert.Null(DiagnosticLogFile.Admit(new(DateTimeOffset.UnixEpoch, name, Data: Data(freeText))).Data);
    }

    private static bool Admits(string key, string value) =>
        DiagnosticLogFile.Admit(new(DateTimeOffset.UnixEpoch, "dictation.step", Data: new Dictionary<string, string> { [key] = value })).Data is not null;

    private static string AppSource()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "TypeWhisper.WinUI"))) root = root.Parent;
        return Path.Combine(root!.FullName, "src");
    }

    // A key that is not on the list is dropped without a trace, so the event would arrive without its detail.
    [Fact]
    public void EveryFieldTheAppWritesIsOnTheList()
    {
        string[] samples = ["True", "1", "show", "de", "busy", "0x00000000"];
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "TypeWhisper.WinUI", "TypeWhisper.Presentation" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(AppSource(), project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !Path.GetRelativePath(AppSource(), file).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")))
        {
            // From the call, or the stage a helper builds for it, to the end of the statement.
            foreach (Match statement in Regex.Matches(File.ReadAllText(file),
                @"(?:AppDiagnostics\.Write\w*\(|\bLine\(\$|Stage\} |\breport\w*\(|_report\w*(?:\?\.Invoke)?\(|\$"" processMs=|\$""[\w.{}-]+\.failed id=)[^;]*;"))
                foreach (Match field in Regex.Matches(statement.Value, @"(?<=[ ""])([A-Za-z]\w*)=(?=[{""\w])"))
                {
                    var key = field.Groups[1].Value;
                    written.Add(key);
                    if (!samples.Any(value => Admits(key, value))) missing.Add(Path.GetFileName(file) + ": " + key);
                }
        }
        Assert.Superset(new HashSet<string> { "reason", "waitedMs", "plugin", "provider", "id", "language", "version", "processMs", "required", "request", "key" }, written);
        Assert.Equal("", string.Join(", ", missing));
    }

    // The same for the reasons: a new one has to be added to the list.
    [Theory]
    [InlineData("TypeWhisper.WinUI/LocalDictationSession.cs", "private string? ShortcutRefusal(", "internal static bool CorrectionProbeEnabled", 8)]
    [InlineData("TypeWhisper.WinUI/MainWindow.RecordingShortcuts.cs", "var refusal = ", ";", 1)]
    [InlineData("TypeWhisper.Presentation/DictationInputCoordinator.cs", "public Task SubmitAsync(", "await (startOverride ?? _start)()", 5)]
    [InlineData("TypeWhisper.WinUI/ModuleContributionCatalog.cs", "var reason = ", ": null;", 5)]
    [InlineData("TypeWhisper.WinUI/ModulePolicyKeys.cs", "if (!IsValidName(key.Name))", "owners[name] = ", 8)]
    public void EveryReasonTheAppGivesIsOnTheList(string file, string from, string to, int atLeast)
    {
        var source = File.ReadAllText(Path.Combine(AppSource(), file));
        var start = source.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var part = source[start..source.IndexOf(to, start, StringComparison.Ordinal)];
        var reasons = Regex.Matches(part, "\"([a-z]+(?:-[a-z]+)*)(-?)(?: \\w+=)?\"")
            // The session's phases that keep a start waiting are appended to their prefix.
            .SelectMany(match => match.Groups[2].Length == 0 ? [match.Groups[1].Value]
                : new[] { "processing", "configuring", "loadingmodel" }.Select(phase => match.Groups[1].Value + "-" + phase)).Distinct().ToArray();
        Assert.True(reasons.Length >= atLeast, string.Join(", ", reasons));
        Assert.All(reasons, reason => Assert.True(Admits("reason", reason), reason));
    }
}
