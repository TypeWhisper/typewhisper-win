using System.Text.RegularExpressions;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class QueuedCallbackTests
{
    // An exception that leaves a callback of the queue ends the app without a line in the diagnostic log.
    [Fact]
    public void TheAppAvoidsCallsThatCanEndIt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "TypeWhisper.WinUI"))) root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root!.FullName, "src", "TypeWhisper.WinUI");
        var failures = new List<string>();
        foreach (var file in Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(app, file);
            if (name == "UiQueue.cs" || name.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")) continue;
            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"\bTryEnqueue\s*\(")) failures.Add(name + ": use DispatcherQueue.Enqueue");
            if (text.Contains("DispatcherQueueSynchronizationContext", StringComparison.Ordinal)) failures.Add(name + ": use UiQueue.Context");
            // WinUI's own expander can end the app while the keyboard focus is on its header.
            if (Regex.IsMatch(text, @"\bnew Expander\b(?! \{ Style = Look\.Style\(""FoldOutStyle""\))")) failures.Add(name + ": use FoldOutStyle");
            // A DispatcherTimer belongs to XAML, which reports its exceptions to the app.
            if (Regex.IsMatch(text, @"\.Tick\s*\+=") && !Regex.IsMatch(text, @"\bDispatcherTimer\b")) failures.Add(name + ": use OnTick");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
