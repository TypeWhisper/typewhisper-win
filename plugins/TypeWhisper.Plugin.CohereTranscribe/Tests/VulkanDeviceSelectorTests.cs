using System.IO;
using TypeWhisper.Plugin.CohereTranscribe;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class VulkanDeviceSelectorTests
{
    // Captured from CrispASR 0.8.57 --diagnostics on a PC with an AMD iGPU and an RTX 4060 Ti, in a session where
    // the Vulkan loader lists the iGPU first.
    private const string IntegratedFirst057 = """
        === ggml backends + devices ===
        ggml_vulkan: Found 2 Vulkan devices:
        ggml_vulkan: 0 = AMD Radeon(TM) Graphics (AMD proprietary driver) | uma: 1 | rebar: 1 | fp16: 1 | bf16: 0 | fp4: 0 | warp size: 32 | shared memory: 32768 | int dot: 1 | matrix cores: none
        ggml_vulkan: 1 = NVIDIA GeForce RTX 4060 Ti (NVIDIA) | uma: 0 | rebar: 1 | fp16: 1 | bf16: 1 | fp4: 0 | warp size: 32 | shared memory: 49152 | int dot: 1 | matrix cores: NV_coopmat2v
          registered backends: 2
            [0] Vulkan (devices: 2)
            [1] CPU (devices: 1)
          registered devices : 3
            [0] igpu   name=Vulkan0 desc=AMD Radeon(TM) Graphics mem=15412/16223 MiB id=?
            [1] gpu    name=Vulkan1 desc=NVIDIA GeForce RTX 4060 Ti mem=15339/16107 MiB id=0000:01:00.0
            [2] cpu    name=CPU desc=AMD Ryzen 7 7800X3D 8-Core Processor            mem=5616/31934 MiB id=?
        """;

    // CrispASR 0.8.24 on the same PC in the interactive desktop session, where the RTX is listed first.
    private const string DiscreteFirst024 = """
        ggml_vulkan: Found 2 Vulkan devices:
        ggml_vulkan: 0 = NVIDIA GeForce RTX 4060 Ti (NVIDIA) | uma: 0 | fp16: 1 | bf16: 1 | warp size: 32 | shared memory: 49152 | int dot: 1 | matrix cores: NV_coopmat2
        ggml_vulkan: 1 = AMD Radeon(TM) Graphics (AMD proprietary driver) | uma: 1 | fp16: 1 | bf16: 0 | warp size: 32 | shared memory: 32768 | int dot: 1 | matrix cores: none
          registered devices : 3
            [0] gpu    name=Vulkan0 desc=NVIDIA GeForce RTX 4060 Ti mem=15339/16107 MiB id=0000:01:00.0
            [1] igpu   name=Vulkan1 desc=AMD Radeon(TM) Graphics mem=15412/16223 MiB id=?
            [2] cpu    name=CPU desc=AMD Ryzen 7 7800X3D 8-Core Processor            mem=5431/31934 MiB id=?
        """;

    // --device 1 --diagnostics: GGML_VK_VISIBLE_DEVICES=1 leaves only that physical device, renamed Vulkan0.
    private const string OnlyRtx = """
        ggml_vulkan: Found 1 Vulkan devices:
        ggml_vulkan: 0 = NVIDIA GeForce RTX 4060 Ti (NVIDIA) | uma: 0 | rebar: 1 | fp16: 1 | bf16: 1 | fp4: 0 | warp size: 32 | shared memory: 49152 | int dot: 1 | matrix cores: NV_coopmat2v
          registered devices : 2
            [0] gpu    name=Vulkan0 desc=NVIDIA GeForce RTX 4060 Ti mem=15339/16107 MiB id=0000:01:00.0
            [1] cpu    name=CPU desc=AMD Ryzen 7 7800X3D 8-Core Processor            mem=5595/31934 MiB id=?
        """;

    private const string OnlyIgpu = """
          registered devices : 2
            [0] igpu   name=Vulkan0 desc=AMD Radeon(TM) Graphics mem=15412/16223 MiB id=?
            [1] cpu    name=CPU desc=AMD Ryzen 7 7800X3D 8-Core Processor            mem=5595/31934 MiB id=?
        """;

    private const string InvalidIndex = """
        ggml_vulkan: Invalid device index 5 in GGML_VK_VISIBLE_DEVICES.
          registered devices : 1
            [0] cpu    name=CPU desc=AMD Ryzen 7 7800X3D 8-Core Processor            mem=5825/31934 MiB id=?
        """;

    [Fact]
    public void ParseVulkanDevices_ReadsTypeDescriptionAndPciIdOfEachVulkanDevice()
    {
        var devices = VulkanDeviceSelector.ParseVulkanDevices(IntegratedFirst057.ReplaceLineEndings("\r\n"));

        Assert.Equal(
            [
                new CrispAsrVulkanDevice(0, "igpu", "AMD Radeon(TM) Graphics", null),
                new CrispAsrVulkanDevice(1, "gpu", "NVIDIA GeForce RTX 4060 Ti", "0000:01:00.0")
            ],
            devices);
        Assert.False(devices[0].IsDiscrete);
        Assert.True(devices[1].IsDiscrete);
    }

    [Theory]
    [InlineData("")]
    [InlineData("crispasr: unknown argument: --diagnostics")]
    [InlineData(InvalidIndex)]
    public void ParseVulkanDevices_WithoutVulkanDevicesReturnsNothing(string diagnostics) =>
        Assert.Empty(VulkanDeviceSelector.ParseVulkanDevices(diagnostics));

    [Fact]
    public void ParseVulkanDevices_AcceptsLinesWithoutMemoryOrId() =>
        Assert.Equal(
            [new CrispAsrVulkanDevice(0, "gpu", "Radeon RX 7800 XT", null)],
            VulkanDeviceSelector.ParseVulkanDevices("    [0] gpu    name=Vulkan0 desc=Radeon RX 7800 XT"));

    [Fact]
    public void ChooseDiscreteDevice_PicksTheFirstDiscreteGpuWhenVulkan0IsIntegrated()
    {
        var target = VulkanDeviceSelector.ChooseDiscreteDevice(VulkanDeviceSelector.ParseVulkanDevices(IntegratedFirst057));

        Assert.Equal(1, target?.Index);
        Assert.Equal("NVIDIA GeForce RTX 4060 Ti", target?.Description);
    }

    [Theory]
    [InlineData(DiscreteFirst024)]
    [InlineData(OnlyIgpu)]
    [InlineData(OnlyRtx)]
    [InlineData("")]
    public void ChooseDiscreteDevice_KeepsTheDefaultWhenVulkan0IsDiscreteOrNoDiscreteGpuExists(string diagnostics) =>
        Assert.Null(VulkanDeviceSelector.ChooseDiscreteDevice(VulkanDeviceSelector.ParseVulkanDevices(diagnostics)));

    [Fact]
    public void PhysicalIndexCandidates_TriesTheGgmlIndexFirstThenTheRest() =>
        Assert.Equal([2, 0, 1, 3, 4, 5, 6, 7], VulkanDeviceSelector.PhysicalIndexCandidates(2));

    [Fact]
    public async Task SelectAsync_ConfirmsTheGgmlIndexAndReturnsItWhenTheIgpuIsListedFirst()
    {
        var runner = new FakeDiagnostics(device => device switch
        {
            null => IntegratedFirst057,
            1 => OnlyRtx,
            _ => throw new InvalidOperationException("Unexpected probe.")
        });
        var logs = new List<string>();
        var sut = new VulkanDeviceSelector(runner.RunAsync, (_, message) => logs.Add(message), () => null);

        Assert.Equal(1, await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Equal([null, 1], runner.Calls);
        Assert.Contains(logs, message => message.Contains("discrete NVIDIA GeForce RTX 4060 Ti (--device 1)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelectAsync_KeepsTheDefaultWithoutFurtherProbesWhenVulkan0IsDiscrete()
    {
        var runner = new FakeDiagnostics(_ => DiscreteFirst024);
        var sut = new VulkanDeviceSelector(runner.RunAsync, (_, _) => { }, () => null);

        Assert.Null(await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Equal([null], runner.Calls);
    }

    [Fact]
    public async Task SelectAsync_SearchesThePhysicalIndexWhenGgmlSkippedADevice()
    {
        // Physical device 0 is a CPU rasterizer that ggml leaves out, so the RTX is ggml's Vulkan1 but physical 2.
        var runner = new FakeDiagnostics(device => device switch
        {
            null => IntegratedFirst057,
            0 => "    [0] gpu    name=Vulkan0 desc=llvmpipe (LLVM 19.1.7, 256 bits) mem=1/2 MiB id=?",
            1 => OnlyIgpu,
            2 => OnlyRtx,
            _ => InvalidIndex
        });
        var sut = new VulkanDeviceSelector(runner.RunAsync, (_, _) => { }, () => null);

        Assert.Equal(2, await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Equal([null, 1, 0, 2], runner.Calls);
    }

    [Fact]
    public async Task SelectAsync_StopsAtTheFirstInvalidIndexAndKeepsTheDefault()
    {
        var runner = new FakeDiagnostics(device => device switch
        {
            null => IntegratedFirst057,
            0 => OnlyIgpu,
            _ => InvalidIndex
        });
        var logs = new List<(PluginLogLevel Level, string Message)>();
        var sut = new VulkanDeviceSelector(runner.RunAsync, (level, message) => logs.Add((level, message)), () => null);

        Assert.Null(await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Equal([null, 1], runner.Calls);
        Assert.Contains(logs, entry => entry.Level == PluginLogLevel.Warning);
    }

    [Fact]
    public async Task SelectAsync_StopsWhenTheRuntimeIgnoresTheDeviceArgument()
    {
        var runner = new FakeDiagnostics(_ => IntegratedFirst057);
        var logs = new List<(PluginLogLevel Level, string Message)>();
        var sut = new VulkanDeviceSelector(runner.RunAsync, (level, message) => logs.Add((level, message)), () => null);

        Assert.Null(await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Equal([null, 1], runner.Calls);
        Assert.Contains(logs, entry => entry.Level == PluginLogLevel.Warning && entry.Message.Contains("keeps AMD Radeon(TM) Graphics", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelectAsync_CachesTheResultPerRuntime()
    {
        var runner = new FakeDiagnostics(device => device is null ? IntegratedFirst057 : OnlyRtx);
        var sut = new VulkanDeviceSelector(runner.RunAsync, (_, _) => { }, () => null);

        Assert.Equal(1, await sut.SelectAsync(@"C:\runtime\0.8.57\crispasr.exe", CancellationToken.None));
        Assert.Equal(1, await sut.SelectAsync(@"C:\runtime\0.8.57\crispasr.exe", CancellationToken.None));
        Assert.Equal(2, runner.Calls.Count);

        Assert.Equal(1, await sut.SelectAsync(@"C:\runtime\0.8.24\crispasr.exe", CancellationToken.None));
        Assert.Equal(4, runner.Calls.Count);
    }

    [Fact]
    public async Task SelectAsync_KeepsTheDefaultAndCachesItWhenDiagnosticsFail()
    {
        var runner = new FakeDiagnostics(_ => throw new TimeoutException("too slow"));
        var logs = new List<(PluginLogLevel Level, string Message)>();
        var sut = new VulkanDeviceSelector(runner.RunAsync, (level, message) => logs.Add((level, message)), () => null);

        Assert.Null(await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Null(await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Single(runner.Calls);
        Assert.Contains(logs, entry => entry.Level == PluginLogLevel.Warning && entry.Message.Contains("too slow", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelectAsync_PropagatesCancellationWithoutCaching()
    {
        using var canceled = new CancellationTokenSource();
        var runner = new FakeDiagnostics(_ =>
        {
            canceled.Cancel();
            canceled.Token.ThrowIfCancellationRequested();
            return string.Empty;
        });
        var sut = new VulkanDeviceSelector(runner.RunAsync, (_, _) => { }, () => null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.SelectAsync(@"C:\runtime\crispasr.exe", canceled.Token));

        var retry = new FakeDiagnostics(device => device is null ? IntegratedFirst057 : OnlyRtx);
        var second = new VulkanDeviceSelector(retry.RunAsync, (_, _) => { }, () => null);
        Assert.Equal(1, await second.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
    }

    [Fact]
    public async Task SelectAsync_RespectsAUserSetVisibleDevicesVariable()
    {
        var runner = new FakeDiagnostics(_ => IntegratedFirst057);
        var sut = new VulkanDeviceSelector(runner.RunAsync, (_, _) => { }, () => "0");

        Assert.Null(await sut.SelectAsync(@"C:\runtime\crispasr.exe", CancellationToken.None));
        Assert.Empty(runner.Calls);
    }

    [WindowsFact]
    public void BuildStartInfo_PassesTheVulkanDeviceOnlyToTheVulkanBackend()
    {
        var paths = new CohereModelPaths(@"C:\models\cohere-2.gguf", @"C:\models\vad.bin", @"C:\models\lid.gguf", @"C:\models\cache");
        CrispAsrServerConfiguration Configuration(string modelId, CrispAsrBackend backend) =>
            new(modelId, @"C:\runtime\crispasr.exe", paths, backend, 4);

        Assert.Contains(
            " --gpu-backend vulkan --device 1\"",
            CrispAsrServer.BuildStartInfo(Configuration(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Vulkan), 43126, "key", 1).Arguments);
        Assert.Contains(
            " --gpu-backend vulkan --device 2\"",
            CrispAsrServer.BuildStartInfo(Configuration(CohereModelCatalog.Q5ModelId, CrispAsrBackend.Vulkan), 43126, "key", 2).Arguments);
        Assert.EndsWith(
            " --gpu-backend vulkan\"",
            CrispAsrServer.BuildStartInfo(Configuration(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Vulkan), 43126, "key", null).Arguments);
        Assert.DoesNotContain(
            "--device",
            CrispAsrServer.BuildStartInfo(Configuration(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cuda), 43126, "key", 1).Arguments);
        Assert.DoesNotContain(
            "--device",
            CrispAsrServer.BuildStartInfo(Configuration(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cpu), 43126, "key", 1).Arguments);
    }

    [WindowsFact]
    public void BuildDiagnosticsStartInfo_RunsTheRuntimeThroughTheCommandProcess()
    {
        var plain = CrispAsrServer.BuildDiagnosticsStartInfo(@"C:\runtime\crispasr.exe", null);
        var withDevice = CrispAsrServer.BuildDiagnosticsStartInfo(@"C:\runtime\crispasr.exe", 3);

        Assert.Equal(Path.Join(Environment.SystemDirectory, "cmd.exe"), plain.FileName);
        Assert.Equal(
            CrispAsrServer.GateLaunchCommand("\"%TYPEWHISPER_CRISPASR_EXECUTABLE%\" --diagnostics"),
            plain.Arguments);
        Assert.Equal(
            "/d /s /v:off /c \"set /p TYPEWHISPER_CRISPASR_START= >nul && \"%TYPEWHISPER_CRISPASR_EXECUTABLE%\" --device 3 --diagnostics\"",
            withDevice.Arguments);
        Assert.Equal(@"C:\runtime\crispasr.exe", plain.Environment["TYPEWHISPER_CRISPASR_EXECUTABLE"]);
        Assert.Equal(@"C:\runtime", plain.WorkingDirectory);
        Assert.True(plain.CreateNoWindow);
    }

    private sealed class FakeDiagnostics(Func<int?, string> respond)
    {
        public List<int?> Calls { get; } = [];

        public Task<string> RunAsync(string executablePath, int? device, CancellationToken cancellationToken)
        {
            Calls.Add(device);
            return Task.FromResult(respond(device));
        }
    }
}
