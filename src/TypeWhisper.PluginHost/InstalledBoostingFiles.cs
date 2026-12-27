using System.Security.Cryptography;
using System.Text.Json;

namespace TypeWhisper.PluginHost;

/// <summary>
/// Checks the installed files of dictionary boosting against the receipt the plugin wrote with them, as the plugin does
/// before it loads them. The plugin fetches damaged files again, so while downloads are refused the host checks instead.
/// </summary>
public sealed class InstalledBoostingFiles
{
    private static readonly string[] Required = ["model.int8.onnx", "tokens.txt", "tokenizer.json"];
    // A file written again within the file system's time resolution may keep its time, so a younger one is not remembered.
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);
    private sealed record Receipt(Dictionary<string, string>? Files, Dictionary<string, Stamp?>? Stamps);
    private sealed record Stamp(long Size, long ModifiedTicks);
    // The files this process has already read and found intact.
    private readonly Dictionary<string, (Stamp Stamp, string Hash)> _verified = new(StringComparer.Ordinal);

    /// <summary>Whether every file is there and unchanged. Callers do not run it twice at once.</summary>
    public async Task<bool> AreIntactAsync(string directory, CancellationToken ct = default)
    {
        var path = Path.Combine(directory, "verified-assets.json");
        if (!File.Exists(path)) return false;
        Receipt? receipt;
        try { receipt = JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)); }
        catch (JsonException) { return false; }
        foreach (var name in Required)
        {
            var file = new FileInfo(Path.Combine(directory, name));
            if (!file.Exists || receipt?.Files?.GetValueOrDefault(name) is not { } hash) return false;
            var checkedAt = DateTime.UtcNow;
            var stamp = new Stamp(file.Length, file.LastWriteTimeUtc.Ticks);
            if (receipt.Stamps?.GetValueOrDefault(name) == stamp || _verified.GetValueOrDefault(file.FullName) == (stamp, hash)) continue;
            await using (var stream = file.OpenRead())
                if (!string.Equals(hash, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase)) return false;
            if (stamp.ModifiedTicks < (checkedAt - SettleTime).Ticks) _verified[file.FullName] = (stamp, hash);
        }
        return true;
    }
}
