using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

/// <summary>AllowModelDownloads as the app reads it: missing (null), 0, 1, or a value it cannot interpret, which refuses as well.</summary>
internal static class DownloadRule
{
    internal const string Off = "Model downloads are turned off by your organization.";
    internal const long Invalid = 5;

    internal static ManagedProviderPolicy Policy(long? value) => ManagedProviderPolicy.From(ManagedPolicyValidator.Validate(new(true, null,
        value is { } number ? ManagedPolicyRawSection.Of([KeyValuePair.Create(ManagedPolicyKeys.AllowModelDownloads, ManagedPolicyRawValue.FromNumber(number))])
            : ManagedPolicyRawSection.Missing, ManagedPolicyRawSection.Missing), 1, DateTimeOffset.UnixEpoch));

    internal static string? Refusal(long? value) => Policy(value).ModelDownloadRefusal();
}
