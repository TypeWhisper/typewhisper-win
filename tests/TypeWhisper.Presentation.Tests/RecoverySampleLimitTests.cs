using TypeWhisper.Presentation;
using Xunit;

public class RecoverySampleLimitTests
{
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void StopsAtTheRequestedSampleAndResetsForTheNextRecording(int end)
    {
        var limit = new RecoverySampleLimit();
        float[] block = [1, 2, 3];
        Assert.Same(block, limit.Trim(0, block));
        limit.StopAt(end);
        Assert.Equal(block[..(end - 3)], limit.Trim(3, block));
        Assert.Empty(limit.Trim(6, block));
        limit.Reset();
        Assert.Same(block, limit.Trim(6, block));
    }
}
