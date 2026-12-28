using System.Security.Cryptography;
using System.Text.Json;

namespace TypeWhisper.Plugin.Diarization.Nemotron;

/// <summary>One pinned model file.</summary>
/// <param name="FileName">The file name in the model directory.</param>
/// <param name="DownloadUrl">The pinned download URL.</param>
/// <param name="SizeBytes">The exact size.</param>
/// <param name="Sha256">The SHA-256 of the exact bytes, in hexadecimal.</param>
internal sealed record NemotronModelFile(string FileName, string DownloadUrl, long SizeBytes, string Sha256) : IDownloadableModel;

/// <summary>
/// The fp32 ONNX export of NVIDIA Nemotron 3 Diarization by onnx-community, pinned to one Hugging Face revision and
/// verified by size and SHA-256.
/// </summary>
internal sealed class NemotronModelAssets
{
    internal const string Repository = "onnx-community/Nemotron-3-Diarization-ONNX";
    internal const string Revision = "353b6f8ad2cac3580e982d7fbdf0a010786b0406";
    private const string ModelName = "model.onnx";
    private const string BaseUrl = "https://huggingface.co/" + Repository + "/resolve/" + Revision + "/onnx/";
    private const string MarkerName = "verified.json";

    internal static readonly IReadOnlyList<NemotronModelFile> DefaultFiles =
    [
        new(ModelName, BaseUrl + "model.onnx", 303_466, "12a7c98fc1ee6ec98ea728c7ffd9fcf6b245f3c9c1ea9f7c2a7cc47c023e3f9d"),
        new("model.onnx_data", BaseUrl + "model.onnx_data", 398_184_448, "c293d9b5930eb9f6172f095ced052c0d1bbdbeb2594a115497583ca209b1dbd6")
    ];

    private readonly IReadOnlyList<NemotronModelFile> _files;
    private readonly string _repository;
    private readonly string _revision;

    /// <param name="root">The plugin's asset directory; the model lives in a folder named after its revision.</param>
    /// <param name="files">The pinned files; tests pass their own.</param>
    internal NemotronModelAssets(string root, IReadOnlyList<NemotronModelFile>? files = null)
        : this(root, "nemotron-3-diarization-", Repository, Revision, files ?? DefaultFiles) { }

    private NemotronModelAssets(string root, string name, string repository, string revision, IReadOnlyList<NemotronModelFile> files)
    {
        Directory = Path.Join(root, name + revision[..12]);
        _repository = repository;
        _revision = revision;
        _files = files;
    }

    /// <summary>The model that describes voices, in its own folder beside the one that tells speakers apart.</summary>
    internal static NemotronModelAssets ForVoices(string root, IReadOnlyList<NemotronModelFile>? files = null) =>
        new(root, "wespeaker-resnet34-lm-", VoicePrintSession.Repository, VoicePrintSession.Revision, files ?? VoicePrintSession.Files);

    internal string Directory { get; }
    internal string Model => Path.Join(Directory, ModelName);
    internal long TotalBytes => _files.Sum(file => file.SizeBytes);

    /// <summary>Every file is present with its pinned size and was verified after its download.</summary>
    internal bool IsInstalled =>
        File.Exists(Path.Join(Directory, MarkerName))
        && _files.All(file => new FileInfo(Path.Join(Directory, file.FileName)) is { Exists: true } info && info.Length == file.SizeBytes);

    /// <summary>Downloads the missing files, resuming partial ones, and verifies each by size and SHA-256.</summary>
    internal async Task DownloadAsync(HttpClient client, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (IsInstalled) { progress?.Report(1); return; }
        System.IO.Directory.CreateDirectory(Directory);
        File.Delete(Path.Join(Directory, MarkerName));
        var total = (double)TotalBytes;
        long done = 0;
        foreach (var file in _files)
        {
            var destination = Path.Join(Directory, file.FileName);
            var completed = done;
            var fileProgress = progress is null ? null : new Relay(value => progress.Report(Math.Min(0.99, (completed + (value * file.SizeBytes)) / total)));
            if (!await IsVerifiedAsync(destination, file, cancellationToken).ConfigureAwait(false))
                await ResumableModelDownloader.DownloadAsync(client, file, destination, fileProgress, cancellationToken).ConfigureAwait(false);
            done += file.SizeBytes;
        }

        await File.WriteAllTextAsync(Path.Join(Directory, MarkerName), JsonSerializer.Serialize(new
        {
            repository = _repository, revision = _revision, files = _files.Select(file => new { file.FileName, file.SizeBytes, file.Sha256 })
        }), cancellationToken).ConfigureAwait(false);
        progress?.Report(1);
    }

    /// <summary>Removes the model directory.</summary>
    internal void Delete()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
    }

    private static async Task<bool> IsVerifiedAsync(string path, NemotronModelFile file, CancellationToken cancellationToken)
    {
        if (new FileInfo(path) is not { Exists: true } info || info.Length != file.SizeBytes) return false;
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false))
            .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Relay(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
