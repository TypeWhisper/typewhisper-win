using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class ListChangesTests
{
    private static (string Result, string Removed, string Inserted) Apply(string current, string target, int fixedAt = -1)
    {
        var list = current.ToList(); var removed = ""; var inserted = "";
        ListChanges.Apply([.. current], [.. target], fixedAt, index => { removed += list[index]; list.RemoveAt(index); }, (index, entry) => { inserted += entry; list.Insert(index, entry); });
        return (string.Concat(list), removed, inserted);
    }

    // The case of the page with the models: the plugin says a moment later which models there are.
    [Fact]
    public void NewEntriesGoBetweenThoseThatStay() => Assert.Equal(("xAyBz", "", "xyz"), Apply("AB", "xAyBz"));

    [Theory]
    [InlineData("", "", "", "")]
    [InlineData("ABC", "ABC", "", "")]
    [InlineData("ABC", "AC", "B", "")]
    [InlineData("ABC", "", "CBA", "")]
    [InlineData("", "AB", "", "AB")]
    [InlineData("ABCD", "DABC", "D", "D")]
    public void OnlyWhatChangesIsTouched(string current, string target, string removed, string inserted) =>
        Assert.Equal((target, removed, inserted), Apply(current, target));

    [Fact]
    public void AnEntryThatMovesStaysWhenItHasTheFocus()
    {
        var (result, removed, _) = Apply("ABCD", "DABC", fixedAt: 3);
        Assert.Equal("DABC", result);
        Assert.DoesNotContain('D', removed);
    }

    [Fact]
    public void EveryChangeLeadsToTheTargetAndLeavesTheFocusedEntryAlone()
    {
        var random = new Random(7);
        for (var round = 0; round < 2000; round++)
        {
            string Some() { var letters = "ABCDEFGHIJ".ToCharArray(); random.Shuffle(letters); return new(letters[..random.Next(letters.Length + 1)]); }
            var (current, target) = (Some(), Some());
            var fixedAt = random.Next(-1, current.Length);
            var (result, removed, inserted) = Apply(current, target, fixedAt);
            Assert.Equal(target, result);
            Assert.Empty(inserted.Except(removed).Intersect(current));
            if (fixedAt >= 0 && target.Contains(current[fixedAt])) Assert.DoesNotContain(current[fixedAt], removed);
        }
    }
}
