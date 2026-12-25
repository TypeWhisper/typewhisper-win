using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

// Loading a package executes trusted local code, not a sandbox. Call only after
// explicit user enablement. Manifest inspection never executes assemblies.
public sealed class PortablePluginPackage : IAsyncDisposable
{
    // Null for a built-in plugin, whose code is part of the host and stays loaded.
    private readonly PackageContext? _context;
    private bool _disposed;
    private bool _activated;
    // The services the plugin was activated with; released with the package so the host drops the plugin's handlers.
    private RuntimePluginHostServices? _services;
    public ITypeWhisperPlugin Plugin { get; }
    /// <summary>Whether the plugin's code is part of the host rather than a package directory.</summary>
    public bool IsBuiltIn => _context is null;
    private PortablePluginPackage(PackageContext? context, ITypeWhisperPlugin plugin)
    { _context = context; Plugin = plugin; }

    // A plugin the host created itself. Releasing it deactivates it but neither disposes it nor unloads its code, so
    // the same instance can be activated again.
    internal static async Task<PortablePluginPackage> ActivateBuiltInAsync(ITypeWhisperPlugin plugin, IPluginHostServices services, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await plugin.ActivateAsync(services, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            try { await plugin.DeactivateAsync(); } catch { /* Preserve the activation error. */ }
            throw;
        }
        return new(null, plugin) { _activated = true };
    }

    public static PluginManifest ReadManifest(string directory)
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(directory, "manifest.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("Missing plugin manifest.");
        if (!Regex.IsMatch(manifest.Id ?? "", @"^[a-z0-9]+(?:[.-][a-z0-9]+)+$", RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.PluginClass) ||
            !Version.TryParse(manifest.Version, out _) ||
            string.IsNullOrWhiteSpace(manifest.AssemblyName) || manifest.AssemblyName.IndexOfAny(['/', '\\', ':']) >= 0 ||
            !manifest.AssemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid portable plugin manifest.");
        return manifest;
    }

    public static async Task<PortablePluginPackage> LoadAsync(string directory, IPluginHostServices services, Version hostVersion, CancellationToken ct = default)
        => await OpenAsync(directory, null, services, hostVersion, activate: true, ct);

    // For a manifest the caller has just read from the same package directory, which is never changed once installed.
    internal static async Task<PortablePluginPackage> LoadAsync(string directory, PluginManifest manifest, IPluginHostServices services, Version hostVersion, CancellationToken ct = default)
        => await OpenAsync(directory, manifest, services, hostVersion, activate: true, ct);

    public static async Task RunInstallationHookAsync(string directory, IPluginHostServices services, Version hostVersion,
        string? previousVersion, bool uninstall, CancellationToken ct, IProgress<PluginInstallationProgress>? progress = null)
    {
        await using var package = await OpenAsync(directory, null, services, hostVersion, activate: false, ct);
        if (package.Plugin is not IPluginInstallationLifecycle lifecycle) return;
        using var hookServices = PackageServices(directory, services);
        var context = new PluginInstallationContext(hookServices, previousVersion, progress);
        if (uninstall) await lifecycle.OnUninstallAsync(context, ct);
        else await lifecycle.OnInstallAsync(context, ct);
    }

    private static async Task<PortablePluginPackage> OpenAsync(string directory, PluginManifest? inspected, IPluginHostServices services, Version hostVersion, bool activate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manifest = inspected ?? ReadManifest(directory);
        if (manifest.MinHostVersion is not null &&
            (!Version.TryParse(manifest.MinHostVersion, out var minimum) || minimum > hostVersion))
            throw new InvalidDataException("The plugin requires a newer host.");
        var path = Path.GetFullPath(Path.Combine(directory, manifest.AssemblyName));
        var context = new PackageContext(path);
        ITypeWhisperPlugin? plugin = null;
        RuntimePluginHostServices? activationServices = null;
        try
        {
            var assembly = context.LoadFromAssemblyPath(path);
            if (assembly.GetReferencedAssemblies().Any(a => a.Name is "PresentationFramework" or "PresentationCore" or "WindowsBase"))
                throw new NotSupportedException("This host requires a portable plugin, not a WPF settings assembly.");
            var type = assembly.GetType(manifest.PluginClass, true)!;
            if (!typeof(ITypeWhisperPlugin).IsAssignableFrom(type) || type.IsAbstract)
                throw new InvalidDataException("The entry point does not implement the portable plugin contract.");
            ct.ThrowIfCancellationRequested();
            plugin = (ITypeWhisperPlugin)Activator.CreateInstance(type)!;
            if (plugin.PluginId != manifest.Id || plugin.PluginVersion != manifest.Version)
                throw new InvalidDataException("Plugin identity does not match its manifest.");
            if (activate) await plugin.ActivateAsync(activationServices = PackageServices(directory, services), ct);
            ct.ThrowIfCancellationRequested();
            return new(context, plugin) { _activated = activate, _services = activationServices };
        }
        catch
        {
            if (plugin is not null)
            {
                if (activate) try { await plugin.DeactivateAsync(); } catch { /* Preserve the activation error. */ }
                try { plugin.Dispose(); } catch { /* Preserve the activation error. */ }
            }
            activationServices?.Dispose();
            context.Unload();
            throw;
        }
    }

    private static RuntimePluginHostServices PackageServices(string directory, IPluginHostServices services)
    {
        IPluginLocalization? hostLocalization = null;
        try { hostLocalization = services.Localization; }
        catch (NotSupportedException) { }
        return new RuntimePluginHostServices(services, () => { }, new PackagePluginLocalization(directory,
            hostLocalization is null ? null : () => hostLocalization.CurrentLanguage));
    }

    // Owner must drain all plugin requests before disposal.
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_activated) await Plugin.DeactivateAsync(); }
        finally
        {
            _services?.Dispose();
            if (_context is not null) { try { Plugin.Dispose(); } finally { _context.Unload(); } }
        }
    }

    /// <summary>
    /// Assemblies a package uses from the host when the host has them. Windows COM caches NAudio coclasses
    /// process-wide, so a private second copy can make an RCW fail a cast to the identically named type in another
    /// context. The Windows Runtime projection keeps process-wide state too: in a second copy,
    /// <c>ApplicationData.Current</c> fails with "Attempt to update previously set global instance".
    /// </summary>
    internal static bool IsSharedWithHost(string? assemblyName) => assemblyName is
        "NAudio" or "NAudio.Core" or "NAudio.Wasapi" or "NAudio.WinMM" or "NAudio.Asio" or "NAudio.Midi"
        or "WinRT.Runtime" or "Microsoft.Windows.SDK.NET";

    private sealed class PackageContext(string mainAssembly) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(mainAssembly);
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(ITypeWhisperPlugin).Assembly.GetName().Name)
                return typeof(ITypeWhisperPlugin).Assembly;
            if (IsSharedWithHost(name.Name))
            {
                try { return Default.LoadFromAssemblyName(name); }
                // Hosts without the assembly, or with an older version than the package needs, keep package-owned resolution.
                catch (Exception exception) when (exception is FileNotFoundException or FileLoadException) { }
            }
            // Dependencies must not silently pull the legacy UI framework into WinUI.
            if (name.Name is "PresentationFramework" or "PresentationCore" or "WindowsBase")
                throw new NotSupportedException("WPF dependencies are not supported by the portable host.");
            var path = _resolver.ResolveAssemblyToPath(name);
            return path is null ? null : LoadFromAssemblyPath(path);
        }
        protected override IntPtr LoadUnmanagedDll(string name)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(name);
            if (path is null) return IntPtr.Zero;
            try { return LoadUnmanagedDllFromPath(path); }
            // NativeLibrary.TryLoad with a full path asks here first and passes an exception on instead of returning
            // false. Whisper.net then never got from its Vulkan files to the CPU ones. .NET reports the failure itself,
            // but not that policy blocks the file, which the user has to read.
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException
                && Path.IsPathFullyQualified(name) && AppControlBlock.Find(ex) is null) { return IntPtr.Zero; }
        }
    }
}
