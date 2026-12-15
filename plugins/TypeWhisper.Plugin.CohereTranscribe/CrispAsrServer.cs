using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.CohereTranscribe;

internal sealed record CrispAsrServerConfiguration(
    string ModelId,
    string ExecutablePath,
    CohereModelPaths ModelPaths,
    CrispAsrBackend Backend,
    int ThreadCount)
{
    /// <summary>The model generation, which decides the server arguments and the request fields.</summary>
    internal CohereModelFamily Family => CohereModelCatalog.Resolve(ModelId).Family;
}

internal interface ICrispAsrServer : IDisposable
{
    bool IsRunning { get; }

    CrispAsrBackend? ActiveBackend { get; }

    Task StartAsync(CrispAsrServerConfiguration configuration, CancellationToken cancellationToken);

    Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        CancellationToken cancellationToken);

    Task StopAsync();
}

internal sealed class CrispAsrServer : ICrispAsrServer
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DiagnosticsTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _httpClient;
    private readonly Action<PluginLogLevel, string> _log;
    private readonly object _outputLock = new();
    private readonly Queue<string> _outputTail = new();
    private readonly VulkanDeviceSelector _vulkanDevices;

    private Process? _process;
    private WindowsProcessJob? _processJob;
    private string? _baseUrl;
    private string? _apiKey;
    private string? _modelId;
    private CohereModelFamily _family;

    internal CrispAsrServer(Action<PluginLogLevel, string> log)
    {
        _log = log;
        _vulkanDevices = new VulkanDeviceSelector(RunDiagnosticsAsync, log);
        _httpClient = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false,
            ConnectCallback = ConnectToOwnedProcessAsync
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private async ValueTask<Stream> ConnectToOwnedProcessAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        if (context.DnsEndPoint.Host != "127.0.0.1") throw new IOException("Only loopback speech connections are allowed.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
            var clientPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            var owner = LoopbackListenerOwner.FindProcess(context.DnsEndPoint.Port, clientPort);
            if (owner is null || _processJob?.ContainsProcess(owner.Value) != true)
                throw new ListenerCollisionException("The speech connection does not belong to the local runtime.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    public bool IsRunning => _process is { HasExited: false } && _baseUrl is not null;

    public CrispAsrBackend? ActiveBackend { get; private set; }

    public async Task StartAsync(CrispAsrServerConfiguration configuration, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await StartAttemptAsync(configuration, cancellationToken); return; }
            catch (ListenerCollisionException) when (attempt < 2)
            { cancellationToken.ThrowIfCancellationRequested(); }
        }
    }

    private async Task StartAttemptAsync(
        CrispAsrServerConfiguration configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        await StopAsync();

        if (!File.Exists(configuration.ExecutablePath))
        {
            throw new FileNotFoundException(
                "The local CrispASR runtime executable is missing.",
                configuration.ExecutablePath);
        }

        Directory.CreateDirectory(configuration.ModelPaths.CacheDirectory);

        var port = ReserveLoopbackPort();
        var apiKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var vulkanDevice = configuration.Backend == CrispAsrBackend.Vulkan
            ? await _vulkanDevices.SelectAsync(configuration.ExecutablePath, cancellationToken)
            : null;
        var startInfo = BuildStartInfo(configuration, port, apiKey, vulkanDevice);
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        process.OutputDataReceived += (_, args) => CaptureOutput(args.Data);
        process.ErrorDataReceived += (_, args) => CaptureOutput(args.Data);

        lock (_outputLock)
            _outputTail.Clear();

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("CrispASR did not start.");

            _process = process;
            _processJob = WindowsProcessJob.CreateAndAssign(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // The launcher is blocked on stdin until job assignment succeeds.
            // If the host dies first, EOF makes the gate fail and no child starts.
            process.StandardInput.WriteLine("start");
            process.StandardInput.Close();

            _baseUrl = $"http://127.0.0.1:{port}";
            _apiKey = apiKey;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(StartupTimeout);
            await WaitUntilReadyAsync(process, _baseUrl, timeout.Token);

            ActiveBackend = configuration.Backend;
            _modelId = configuration.ModelId;
            _family = configuration.Family;
            _log(
                PluginLogLevel.Info,
                $"CrispASR {CohereLocalAssetManager.GetRuntimeVersion(configuration.Family)} is ready on loopback using {GetBackendName(configuration.Backend)}.");
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            var output = GetOutputTail();
            await StopAsync();
            throw new TimeoutException(
                $"CrispASR did not become ready within {StartupTimeout.TotalMinutes:0} minutes.{output}",
                exception);
        }
        catch
        {
            if (_process is null)
                process.Dispose();
            await StopAsync();
            throw;
        }
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        CancellationToken cancellationToken)
    {
        if (!IsRunning
            || _baseUrl is null
            || _apiKey is null
            || _modelId is null
            || _process is null)
        {
            throw new InvalidOperationException("The local Cohere Transcribe model is not loaded.");
        }

        if (_process.HasExited)
        {
            throw new InvalidOperationException(
                $"The local CrispASR process exited unexpectedly with code {_process.ExitCode}.{GetOutputTail()}");
        }

        try
        {
            VerifyListenerOwner(new Uri(_baseUrl).Port, requireListener: true);
            if (_family == CohereModelFamily.Transcribe2)
            {
                using var request = CreateTranscribe2Request(_baseUrl, _apiKey, _modelId, wavAudio, language);
                using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_httpClient, request, cancellationToken);
                return ParseTranscribe2Response(await response.Content.ReadAsStringAsync(cancellationToken));
            }

            return await OpenAiTranscriptionHelper.TranscribeAsync(
                _httpClient,
                _baseUrl,
                _apiKey,
                _modelId,
                wavAudio,
                language,
                translate: false,
                responseFormat: "verbose_json",
                cancellationToken,
                prompt: null);
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            // A live launcher is not proof that its listener survived. Let the caller
            // restart the owned process before retrying a failed connection.
            _baseUrl = null;
            ActiveBackend = null;
            throw;
        }
    }

    public async Task StopAsync()
    {
        var process = _process;
        var processJob = _processJob;
        _process = null;
        _processJob = null;
        _baseUrl = null;
        _apiKey = null;
        _modelId = null;
        ActiveBackend = null;

        if (process is null)
        {
            processJob?.Dispose();
            return;
        }

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);

            using var timeout = new CancellationTokenSource(ShutdownTimeout);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log(PluginLogLevel.Warning, "Timed out while stopping the local CrispASR process.");
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            process.Dispose();
            processJob?.Dispose();
        }
    }

    public void Dispose()
    {
        StopAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        _httpClient.Dispose();
    }

    /// <summary>
    /// Builds a Transcribe 2 request. It always names the language, <c>auto</c> when none is chosen, and asks for
    /// word times, which CrispASR returns inside <c>segments[].words</c> of <c>verbose_json</c>.
    /// </summary>
    internal static HttpRequestMessage CreateTranscribe2Request(
        string baseUrl,
        string apiKey,
        string modelId,
        byte[] wavAudio,
        string? language)
    {
        var request = OpenAiTranscriptionHelper.CreateRequest(
            baseUrl,
            apiKey,
            modelId,
            new OpenAiTranscriptionUpload(wavAudio, "audio.wav", "audio/wav"),
            language: null,
            translate: false,
            responseFormat: "verbose_json",
            prompt: null,
            OpenAiTranscriptionRequestOptions.Default);
        var content = (MultipartFormDataContent)request.Content!;
        content.Add(new StringContent(string.IsNullOrEmpty(language) ? AutoLanguage : language), "language");
        content.Add(new StringContent("word"), "timestamp_granularities[]");
        return request;
    }

    /// <summary>
    /// Reads a Transcribe 2 answer. With <c>language=auto</c> CrispASR reports <c>auto</c> instead of the detected
    /// language, so no language is reported then. Word times become token timings in seconds; a missing or malformed
    /// word is skipped and the text stays as it is.
    /// </summary>
    internal static PluginTranscriptionResult ParseTranscribe2Response(string json)
    {
        var result = OpenAiTranscriptionHelper.ParseTranscriptionResponse(json);
        using var document = JsonDocument.Parse(json);
        var language = result.DetectedLanguage is { Length: > 0 } reported
            && !reported.Equals(AutoLanguage, StringComparison.OrdinalIgnoreCase)
                ? reported
                : null;
        return result with { DetectedLanguage = language, TokenTimings = ReadWordTimings(document.RootElement) };
    }

    private const string AutoLanguage = "auto";

    internal static IReadOnlyList<VocabularyTokenTiming> ReadWordTimings(JsonElement root)
    {
        var timings = new List<VocabularyTokenTiming>();
        if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind == JsonValueKind.Object)
                    AddWords(segment, timings);
            }
        }

        // OpenAI's own format puts the words at the top level; accept it as well.
        if (timings.Count == 0)
            AddWords(root, timings);
        return timings;
    }

    private static void AddWords(JsonElement owner, List<VocabularyTokenTiming> timings)
    {
        if (!owner.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array)
            return;

        foreach (var word in words.EnumerateArray())
        {
            if (word.ValueKind != JsonValueKind.Object
                || !word.TryGetProperty("word", out var textElement)
                || textElement.ValueKind != JsonValueKind.String
                || textElement.GetString() is not { } text
                || string.IsNullOrWhiteSpace(text)
                || Seconds(word, "start") is not { } start
                || Seconds(word, "end") is not { } end
                || end < start)
            {
                continue;
            }

            timings.Add(new VocabularyTokenTiming(text.Trim(), start, end));
        }
    }

    private static double? Seconds(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;

        double number;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDouble(out number))
                return null;
        }
        else if (value.ValueKind != JsonValueKind.String
            || !double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            return null;
        }

        return double.IsFinite(number) && number >= 0 ? number : null;
    }

    /// <summary>
    /// Builds the server launch. <paramref name="vulkanDevice"/> is the <c>--device</c> value from
    /// <see cref="VulkanDeviceSelector"/> and is passed only with the Vulkan backend.
    /// </summary>
    internal static ProcessStartInfo BuildStartInfo(
        CrispAsrServerConfiguration configuration,
        int port,
        string apiKey,
        int? vulkanDevice = null)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var physicalLocalAppData = TryGetPhysicalLocalAppData(configuration.ExecutablePath, localAppData);
        var executablePath = ResolveUnpackagedChildPath(
            configuration.ExecutablePath,
            localAppData,
            physicalLocalAppData);
        var modelPath = ResolveUnpackagedChildPath(
            configuration.ModelPaths.ModelPath,
            localAppData,
            physicalLocalAppData);
        var languageIdModelPath = ResolveUnpackagedChildPath(
            configuration.ModelPaths.LanguageIdModelPath,
            localAppData,
            physicalLocalAppData);
        var vadModelPath = ResolveUnpackagedChildPath(
            configuration.ModelPaths.VadModelPath,
            localAppData,
            physicalLocalAppData);
        var cacheDirectory = ResolveUnpackagedChildPath(
            configuration.ModelPaths.CacheDirectory,
            localAppData,
            physicalLocalAppData);
        var runtimeDirectory = Path.GetDirectoryName(executablePath)
            ?? AppContext.BaseDirectory;
        var backend = GetBackendName(configuration.Backend);
        var transcribe2 = configuration.Family == CohereModelFamily.Transcribe2;
        // cmd.exe /s strips the outermost quote pair. The doubled leading quote
        // preserves the executable's quoted path, including paths with spaces.
        var command =
            "\"\"%TYPEWHISPER_CRISPASR_EXECUTABLE%\""
            + " --server"
            + (transcribe2 ? " --backend cohere_v2" : " --backend cohere")
            + " --model \"%TYPEWHISPER_CRISPASR_MODEL%\""
            + " --host 127.0.0.1"
            + $" --port {port.ToString(CultureInfo.InvariantCulture)}"
            + " --language auto"
            // Transcribe 2 detects the language itself and its clean mode drops fillers. The VAD chain made it less
            // accurate and slower, while silence and noise already return no text without it.
            + (transcribe2
                ? " --transcript-mode clean"
                : " --lid-backend ecapa"
                    + " --lid-model \"%TYPEWHISPER_CRISPASR_LID_MODEL%\""
                    + " --vad"
                    + " --vad-model \"%TYPEWHISPER_CRISPASR_VAD_MODEL%\""
                    + " --strict-pipeline"
                    + " --require-vad")
            + $" --threads {configuration.ThreadCount.ToString(CultureInfo.InvariantCulture)}"
            + $" --gpu-backend {backend}"
            + (configuration.Backend == CrispAsrBackend.Cpu ? " --no-gpu" : string.Empty)
            + (configuration.Backend == CrispAsrBackend.Vulkan && vulkanDevice is { } device
                ? $" --device {device.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty)
            + "\"";

        var startInfo = new ProcessStartInfo
        {
            // An executable launched directly by an MSIX desktop process inherits
            // its packaged DLL search order. The intermediate command process makes
            // CrispASR a grandchild, which Windows starts outside that environment.
            FileName = Path.Join(Environment.SystemDirectory, "cmd.exe"),
            Arguments = GateLaunchCommand(command[1..^1]),
            WorkingDirectory = runtimeDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        startInfo.Environment["CRISPASR_API_KEYS"] = apiKey;
        startInfo.Environment["CRISPASR_CACHE_DIR"] = cacheDirectory;
        startInfo.Environment["TYPEWHISPER_CRISPASR_EXECUTABLE"] = executablePath;
        startInfo.Environment["TYPEWHISPER_CRISPASR_MODEL"] = modelPath;
        if (!transcribe2)
        {
            startInfo.Environment["TYPEWHISPER_CRISPASR_LID_MODEL"] = languageIdModelPath;
            startInfo.Environment["TYPEWHISPER_CRISPASR_VAD_MODEL"] = vadModelPath;
        }
        return startInfo;
    }

    /// <summary>
    /// Builds <c>crispasr --diagnostics</c>, optionally with <c>--device N</c>, launched through the same command
    /// process as the server, so the runtime sees the same environment and Vulkan device order. Like the server, the
    /// command waits on standard input until it belongs to a job. CrispASR runs the diagnostics as soon as it reads
    /// that argument, so <c>--device</c> has to come first.
    /// </summary>
    internal static ProcessStartInfo BuildDiagnosticsStartInfo(string executablePath, int? device)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var resolvedPath = ResolveUnpackagedChildPath(
            executablePath,
            localAppData,
            TryGetPhysicalLocalAppData(executablePath, localAppData));
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Join(Environment.SystemDirectory, "cmd.exe"),
            Arguments = GateLaunchCommand(
                "\"%TYPEWHISPER_CRISPASR_EXECUTABLE%\""
                + (device is { } index ? $" --device {index.ToString(CultureInfo.InvariantCulture)}" : string.Empty)
                + " --diagnostics"),
            WorkingDirectory = Path.GetDirectoryName(resolvedPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.Environment["TYPEWHISPER_CRISPASR_EXECUTABLE"] = resolvedPath;
        return startInfo;
    }

    private static async Task<string> RunDiagnosticsAsync(
        string executablePath,
        int? device,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = BuildDiagnosticsStartInfo(executablePath, device) };
        if (!process.Start())
            throw new InvalidOperationException("CrispASR diagnostics did not start.");

        // The job ends the runtime with the host, and on a timeout; if assigning fails, closing standard input with
        // the process makes the launch gate fail before CrispASR starts.
        using var processJob = WindowsProcessJob.CreateAndAssign(process);
        process.StandardInput.WriteLine("start");
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DiagnosticsTimeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return await output + Environment.NewLine + await error;
        }
        catch (OperationCanceledException)
        {
            processJob.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(
                $"CrispASR diagnostics did not finish within {DiagnosticsTimeout.TotalSeconds:0} seconds.");
        }
    }

    internal static string GateLaunchCommand(string command) =>
        "/d /s /v:off /c \"set /p TYPEWHISPER_CRISPASR_START= >nul && " + command + "\"";

    internal static string ResolveUnpackagedChildPath(
        string path,
        string localAppData,
        string? physicalLocalAppData)
    {
        var resolvedPath = Path.GetFullPath(path);
        if (string.IsNullOrWhiteSpace(localAppData) || string.IsNullOrWhiteSpace(physicalLocalAppData))
            return resolvedPath;

        var localAppDataRoot = Path.GetFullPath(localAppData);
        var physicalLocalAppDataRoot = Path.GetFullPath(physicalLocalAppData);

        if (IsSameOrUnderDirectory(resolvedPath, physicalLocalAppDataRoot)
            || !IsSameOrUnderDirectory(resolvedPath, localAppDataRoot))
        {
            return resolvedPath;
        }

        return Path.Join(
            physicalLocalAppDataRoot,
            Path.GetRelativePath(localAppDataRoot, resolvedPath));
    }

    private static bool IsSameOrUnderDirectory(string path, string directory)
    {
        var normalizedDirectory = directory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        return path.Equals(normalizedDirectory, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(
                normalizedDirectory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns the folder that physically holds <paramref name="localAppData"/> for <paramref name="probePath"/>, an
    /// existing file below it, or <see langword="null"/> when the file is stored where its path says.
    /// </summary>
    /// <remarks>
    /// The Microsoft Store app stores files it creates under %LOCALAPPDATA% in its package's LocalCache folder. Only
    /// the app's own processes see them at the original path; cmd.exe, which starts CrispASR, needs the physical one.
    /// The final path of the file names that folder. Windows Runtime's ApplicationData cannot tell it here: the plugin
    /// runs in its own load context, where ApplicationData.Current throws.
    /// </remarks>
    internal static string? TryGetPhysicalLocalAppData(string probePath, string localAppData)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(localAppData))
            return null;

        var logicalPath = Path.GetFullPath(probePath);
        var logicalRoot = Path.GetFullPath(localAppData).TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        if (!IsSameOrUnderDirectory(logicalPath, logicalRoot) || logicalPath.Length == logicalRoot.Length)
            return null;

        var physicalPath = GetFinalPath(logicalPath);
        var relativePath = Path.GetRelativePath(logicalRoot, logicalPath);
        if (physicalPath is null
            || physicalPath.Equals(logicalPath, StringComparison.OrdinalIgnoreCase)
            || !physicalPath.EndsWith(Path.DirectorySeparatorChar + relativePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return physicalPath[..^(relativePath.Length + 1)];
    }

    /// <summary>Returns where an existing file is actually stored, or <see langword="null"/> if that cannot be determined.</summary>
    internal static string? GetFinalPath(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var file = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var buffer = new char[32768];
            var length = GetFinalPathNameByHandleW(file, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length)
                return null;

            var finalPath = new string(buffer, 0, (int)length);
            finalPath = finalPath.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + finalPath[8..]
                : finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? finalPath[4..]
                : finalPath;
            return File.Exists(finalPath) ? finalPath : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        Microsoft.Win32.SafeHandles.SafeFileHandle file,
        char[] buffer,
        uint length,
        uint flags);

    private async Task WaitUntilReadyAsync(
        Process process,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                if (IsPortUnavailable(new Uri(baseUrl).Port))
                    throw new ListenerCollisionException("The speech port was unavailable when the runtime tried to bind. Retry loading on another port.");
                throw new InvalidOperationException(
                    $"CrispASR exited during startup with code {DescribeExitCode(process.ExitCode)}{GetOutputTail()}");
            }

            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                if (!VerifyListenerOwner(new Uri(baseUrl).Port, requireListener: false))
                { await Task.Delay(250, cancellationToken); continue; }
                using var response = await _httpClient.GetAsync(
                    $"{baseUrl}/health",
                    attempt.Token);
                if (response.StatusCode == HttpStatusCode.OK && !process.HasExited
                    && VerifyListenerOwner(new Uri(baseUrl).Port, requireListener: true))
                    return;
            }
            catch (Exception exception) when (
                (exception is HttpRequestException
                    or TaskCanceledException
                    or OperationCanceledException)
                && !cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(250, cancellationToken);
        }
    }

    private bool VerifyListenerOwner(int port, bool requireListener)
    {
        var owner = LoopbackListenerOwner.FindProcess(port);
        if (owner is null && !requireListener) return false;
        if (owner is null || _processJob?.ContainsProcess(owner.Value) != true)
            throw new ListenerCollisionException("The local speech port is owned by another process. Retry loading the model.");
        return true;
    }

    private sealed class ListenerCollisionException(string message) : IOException(message);

    private const int StatusDllNotFound = unchecked((int)0xC0000135);

    internal static string DescribeExitCode(int exitCode)
    {
        var code = $"0x{exitCode:X8}.";
        return exitCode == StatusDllNotFound
            ? code + " Windows could not find a DLL that CrispASR needs, usually from the Microsoft Visual C++ Redistributable (x64)."
            : code;
    }

    private static bool IsPortUnavailable(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { listener.Start(); return false; }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { return true; }
    }

    private void CaptureOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        lock (_outputLock)
        {
            _outputTail.Enqueue(line.Trim());
            while (_outputTail.Count > 80)
                _outputTail.Dequeue();
        }
    }

    private string GetOutputTail()
    {
        lock (_outputLock)
        {
            if (_outputTail.Count == 0)
                return string.Empty;

            return Environment.NewLine + string.Join(
                Environment.NewLine,
                _outputTail.TakeLast(20));
        }
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string GetBackendName(CrispAsrBackend backend) =>
        backend switch
        {
            CrispAsrBackend.Cpu => "cpu",
            CrispAsrBackend.Cuda => "cuda",
            CrispAsrBackend.Vulkan => "vulkan",
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null)
        };

}
