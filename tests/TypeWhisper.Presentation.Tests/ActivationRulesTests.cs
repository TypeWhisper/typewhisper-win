using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public class ActivationRulesTests
{
    [Fact]
    public void AStartWithoutArgumentsOpensTheSmallWindowOnceSetupIsFinished()
    {
        var request = ApplicationActivationRequest.ParseCommandLine("\"C:\\TypeWhisper\\current\\TypeWhisper.exe\"");
        Assert.True(ActivationRules.OpensSmallWindow(request, setupCompleted: true));
        Assert.False(ActivationRules.OpensSmallWindow(request, setupCompleted: false));
    }

    [Theory]
    [InlineData("--settings")]
    [InlineData("--settings --page shortcuts")]
    [InlineData("--dashboard")]
    [InlineData("--history")]
    [InlineData("--setup")]
    [InlineData("--unknown")]
    [InlineData("--minimized")]
    public void ANamedDestinationNeverOpensTheSmallWindow(string arguments)
    {
        var request = ApplicationActivationRequest.ParseCommandLine("\"C:\\TypeWhisper\\current\\TypeWhisper.exe\" " + arguments);
        Assert.False(ActivationRules.OpensSmallWindow(request, setupCompleted: true));
        Assert.False(ActivationRules.OpensSmallWindow(request, setupCompleted: false));
    }
}
