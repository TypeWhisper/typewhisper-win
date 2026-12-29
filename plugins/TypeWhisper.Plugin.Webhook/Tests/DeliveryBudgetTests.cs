using System.Diagnostics;
using System.Net;
using TypeWhisper.Plugin.Webhook;
namespace PortableMigration.Tests;
public sealed class DeliveryBudgetTests
{
    [Fact]
    public async Task UnresponsiveDestinations_ShareBudgetAndPreserveText()
    {
        using var f=new PortableFixture();var transport=new SlowTransport();
        using var p=new WebhookPlugin(new HttpClient(transport),TimeSpan.FromMilliseconds(100));
        await ConfigureAsync(p,f);
        var elapsed=Stopwatch.StartNew();
        Assert.Equal("preserved",await p.ProcessAsync("preserved",new(),default));
        Assert.Equal(1,transport.Calls);Assert.True(elapsed.Elapsed<TimeSpan.FromSeconds(3));
        Assert.Contains("timed out",await p.ExecuteSettingsActionAsync("log",default));
    }
    [Fact]
    public async Task CallerCancellationDuringDelivery_PropagatesAndSkipsRemainingDestinations()
    {
        using var f=new PortableFixture();var transport=new SlowTransport();
        using var p=new WebhookPlugin(new HttpClient(transport));await ConfigureAsync(p,f);
        using var cancel=new CancellationTokenSource();
        var delivery=p.ProcessAsync("preserved",new(),cancel.Token);
        await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>delivery);
        Assert.Equal(1,transport.Calls);
    }
    [Fact]
    public async Task RetrySkipsDeliveredDestinationUntilTheRunCompletes()
    {
        using var fixture = new PortableFixture();
        using var cancel = new CancellationTokenSource();
        var transport = new InterruptSecond(cancel);
        using var plugin = new WebhookPlugin(new HttpClient(transport));
        await ConfigureAsync(plugin, fixture, 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.ProcessAsync("same", new(), cancel.Token));
        await plugin.ProcessAsync("same", new(), default);
        Assert.Equal(2, transport.Delivered.Distinct().Count());
        Assert.Equal(2, transport.Delivered.Count);
        await plugin.ProcessAsync("same", new(), default);
        Assert.All(transport.Delivered.GroupBy(path => path), group => Assert.Equal(2, group.Count()));
    }

    [Fact]
    public async Task AnotherDictationWithTheSameTextIsDeliveredEverywhere()
    {
        using var fixture = new PortableFixture();
        using var cancel = new CancellationTokenSource();
        var transport = new InterruptSecond(cancel);
        using var plugin = new WebhookPlugin(new HttpClient(transport));
        await ConfigureAsync(plugin, fixture, 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.ProcessAsync("same", new() { AudioDurationSeconds = 40 }, cancel.Token));
        await plugin.ProcessAsync("same", new() { AudioDurationSeconds = 2 }, default);
        Assert.Equal(3, transport.Delivered.Count);
        // The recording goes on where it stopped.
        await plugin.ProcessAsync("same", new() { AudioDurationSeconds = 40 }, default);
        Assert.All(transport.Delivered.GroupBy(path => path), group => Assert.Equal(2, group.Count()));
    }

    private sealed class InterruptSecond(CancellationTokenSource cancel) : HttpMessageHandler
    {
        internal List<string> Delivered { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Delivered.Count == 1 && !cancel.IsCancellationRequested)
            {
                cancel.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            Delivered.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static async Task ConfigureAsync(WebhookPlugin plugin,PortableFixture fixture, int count = 3)
    {
        await plugin.ActivateAsync(fixture.Host);
        for(var i=0;i<count;i++)
        {
            await plugin.ExecuteSettingsActionAsync("add",default);var id=plugin.ConnectionIdentity;
            await plugin.SaveProfileSettingsAsync(id,new Dictionary<string,string>{{id+":url","https://fixture.invalid/"+i},{id+":enabled","true"}},null,default);
        }
    }
    private sealed class SlowTransport:HttpMessageHandler
    {
        internal int Calls;
        internal TaskCompletionSource Started { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan,ct);
            return new(HttpStatusCode.OK);
        }
    }
}
