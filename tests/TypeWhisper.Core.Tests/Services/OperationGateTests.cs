using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

public sealed class OperationGateTests
{
    [Fact]
    public async Task SaysThatItIsFreeOnlyAfterItIs()
    {
        var gate = new OperationGate();
        var seen = new List<int>();
        var entered = 0;
        gate.Entered += () => entered++;
        gate.Released += () => seen.Add(gate.CurrentCount);
        await gate.WaitAsync();
        Assert.Equal(0, gate.CurrentCount);
        Assert.False(gate.Wait(0));
        Assert.Empty(seen);
        // Only who got in counts.
        Assert.Equal(1, entered);
        gate.Release();
        Assert.Equal([1], seen);
    }

    [Fact]
    public async Task AFailingListenerKeepsNobodyFromHearingIt()
    {
        var gate = new OperationGate();
        var heard = 0;
        gate.Released += () => throw new InvalidOperationException();
        gate.Entered += () => throw new InvalidOperationException();
        gate.Released += () => heard++;
        Assert.True(await gate.WaitAsync(0));
        gate.Release();
        Assert.Equal(1, heard);
        Assert.True(gate.Wait(0));
    }

    [Fact]
    public async Task ACanceledWaitDoesNotHoldIt()
    {
        var gate = new OperationGate();
        using var canceled = new CancellationTokenSource();
        await gate.WaitAsync();
        var waiting = gate.WaitAsync(canceled.Token);
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        gate.Release();
        Assert.Equal(1, gate.CurrentCount);
    }
}
