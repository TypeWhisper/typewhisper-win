using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.PluginSDK.Portable.Tests;

public sealed class ModelDownloadFailureTests
{
    [Fact]
    public void AStalledDownloadIsNamedAndAFullDiskKeepsItsOwnText()
    {
        var stalled = new IOException("The server has sent no data for 60 seconds.", new TimeoutException());
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.Describe(stalled));
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.Describe(new InvalidOperationException("wrapped", stalled)));

        var full = new InsufficientModelStorageException("Model", @"C:\", 2, 1);
        Assert.Equal(full.Message, ModelDownloadFailure.Describe(full));
        Assert.Null(ModelDownloadFailure.Describe(new HttpRequestException("offline")));
        Assert.Null(ModelDownloadFailure.Describe(null));
    }

    // The pages for voices and speaker detection keep their own text for every other failure.
    [Fact]
    public void OnlyAStalledDownloadHasTheStallText()
    {
        var stalled = new IOException("The server has sent no data for 60 seconds.", new TimeoutException());
        Assert.Equal(ModelDownloadFailure.Describe(stalled), ModelDownloadFailure.DescribeStall(stalled));
        Assert.Null(ModelDownloadFailure.DescribeStall(new InsufficientModelStorageException("Model", @"C:\", 2, 1)));
        Assert.Null(ModelDownloadFailure.DescribeStall(new HttpRequestException("offline")));
        Assert.Null(ModelDownloadFailure.DescribeStall(new InvalidDataException("Model asset verification failed.")));
        Assert.Null(ModelDownloadFailure.DescribeStall(null));
    }
}
