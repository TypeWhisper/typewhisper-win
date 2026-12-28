using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

// The small window is open while a dictation runs, and the text still reaches the app in which it started.
public sealed class CoveredDictationTargetTests
{
    private const int Mail = 1, SmallWindow = 2, Browser = 3;

    // The windows of a desktop as far as they matter here.
    private sealed class Desktop
    {
        private readonly CoveredDictationTarget _covered;
        internal int Front = Mail;
        internal int HeldPolls;
        internal bool Refuses;
        internal bool RestoresField;
        internal TaskCompletionSource? Activation;
        internal List<string> Steps { get; } = [];
        internal List<(int Window, string Text)> Inserted { get; } = [];

        internal Desktop() => _covered = new(() => Front == SmallWindow, () => { Steps.Add("close"); Front = 0; },
            () => HeldPolls > 0, () => { HeldPolls--; Steps.Add("wait"); return Task.CompletedTask; });

        internal nint FrontFor(int target) => _covered.Front(target, Front);

        internal Task<bool> ReturnTo(int target) => _covered.ReturnAsync(async () =>
        {
            Steps.Add("activate");
            if (Activation is { } activation) await activation.Task;
            if (!Refuses) Front = target;
        });

        // The order of a real delivery: the target comes back first, and only a target in front gets the text.
        internal Task<DictationOutputResult> Deliver(int target, string text)
        {
            var preferences = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = true };
            var record = new TranscriptionRecord { Id = "dictation", RawText = text, FinalText = text, Timestamp = DateTime.UtcNow, EngineUsed = "local" };
            return new DictationOutputDelivery(new Mock<IHistoryService>(MockBehavior.Strict).Object).DeliverAsync(record, preferences, () => preferences, async () =>
            {
                if (!await ReturnTo(target)) return false;
                // Restoring the field the dictation started in brings its window to the front by itself.
                if (RestoresField) Front = target;
                if (Front != target) return false;
                Inserted.Add((Front, text));
                return true;
            });
        }
    }

    [Fact]
    public async Task ATextAfterAWorkflowChangeInTheSmallWindowReachesTheAppOfTheStart()
    {
        var desktop = new Desktop();
        var choice = new RunningWorkflowChoice();
        var field = new FlyoutWorkflow { NextId = "later" };
        var formal = new Workflow
        {
            Id = "formal", Name = "Formal", Template = WorkflowTemplate.CleanedText, Trigger = WorkflowTrigger.Manual(),
            Behavior = new() { ProviderOverride = "provider", ModelOverride = "model" }
        };
        choice.Offer(null, [formal], new() { Task = TranscriptionTask.Transcribe, InheritedTask = TranscriptionTask.Transcribe,
            Language = "auto", InheritsLanguage = true, Model = "local:canary" }, _ => true);
        AutomaticWorkflowSnapshot? workflow = null;

        // The dictation started in the mail app. The small window opens, and the user changes the workflow and stops there.
        desktop.Front = SmallWindow;
        Assert.True(field.StandFor(recording: true));
        Assert.True(field.Choose("formal", id => choice.TryChoose(id, out workflow)));
        desktop.HeldPolls = 2;
        await desktop.ReturnTo(Mail);
        Assert.Equal(Mail, desktop.Front);

        var text = await workflow!.ProcessAsync("hi", null, "en", (_, _) => true, (_, _, _, spoken, _) => Task.FromResult("Dear " + spoken), default);
        var result = await desktop.Deliver(Mail, text);

        Assert.True(result.Inserted);
        Assert.False(result.NeedsReview);
        var (window, inserted) = Assert.Single(desktop.Inserted);
        Assert.Equal(Mail, window);
        Assert.StartsWith("Dear ", inserted);
        Assert.Equal(["wait", "wait", "close", "activate"], desktop.Steps);

        // The next dictation starts with what was chosen for it before.
        Assert.True(field.StandFor(recording: false));
        Assert.Equal("later", field.NextId);
    }

    [Fact]
    public async Task ADictationThatEndsWithoutThePressOnStopAlsoBringsTheAppBack()
    {
        // A shortcut or the silence ended it while the small window was still open.
        var desktop = new Desktop { Front = SmallWindow };
        Assert.True((await desktop.Deliver(Mail, "text")).Inserted);
        Assert.Equal([(Mail, "text")], desktop.Inserted);
    }

    [Fact]
    public async Task TheTextWaitsForAnAppThatIsStillOnItsWay()
    {
        var desktop = new Desktop { Front = SmallWindow, Activation = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var stop = desktop.ReturnTo(Mail);
        var delivery = desktop.Deliver(Mail, "text");
        Assert.False(delivery.IsCompleted);
        Assert.Empty(desktop.Inserted);

        desktop.Activation.SetResult();
        await stop;
        Assert.True((await delivery).Inserted);
        Assert.Equal(["close", "activate"], desktop.Steps);
    }

    [Fact]
    public async Task AnAppThatDoesNotComeBackLeavesTheTextForReview()
    {
        var desktop = new Desktop { Front = SmallWindow, Refuses = true };
        var result = await desktop.Deliver(Mail, "text");
        Assert.False(result.Inserted);
        Assert.Equal(DictationReviewReason.PasteFailed, result.ReviewReason);
        Assert.Equal("text", result.Record.FinalText);
        Assert.Empty(desktop.Inserted);
    }

    [Fact]
    public async Task AWindowTheUserWentToStaysInFront()
    {
        var desktop = new Desktop { Front = Browser };
        await desktop.ReturnTo(Mail);
        Assert.Equal(Browser, desktop.Front);
        Assert.Empty(desktop.Steps);

        // Also when the user goes there while a key is still down.
        desktop = new Desktop { Front = SmallWindow, HeldPolls = 1 };
        var covered = new CoveredDictationTarget(() => desktop.Front == SmallWindow, () => desktop.Steps.Add("close"), () => desktop.HeldPolls > 0,
            () => { desktop.HeldPolls = 0; desktop.Front = Browser; return Task.CompletedTask; });
        await covered.ReturnAsync(() => throw new InvalidOperationException("must not run"));
        Assert.Empty(desktop.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeyThatStaysDownNeverReachesTheApp(bool restoresField)
    {
        // A held Enter would add lines there or send a message.
        var desktop = new Desktop { Front = SmallWindow, HeldPolls = int.MaxValue, RestoresField = restoresField };
        Assert.False(await desktop.ReturnTo(Mail));
        Assert.Equal(SmallWindow, desktop.Front);
        Assert.Equal(80, desktop.Steps.Count);
        Assert.All(desktop.Steps, step => Assert.Equal("wait", step));

        // The text does not wait forever either. It is kept for the clipboard.
        var held = await desktop.Deliver(Mail, "text");
        Assert.False(held.Inserted);
        Assert.Equal(SmallWindow, desktop.Front);
        Assert.Equal(DictationReviewReason.PasteFailed, held.ReviewReason);
        Assert.Empty(desktop.Inserted);

        // Released before the text is ready, everything is as usual.
        desktop.HeldPolls = 0;
        Assert.True((await desktop.Deliver(Mail, "text")).Inserted);
        Assert.Equal([(Mail, "text")], desktop.Inserted);
    }

    [Fact]
    public void OnlyTheSmallWindowCountsAsTheTargetWhileADictationStarts()
    {
        var desktop = new Desktop { Front = SmallWindow };
        Assert.Equal(Mail, desktop.FrontFor(Mail));
        Assert.True(DictationStartupTarget.IsValid(Mail, desktop.FrontFor(Mail), 0, 10, 10));
        desktop.Front = Browser;
        Assert.Equal(Browser, desktop.FrontFor(Mail));
        Assert.False(DictationStartupTarget.IsValid(Mail, desktop.FrontFor(Mail), 0, 10, 10));
    }
}
