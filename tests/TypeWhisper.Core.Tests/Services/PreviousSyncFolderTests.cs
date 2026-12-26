using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>What the previous folder gets before a change, and that it never holds the change up.</summary>
public sealed class PreviousSyncFolderTests : SyncFolderTestBase
{
    [Fact]
    public async Task PendingChangesGoToThePreviousFolderFirst()
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        var deleted = one.Dictate("deleted", 1);
        var edited = one.Dictate("before", 2);
        one.Words = ["old"];
        await PassAsync(one, two);
        one.Delete(deleted);
        one.Edit(edited, "edited", 60);
        var added = one.Dictate("added", 3);
        one.Words = ["new"];

        Assert.True(await one.Runner.ChangeFolderAsync(B, enabled: true));
        await PassAsync(two, one, three);

        Assert.Equal(("added, edited", "added, edited"), (two.Texts, three.Texts));
        Assert.Equal(one.Audio(added), two.Audio(added));
        Assert.Equal(("new", "new"), (Assert.Single(two.Words), Assert.Single(three.Words)));
        await AssertQuietAsync(B, one, three);
    }

    [Fact]
    public async Task WhatArrivedInThePreviousFolderIsTakenAlong()
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        two.Dictate("just sent", 1);
        await two.PassAsync();

        await one.ChooseAsync(B);
        await PassAsync(one, three);

        Assert.Equal("just sent", three.Texts);
    }

    [Fact]
    public async Task AnEntryAddedWhileTheLastPassRunsStillGoesToThePreviousFolder()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        one.Dictate("before", 1);
        one.Words = ["first"];
        one.BeforeSave = () =>
        {
            // The dictionary changes under the pass too, which makes it fail.
            one.BeforeSave = null;
            one.Dictate("meanwhile", 2);
            one.Words = ["first", "second"];
        };

        Assert.True(await one.Runner.ChangeFolderAsync(B, enabled: true));
        await two.PassAsync();

        Assert.IsType<InvalidOperationException>(one.Passes[0].Error);
        Assert.Equal("before, meanwhile", two.Texts);
        Assert.Equal(2, two.Words.Length);
    }

    [Fact]
    public async Task AMissingPreviousFolderIsReportedAndNotCreatedAgain()
    {
        var (one, three) = (await StartAsync("one", A), await StartAsync("three", B));
        one.Dictate("own", 1);
        await one.PassAsync();
        one.Dictate("pending", 2);
        Directory.Delete(A, recursive: true);

        Assert.False(await one.Runner.ChangeFolderAsync(B, enabled: true));
        await PassAsync(one, three);

        Assert.False(Directory.Exists(A));
        Assert.Equal("own, pending", three.Texts);
        await AssertQuietAsync(B, one, three);
    }

    [Theory]
    // While reading, and right before a file would appear: the device files, a word, a text, a recording, and the deletion.
    [InlineData("ops", false, false)]
    [InlineData("ops", false, true)]
    [InlineData("devices", true, false)]
    [InlineData("devices", true, true)]
    [InlineData("\"dictionary\"", true, false)]
    [InlineData("\"dictionary\"", true, true)]
    [InlineData("\"content\"", true, false)]
    [InlineData("\"content\"", true, true)]
    [InlineData("assets", true, false)]
    [InlineData("\"delete\"", true, true)]
    public async Task AFolderThatDoesNotAnswerNeverHoldsUpTheChangeAndGetsNothingLater(string where, bool writing, bool passRunsAlready)
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        var deleted = one.Dictate("deleted", 1);
        one.Words = ["shared"];
        await PassAsync(one, two, one);
        one.Delete(deleted);
        one.Dictate("pending", 2);
        one.Words = ["shared", "pending"];
        using var folder = new SilentFolder(A, where, writing);

        using var time = new CancellationTokenSource();
        var running = passRunsAlready ? one.Runner.SyncAsync() : Task.CompletedTask;
        if (passRunsAlready) await folder.Silent;
        var change = one.Runner.ChangeFolderAsync(B, enabled: true, time.Token);
        await folder.Silent;
        Assert.False(change.IsCompleted);
        time.Cancel();
        Assert.False(await change);
        await running;
        Assert.Equal(B, one.Folder.Preferences.Folder);
        var before = Contents(A);
        var (preferences, state) = (File.ReadAllText(one.PreferencesPath), File.ReadAllText(one.HistoryStatePath));

        // The old folder answers again, long after the change.
        await folder.AnswerAsync();

        Assert.Equal(before, Contents(A));
        Assert.Equal((preferences, state), (File.ReadAllText(one.PreferencesPath), File.ReadAllText(one.HistoryStatePath)));
        Assert.Equal("pending", one.Texts);
        await PassAsync(one, three);
        Assert.Equal("pending", three.Texts);
        Assert.Equal(2, three.Words.Length);
        await AssertQuietAsync(B, one, three);
        // Back in the old folder, everything that did not get there follows.
        await one.ChooseAsync(A);
        await PassAsync(one, two);
        Assert.Equal(("pending", "pending"), (one.Texts, two.Texts));
        Assert.Equal(2, two.Words.Length);
        await AssertQuietAsync(A, one, two);
    }

    [Fact]
    public async Task ClosingTheAppDuringTheChangeKeepsThePreviousFolder()
    {
        var one = await StartAsync("one", A);
        one.Dictate("pending", 1);
        using var folder = new SilentFolder(A, "\"content\"", writing: true);

        var change = one.Runner.ChangeFolderAsync(B, enabled: true, CancellationToken.None);
        await folder.Silent;
        await one.Runner.StopAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change);
        await folder.AnswerAsync();
        Assert.Equal(A, one.Restart().Folder.Preferences.Folder);
        one = one.Restart();
        await one.PassAsync();
        var two = await StartAsync("two", A);
        await two.PassAsync();
        Assert.Equal("pending", two.Texts);
        await AssertQuietAsync(A, one, two);
    }

    [Fact]
    public async Task NoOtherPassRunsDuringTheChange()
    {
        var one = await StartAsync("one", A);
        one.Dictate("pending", 1);
        using var folder = new SilentFolder(A, "\"content\"", writing: true);

        using var time = new CancellationTokenSource();
        var change = one.Runner.ChangeFolderAsync(B, enabled: true, time.Token);
        await folder.Silent;
        Assert.True(one.Runner.IsChangingFolder);
        Assert.False(one.Runner.CanStart);
        await Assert.ThrowsAsync<InvalidOperationException>(() => one.Runner.ChangeFolderAsync(Path.Join(Root, "profiles"), enabled: true));
        time.Cancel();
        Assert.False(await change);

        Assert.True(one.Runner.CanStart);
        Assert.Single(one.Passes);
        await folder.AnswerAsync();
    }

    [Fact]
    public async Task WithoutALicenseOrWhileSyncIsPausedNothingIsSent()
    {
        var one = await StartAsync("one", A);
        one.Dictate("own", 1);
        one.CanUse = false;
        Assert.True(await one.Runner.ChangeFolderAsync(B, enabled: true));
        one.CanUse = true;
        Assert.True(await one.Runner.ChangeFolderAsync(B, enabled: false));
        Assert.True(await one.Runner.ChangeFolderAsync(A, enabled: true));

        Assert.Empty(one.Passes);
        Assert.Empty(OperationFiles(A).Concat(OperationFiles(B)));
        await one.PassAsync();
        Assert.NotEmpty(OperationFiles(A));
    }

    [Fact]
    public async Task AFolderThatCannotBeUsedChangesNothing()
    {
        var one = await StartAsync("one", A);
        one.Dictate("pending", 1);
        await Assert.ThrowsAsync<IOException>(() => one.Runner.ChangeFolderAsync(Path.Join(Root, "missing"), enabled: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => one.Runner.ChangeFolderAsync(Path.GetDirectoryName(one.PreferencesPath), enabled: true));

        Assert.Equal(A, one.Folder.Preferences.Folder);
        Assert.Empty(one.Passes);
        Assert.False(one.Runner.IsChangingFolder);
    }

    // Device files change with every pass, so their contents count too.
    private static string[] Contents(string folder) =>
        [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            // A file on its way is removed when the folder answers again.
            .Where(file => !file.EndsWith(".tmp", StringComparison.Ordinal))
            .Select(file => file + "=" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))];

    /// <summary>Stops the first access of one kind below a folder until the folder answers again.</summary>
    private sealed class SilentFolder : IDisposable
    {
        private readonly TaskCompletionSource _silent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _answers = new();
        private readonly string _folder;
        private int _inside;

        public SilentFolder(string folder, string where, bool writing)
        {
            _folder = folder;
            CloudFolderSyncFiles.Accessing.Value = path =>
            {
                if (!path.StartsWith(folder, StringComparison.Ordinal)) return;
                // Only a file that is about to appear has a temporary one beside it.
                var temporary = Directory.GetFiles(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".*.tmp").FirstOrDefault();
                if (writing != temporary is not null) return;
                if (where.StartsWith('"') ? !File.ReadAllText(temporary ?? path).Contains(where, StringComparison.Ordinal)
                    : !path.Contains(Path.DirectorySeparatorChar + where + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
                Interlocked.Increment(ref _inside);
                _silent.TrySetResult();
                try { _answers.Wait(TimeSpan.FromSeconds(30)); }
                finally { Interlocked.Decrement(ref _inside); }
            };
        }

        public Task Silent => _silent.Task.WaitAsync(TimeSpan.FromSeconds(30));

        /// <summary>Lets the access go on and waits until the pass that was given up has ended.</summary>
        public async Task AnswerAsync()
        {
            await Silent;
            _answers.Set();
            for (var i = 0; i < 100; i++)
            {
                await Task.Delay(10);
                if (Volatile.Read(ref _inside) == 0 && Directory.GetFiles(_folder, "*.tmp", SearchOption.AllDirectories).Length == 0) break;
            }
            await Task.Delay(100);
            Assert.Empty(Directory.GetFiles(_folder, "*.tmp", SearchOption.AllDirectories));
            CloudFolderSyncFiles.Accessing.Value = null;
        }

        public void Dispose() => _answers.Set();
    }
}
