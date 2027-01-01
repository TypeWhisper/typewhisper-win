using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugin.Qwen3Local;

internal sealed record QwenAssetFile(string Name, string Sha256, long Size);

// Each pinned file is downloaded from Url/<name>. Sha256 identifies the whole set, whose size is Size.
internal sealed record QwenAssetSource(string Name, string Url, string Sha256, long Size, IReadOnlyList<QwenAssetFile> Files)
{
    // What the folder of this set is called after the model's ID. Empty while a model has had only one set of files.
    internal string FolderSuffix { get; init; } = "";
    // The set an earlier plugin version installed in the folder without a suffix. It stays usable until this one is installed.
    internal string? OlderSha256 { get; init; }

    internal static QwenAssetSource FromFiles(string name, string baseUrl, params QwenAssetFile[] files) => new(name, baseUrl,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", files.Select(file => $"{file.Name} {file.Sha256} {file.Size}"))))),
        files.Sum(file => file.Size), files);
}

internal sealed class QwenModelAssets(HttpClient http, QwenAssetSource source, Func<string, long?>? availableBytes = null)
{
    // TypeWhisper publishes the files of all three models: known sherpa-onnx exports whose encoder and decoder it
    // quantized again with fewer errors. Revision and file hashes are pinned, so a changed upload is never installed.
    internal static readonly QwenAssetSource Model06B = QwenAssetSource.FromFiles("Qwen3-ASR 0.6B",
        "https://huggingface.co/TypeWhisper/Qwen3-ASR-0.6B-sherpa-onnx-int8/resolve/35a2aa261ebd001d6b543a628be436ab2b6bc20b",
        new("conv_frontend.onnx", "d22dc4423e0940e49884e903d2ea2f7e5567c14fc1aed97e4e26d6b8f208ef9e", 44148281),
        new("encoder.int8.onnx", "f9f87d610583d0c6e886b24ba332eccc70cf5754062d92da2ff7ee702d3c5072", 183171036),
        new("decoder.int8.onnx", "97b3c58d40ef4ed62ca3d532d7f760ee6667e19cf018a06e12684418cdb82cfa", 757988919),
        new("tokenizer/merges.txt", "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5", 1671853),
        new("tokenizer/vocab.json", "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910", 2776833),
        new("tokenizer/tokenizer_config.json", "4942d005604266809309cabc9f4e9cb89ce855d59b14681fdc0e1cc62ea26c4c", 12487))
        // The SHA-256 of the sherpa-onnx archive sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2.
        with { FolderSuffix = ".v2", OlderSha256 = "393f8a14e2f5fb96746aaab342997a40641001fbd5bf9592a080a8329178ee96" };
    internal static readonly QwenAssetSource Model17B = QwenAssetSource.FromFiles("Qwen3-ASR 1.7B",
        "https://huggingface.co/TypeWhisper/Qwen3-ASR-1.7B-sherpa-onnx-int8/resolve/267b07914bd08e39c37c6f7c0604bef89c879bea",
        new("conv_frontend.onnx", "3cb27a9fe94d95c938e476f2012b21aba2ec0bfceef33b0e58acd208946bafdd", 48080441),
        new("encoder.int8.onnx", "1bb30f653f75c6a6a4569c453d03d3755a2fc8239f512adf8fed634e76091f58", 315240242),
        new("decoder.int8.onnx", "514c16a0e2f4a84d5b2a7718e758befa67269064651fd39f4b5a6cee86cf4681", 2040450949),
        new("tokenizer/merges.txt", "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5", 1671853),
        new("tokenizer/vocab.json", "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910", 2776833),
        new("tokenizer/tokenizer_config.json", "4942d005604266809309cabc9f4e9cb89ce855d59b14681fdc0e1cc62ea26c4c", 12487))
        // thieunv-asilla/sherpa-onnx-qwen3-asr-1.7B-int8 at 69eb686f.
        with { FolderSuffix = ".v2", OlderSha256 = "4973236694312864c0645c1b492ff9cb5d0f92747b5b5a690b0a8c6feef8a45c" };
    // Reson8's Rumble-2-Flash is a fine-tune of Qwen3-ASR 0.6B with a 14-layer decoder.
    internal static readonly QwenAssetSource ModelRumble = QwenAssetSource.FromFiles("Rumble-2-Flash",
        "https://huggingface.co/TypeWhisper/Rumble-2-Flash-sherpa-onnx-int8/resolve/f7fe1517d3defc4b8d4d6158ca1d928f6c826603",
        new("conv_frontend.onnx", "00c48c47db2937884636a3d99f23166390088e8c939ff7e9e803e69b8af4c0b5", 44148280),
        new("encoder.int8.onnx", "4930e90dcf2dc3f8fd56e8ee7cc692b0b9bdb0f9f419954097e12fd427025f5e", 183171036),
        new("decoder.int8.onnx", "e33cee43280e5f23d533c4eb8451161d04340d6e9b7bc7bc0f5f7991c5039001", 427639768),
        new("tokenizer/merges.txt", "ca57770275b525f8766ed68bf4b2d1d66b85adc41b06d8b5686cc3ca2b808aa9", 1075910),
        new("tokenizer/vocab.json", "c5e356c0638515539c196bca5da724fcf35a91fceaf1a2204c2a7193adc21059", 1961918),
        new("tokenizer/tokenizer_config.json", "c812aa17410d17b1b8c12f499d5359d6d9bd7395729bc7a7e1742aaa21f2b7df", 13585))
        // The same repository at a8128305.
        with { FolderSuffix = ".v2", OlderSha256 = "d149b9162a4d14ed0d358ef7d815b2751e7f92f45133590eb6719b3530db71e6" };
    internal static readonly string[] RequiredFiles = ["conv_frontend.onnx", "encoder.int8.onnx",
        "decoder.int8.onnx", "tokenizer/merges.txt", "tokenizer/vocab.json", "tokenizer/tokenizer_config.json"];
    private readonly QwenAssetSource _source = source;

    /// <summary>Held by whoever adds or removes files of this model. Taken before the plugin's own gate.</summary>
    internal SemaphoreSlim Files { get; } = new(1);

    internal long Size => _source.Size;

    private string CurrentDirectory(string directory) => directory + _source.FolderSuffix;

    /// <summary>
    /// The folder to load the model from: the one with the current files, else the one with the older set, or null without
    /// a complete set. The sets never share a folder, so their files cannot mix.
    /// </summary>
    internal string? InstalledDirectory(string directory) =>
        IsComplete(CurrentDirectory(directory), _source.Sha256) ? CurrentDirectory(directory)
        : _source.OlderSha256 is { } older && IsComplete(directory, older) ? directory : null;

    /// <summary>Whether only the older set is installed.</summary>
    internal bool IsReplaceable(string directory) => InstalledDirectory(directory) is { } installed && installed != CurrentDirectory(directory);

    internal bool IsReady(string directory) => InstalledDirectory(directory) is not null;

    private static bool IsComplete(string directory, string sha256)
    {
        try
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(Path.Combine(directory, "ready.json")));
            return receipt?.Sha256 == sha256 && receipt.Files is not null && RequiredFiles.All(name =>
                receipt.Files.TryGetValue(name, out var size) && size > 0 &&
                new FileInfo(Path.Combine(directory, name)) is { Exists: true } file && file.Length == size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>
    /// Installs the current files. An older set stays untouched and in use until the new one is complete and verified;
    /// <see cref="RemoveOlder"/> deletes it afterwards.
    /// </summary>
    internal async Task DownloadAsync(string directory, IProgress<double>? progress, CancellationToken ct)
    {
        var current = CurrentDirectory(directory);
        if (IsComplete(current, _source.Sha256)) { progress?.Report(1); return; }
        RemoveAbandonedStaging(directory);
        if (current != directory) RemoveAbandonedStaging(current);
        ModelStorageSpace.EnsureAvailable(Path.GetDirectoryName(directory)!, _source.Size, _source.Name, availableBytes);
        var staging = current + ".download-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            var model = Path.Combine(staging, "model");
            Directory.CreateDirectory(model);
            await DownloadFilesAsync(_source.Files, model, progress, ct).ConfigureAwait(false);
            progress?.Report(.98);
            var receipt = new Receipt(_source.Sha256, RequiredFiles.ToDictionary(name => name,
                name => new FileInfo(Path.Combine(model, name)).Length));
            await File.WriteAllTextAsync(Path.Combine(model, "ready.json"), JsonSerializer.Serialize(receipt), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // Only a verified complete set becomes visible to the model manager.
            if (Directory.Exists(current)) Directory.Delete(current, true);
            Directory.Move(model, current);
            progress?.Report(1);
        }
        finally { Directory.Delete(staging, true); }
    }

    /// <summary>
    /// Deletes the older set once the current one is installed. Files another process still has loaded may refuse; what is
    /// left no longer counts as installed and goes with the next start.
    /// </summary>
    internal void RemoveOlder(string directory)
    {
        if (_source.OlderSha256 is null || !Directory.Exists(directory) || !IsComplete(CurrentDirectory(directory), _source.Sha256)) return;
        try { Directory.Delete(directory, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("The older Qwen model files could not be removed yet: " + ex.GetType().Name); }
    }

    /// <summary>Deletes every installed set of the model.</summary>
    internal void Remove(string directory)
    {
        foreach (var installed in new[] { CurrentDirectory(directory), directory }.Distinct().Where(Directory.Exists))
            Directory.Delete(installed, true);
    }

    private async Task DownloadFilesAsync(IReadOnlyList<QwenAssetFile> files, string destination, IProgress<double>? progress, CancellationToken ct)
    {
        long completed = 0;
        foreach (var file in files)
        {
            var path = Path.Join(destination, file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var response = await http.GetAsync(_source.Url + "/" + file.Name, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } size && size != file.Size)
                    throw new InvalidDataException("Unexpected Qwen model download size.");
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                if (await CopyAsync(input, output, file.Size, ct, bytes => progress?.Report(.98 * (completed + bytes) / _source.Size), hash).ConfigureAwait(false) != file.Size)
                    throw new InvalidDataException("Incomplete Qwen model download.");
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Qwen model checksum mismatch. The download was not installed.");
            completed += file.Size;
        }
    }

    // An interrupted download leaves its staging directory behind; a download still writing a file is kept.
    internal static void RemoveAbandonedStaging(string directory)
    {
        var parent = Path.GetDirectoryName(directory)!;
        if (!Directory.Exists(parent)) return;
        var prefix = Path.GetFileName(directory) + ".download-";
        var abandoned = Directory.EnumerateDirectories(parent, prefix + "*").Where(staging =>
            Guid.TryParseExact(Path.GetFileName(staging)[prefix.Length..], "N", out _)
            && (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0);
        foreach (var staging in abandoned)
        {
            if (Directory.EnumerateFiles(staging, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Any(IsInUse)) continue;
            try { Directory.Delete(staging, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Debug.WriteLine("Abandoned Qwen staging directory could not be removed: " + ex.GetType().Name); }
        }
    }

    // An active writer holds its file exclusively, so only files of an abandoned download can be opened here.
    private static bool IsInUse(string path)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static async Task<long> CopyAsync(Stream input, Stream output, long maximum, CancellationToken ct, Action<long>? progress = null,
        IncrementalHash? hash = null)
    {
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += count;
            if (total > maximum) throw new InvalidDataException("Qwen download exceeded its size limit.");
            hash?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            progress?.Invoke(total);
        }
        return total;
    }

    private sealed record Receipt(string Sha256, Dictionary<string, long> Files);
}
