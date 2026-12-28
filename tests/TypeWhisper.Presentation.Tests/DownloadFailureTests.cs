using System.Net;
using System.Net.Sockets;
using Xunit;
using TypeWhisper.Presentation;

namespace TypeWhisper.Presentation.Tests;

public sealed class DownloadFailureTests
{
    public static TheoryData<Exception, string> Reasons => new()
    {
        { new HttpRequestException("Response status code does not indicate success: 403 (rate limit exceeded).", null, HttpStatusCode.Forbidden), "too many requests" },
        { new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).", null, HttpStatusCode.Forbidden), "(HTTP 403)" },
        { new HttpRequestException("Response status code does not indicate success: 429.", null, HttpStatusCode.TooManyRequests), "too many requests" },
        { new HttpRequestException("Response status code does not indicate success: 500.", null, HttpStatusCode.InternalServerError), "(HTTP 500)" },
        { new HttpRequestException("No such host is known."), "could not be reached" },
        { new AggregateException(new SocketException(10061)), "could not be reached" },
        { new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely, with at least 90 additional bytes expected."), "could not be reached" },
        { new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."), "did not answer in time" },
        { new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)), "not enough free space on this PC" },
        { new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020)), "could not be saved" },
        { new UnauthorizedAccessException("Access to the path is denied."), "could not be saved" }
    };

    [Theory]
    [MemberData(nameof(Reasons), DisableDiscoveryEnumeration = true)]
    public void ReasonAndNextStepAreSaidInTheWordsOfTheApp(Exception error, string expected)
    {
        var text = DownloadFailure.Text(error);
        Assert.Contains(expected, text);
        Assert.DoesNotContain(error.Message, text);
    }

    public static TheoryData<Exception> OtherReasons => new()
    {
        new InvalidOperationException("The channel is unknown."),
        new IOException("The model failed its integrity check."),
        new FileNotFoundException("The package is missing.")
    };

    [Theory]
    [MemberData(nameof(OtherReasons), DisableDiscoveryEnumeration = true)]
    public void OtherReasonsKeepTheirWords(Exception error)
    {
        Assert.Equal(error.Message, DownloadFailure.Text(error));
        Assert.Null(DownloadFailure.Known(error));
    }

    [Fact]
    public void DamagedPluginIsNotDescribedInTechnicalTerms()
    {
        Assert.Contains("incomplete or damaged", DownloadFailure.PluginText(new InvalidDataException("Package checksum does not match the catalog.")));
        Assert.Contains("could not be reached", DownloadFailure.PluginText(new HttpRequestException("No such host is known.")));
    }
}
