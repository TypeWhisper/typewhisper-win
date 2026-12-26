using TypeWhisper.Presentation;
using Xunit;

public sealed class ViewAttachmentTests
{
    private readonly List<string> _calls = [];
    private bool _loaded;

    private ViewAttachment Attachment() => new(() => _loaded, () => _calls.Add("attach"), () => _calls.Add("detach"));

    [Fact]
    public void ViewThatComesAndGoesAttachesEachTime()
    {
        var view = Attachment();
        _loaded = true; view.OnLoaded();
        _loaded = false; view.OnUnloaded();
        _loaded = true; view.OnLoaded();
        Assert.Equal(["attach", "detach", "attach"], _calls);
    }

    [Fact]
    public void MovedViewStaysAttachedWhenUnloadedComesLast()
    {
        var view = Attachment();
        _loaded = true; view.OnLoaded();
        // The view changes its parent in one step: both events arrive after it is loaded in the new place.
        view.OnLoaded();
        view.OnUnloaded();
        Assert.Equal(["attach"], _calls);
    }

    [Fact]
    public void MovedViewStaysAttachedWhenUnloadedComesFirst()
    {
        var view = Attachment();
        _loaded = true; view.OnLoaded();
        view.OnUnloaded();
        view.OnLoaded();
        Assert.Equal(["attach"], _calls);
    }

    [Fact]
    public void ViewRemovedAfterAMoveDetachesOnce()
    {
        var view = Attachment();
        _loaded = true; view.OnLoaded();
        view.OnLoaded();
        view.OnUnloaded();
        _loaded = false; view.OnUnloaded();
        view.OnUnloaded();
        Assert.Equal(["attach", "detach"], _calls);
    }

    [Fact]
    public void ViewThatNeverLoadedHasNothingToDetach()
    {
        Attachment().OnUnloaded();
        Assert.Empty(_calls);
    }

    [Fact]
    public void FailedAttachIsUndoneAndTriedAgain()
    {
        var fail = true;
        var view = new ViewAttachment(() => _loaded, () => { _calls.Add("attach"); if (fail) throw new InvalidOperationException(); },
            () => _calls.Add("detach"));
        _loaded = true;
        Assert.Throws<InvalidOperationException>(view.OnLoaded);
        fail = false; view.OnLoaded();
        Assert.Equal(["attach", "detach", "attach"], _calls);
    }
}
