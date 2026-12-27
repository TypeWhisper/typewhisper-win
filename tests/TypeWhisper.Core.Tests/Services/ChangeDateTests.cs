using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

public sealed class ChangeDateTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ChangeGetsTheCurrentTimeUnlessTheReplacedStateIsNewer()
    {
        Assert.Equal(Now, ChangeDate.Next(Now, null));
        Assert.Equal(Now, ChangeDate.Next(Now, default(DateTime)));
        Assert.Equal(Now, ChangeDate.Next(Now, Now.AddMinutes(-3)));
        Assert.Equal(Now.AddMilliseconds(1), ChangeDate.Next(Now, Now));
        Assert.Equal(Now.AddMinutes(3).AddMilliseconds(1), ChangeDate.Next(Now, Now.AddMinutes(3)));
    }

    [Fact]
    public void DateMoreThanADayAheadOutranksNoChange()
    {
        Assert.Equal(Now.AddHours(24).AddMilliseconds(1), ChangeDate.Next(Now, Now.AddHours(24)));
        Assert.Equal(Now, ChangeDate.Next(Now, Now.AddHours(24).AddMilliseconds(1)));
        Assert.Equal(Now, ChangeDate.Next(Now, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(Now, ChangeDate.Next(Now, DateTime.MaxValue));
    }

    // The sync folder keeps whole milliseconds, so a smaller step would look like the same time there.
    [Theory]
    [InlineData(0, 0)]
    [InlineData(4_000, 6_000)]
    [InlineData(6_000, 4_000)]
    [InlineData(9_999, 9_999)]
    public void ChangeIsAWholeMillisecondLaterThanTheReplacedState(int nowTicks, int previousTicks)
    {
        var previous = Now.AddTicks(previousTicks);
        var next = ChangeDate.Next(Now.AddTicks(nowTicks), previous);
        Assert.Equal(0, next.Ticks % TimeSpan.TicksPerMillisecond);
        Assert.InRange(next - previous, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(1.5));
        Assert.True(Folder(next) > Folder(previous));
    }

    private static DateTime Folder(DateTime date) =>
        CloudFolderSyncJson.Deserialize<DateTime>(CloudFolderSyncJson.Serialize(date));
}
