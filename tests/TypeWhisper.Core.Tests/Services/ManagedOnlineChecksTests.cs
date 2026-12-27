using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

public class ManagedOnlineChecksTests
{
    private const string Key = ManagedPolicyKeys.AllowAutomaticOnlineChecks;

    private static ManagedPolicyRawSection Section(ManagedPolicyRawValue value) =>
        ManagedPolicyRawSection.Of([KeyValuePair.Create(Key, value)]);

    private static ManagedPolicySnapshot Validate(ManagedPolicyRawSection? enforced = null, ManagedPolicyRawSection? recommended = null) =>
        ManagedPolicyValidator.Validate(new(true, null, enforced ?? ManagedPolicyRawSection.Missing,
            recommended ?? ManagedPolicyRawSection.Missing), 1, DateTimeOffset.UtcNow);

    [Fact]
    public void WithoutTheKeyOrWithOneTheAppChecksOnItsOwn()
    {
        Assert.True(ManagedOnlineChecks.Allowed(ManagedPolicySnapshot.Empty));
        Assert.True(ManagedOnlineChecks.Allowed(Validate()));
        Assert.True(ManagedOnlineChecks.Allowed(Validate(Section(ManagedPolicyRawValue.FromNumber(1)))));
        Assert.Null(ManagedOnlineChecks.Refusal(Validate()));
    }

    [Fact]
    public void ZeroTurnsTheChecksOff()
    {
        var snapshot = Validate(Section(ManagedPolicyRawValue.FromNumber(0)));

        Assert.False(ManagedOnlineChecks.Allowed(snapshot));
        Assert.Contains("turned off by your organization", ManagedOnlineChecks.Refusal(snapshot));
        Assert.Empty(snapshot.Issues);
    }

    [Fact]
    public void AnInvalidValueCountsAsOffUntilItIsCorrected()
    {
        var wrongNumber = Validate(Section(ManagedPolicyRawValue.FromNumber(2)));
        var wrongType = Validate(Section(ManagedPolicyRawValue.FromText("1")));

        Assert.False(ManagedOnlineChecks.Allowed(wrongNumber));
        Assert.False(ManagedOnlineChecks.Allowed(wrongType));
        Assert.Contains(wrongNumber.Issues, issue => issue.Key == Key);
        Assert.Contains(wrongType.Issues, issue => issue.Key == Key);
    }

    [Fact]
    public void AnUnreadablePolicyTurnsTheChecksOff() =>
        Assert.False(ManagedOnlineChecks.Allowed(ManagedPolicyValidator.Validate(
            ManagedPolicyReading.Unreadable("IOException"), 1, DateTimeOffset.UtcNow)));

    [Fact]
    public void ARecommendedValueIsReportedAndIgnored()
    {
        var snapshot = Validate(recommended: Section(ManagedPolicyRawValue.FromNumber(0)));

        Assert.True(ManagedOnlineChecks.Allowed(snapshot));
        Assert.Contains(snapshot.Issues, issue => issue is { Key: Key, Scope: ManagedPolicyScope.Recommended });
    }
}
