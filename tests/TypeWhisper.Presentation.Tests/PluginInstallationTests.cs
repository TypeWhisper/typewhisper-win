using TypeWhisper.PluginSDK;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class PluginInstallationTests
{
    private sealed class Reports : List<PluginInstallationProgress>, IProgress<PluginInstallationProgress>
    {
        public void Report(PluginInstallationProgress value) => Add(value);
    }

    [Fact]
    public void LargeDownloadReportsEachPercentageOnce()
    {
        var reports = new Reports();
        var steps = new PluginInstallation.Steps(reports);
        for (var block = 0; block <= 20_000; block++) steps.Report(new("Downloadingâ€¦", block / 20_000d));
        steps.Report(new("Verifying packageâ€¦"));
        steps.Report(new("Extracting packageâ€¦"));

        Assert.Equal(103, reports.Count);
        Assert.Equal(1, reports[100].Fraction);
        Assert.Equal(["Verifying packageâ€¦", "Extracting packageâ€¦"], reports.Skip(101).Select(report => report.Message));
    }
}
