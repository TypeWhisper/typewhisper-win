using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.WinUI;

/// <summary>Installs plugins away from the thread that draws the window.</summary>
internal static class PluginInstallation
{
    /// <summary>
    /// Downloads, checks and unpacks a plugin in the background. The store reports after every block it reads, which
    /// would keep the window busy for as long as a large download takes, so only a new percentage gets through.
    /// </summary>
    /// <param name="progress">Told on the thread that calls this.</param>
    /// <returns>Whether a restart is needed.</returns>
    internal static Task<bool> InstallInBackgroundAsync(this PortablePluginStore store, PortableCatalogEntry entry,
        IProgress<PluginInstallationProgress> progress, CancellationToken ct)
    {
        var steps = new Steps(new Progress<PluginInstallationProgress>(progress.Report));
        return Task.Run(() => store.InstallAsync(entry, steps, ct), ct);
    }

    /// <summary>Passes a report on when it says something new.</summary>
    internal sealed class Steps(IProgress<PluginInstallationProgress> inner) : IProgress<PluginInstallationProgress>
    {
        private (string Message, int Percent)? _last;

        public void Report(PluginInstallationProgress value)
        {
            var step = (value.Message, value.Fraction is { } part ? (int)(Math.Clamp(part, 0, 1) * 100) : -1);
            if (_last == step) return;
            _last = step;
            inner.Report(value);
        }
    }
}
