using System.IO.Compression;
using System.Security.Cryptography;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>The downloaded files. One is in place only after its checksum matched and it was unpacked completely.</summary>
internal sealed class TinyAsrAssets(HttpClient http, string directory, Func<string?> refusal, string baseUrl = TinyAsrCatalog.BaseUrl,
    TinyAsrFile? voiceActivity = null, TinyAsrFile? languageDetector = null, IReadOnlyList<TinyAsrPack>? packs = null)
{
    private const string Compressed = ".gz.unverified";
    private const string Unpacking = ".unpacking";
    private readonly TinyAsrFile[] _shared = [voiceActivity ?? TinyAsrCatalog.VoiceActivity, languageDetector ?? TinyAsrCatalog.LanguageDetector];

    internal IReadOnlyList<TinyAsrPack> Packs { get; } = packs ?? TinyAsrCatalog.Packs;
    internal string VoiceActivityPath => PathOf(_shared[0]);
    internal string LanguageDetectorPath => PathOf(_shared[1]);
    internal string PathOf(TinyAsrFile file) => Path.Join(directory, file.Name);

    internal bool IsInstalled(TinyAsrPack pack) => _shared.Append(pack.File).All(file => File.Exists(PathOf(file)));

    internal IReadOnlyList<TinyAsrPack> Installed() => _shared.All(file => File.Exists(PathOf(file)))
        ? [.. Packs.Where(pack => File.Exists(PathOf(pack.File)))] : [];

    internal async Task InstallAsync(TinyAsrPack pack, string name, IProgress<double>? progress, CancellationToken ct)
    {
        var missing = _shared.Append(pack.File).Where(file => !File.Exists(PathOf(file))).ToArray();
        if (missing.Length == 0) return;
        Directory.CreateDirectory(directory);
        double total = missing.Sum(file => file.Size);
        // The unpacked files are up to a fifth larger than the compressed ones, and both exist for a moment.
        ModelStorageSpace.EnsureAvailable(directory, (long)(total * 1.2) + missing.Max(file => file.Size), name);
        double done = 0;
        foreach (var file in missing)
        {
            ct.ThrowIfCancellationRequested();
            if (refusal() is { Length: > 0 } refused) throw new InvalidOperationException(refused);
            var archive = PathOf(file) + Compressed;
            var before = done;
            try
            {
                await ModelFileDownloader.DownloadAsync(http, $"{baseUrl}{file.Name}.gz", archive,
                    new Progress(value => progress?.Report((before + value * file.Size) / total)), ct).ConfigureAwait(false);
                await UnpackAsync(file, archive, ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (var rest in new[] { archive, archive + ".tmp", PathOf(file) + Unpacking }) ModelStorageSpace.TryRemoveAbandonedFile(rest);
            }
            done += file.Size;
            progress?.Report(done / total);
        }
    }

    /// <summary>Removes a pack. The shared files go with the last one.</summary>
    internal void Remove(TinyAsrPack pack)
    {
        File.Delete(PathOf(pack.File));
        if (Installed().Count > 0) return;
        foreach (var file in _shared) File.Delete(PathOf(file));
    }

    private async Task UnpackAsync(TinyAsrFile file, string archive, CancellationToken ct)
    {
        var target = PathOf(file);
        await using (var source = File.OpenRead(archive))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(source, ct).ConfigureAwait(false));
            if (source.Length != file.Size || !hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The downloaded {file.Name} does not match its expected checksum.");
            source.Position = 0;
            await using var unzipped = new GZipStream(source, CompressionMode.Decompress);
            await using var output = File.Create(target + Unpacking);
            await unzipped.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        File.Move(target + Unpacking, target, overwrite: true);
    }

    // Reports in order and at once; Progress<T> would post to a captured context.
    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
