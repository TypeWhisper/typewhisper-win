using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;

namespace TypeWhisper.WinUI;

/// <summary>A large sentence at the top of a page. A click on one of its underlined words changes what it says.</summary>
internal static class SentenceBlock
{
    internal static TextBlock Create(string brush = "TextBrush")
    {
        var sentence = Look.Text("", 22, brush);
        sentence.LineHeight = 34;
        return sentence;
    }

    /// <param name="changes">Which parts can be changed. The others only stand out.</param>
    /// <param name="change">Runs after a click on such a part.</param>
    internal static void Show(TextBlock sentence, IReadOnlyList<SentenceWords> words, Func<SentencePart, bool> changes, Action<Hyperlink, SentencePart> change, string brush = "AccentBrush")
    {
        var links = words.Select(word => word.Part != SentencePart.Plain && changes(word.Part)).ToArray();
        // The words stay as they are while nothing changes, because one of them may hold the focus or an open list.
        if (sentence.Tag is (IReadOnlyList<SentenceWords> shown, bool[] linked) && shown.SequenceEqual(words) && linked.SequenceEqual(links)) return;
        sentence.Tag = (words, links);
        sentence.Inlines.Clear();
        for (var i = 0; i < words.Count; i++)
        {
            var (text, part) = words[i];
            if (!links[i])
            {
                sentence.Inlines.Add(new Run { Text = text, FontWeight = part == SentencePart.Plain ? FontWeights.Normal : FontWeights.SemiBold });
                continue;
            }
            var link = new Hyperlink { Foreground = Look.Brush(brush), FontWeight = FontWeights.SemiBold, UnderlineStyle = UnderlineStyle.Single, Inlines = { new Run { Text = text } } };
            link.Click += (_, _) => change(link, part);
            sentence.Inlines.Add(link);
        }
    }

    /// <summary>Right below the words that were clicked.</summary>
    internal static FlyoutShowOptions Below(Hyperlink link)
    {
        var words = link.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        return new() { Position = new(words.Left, words.Bottom + 4), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
    }
}
