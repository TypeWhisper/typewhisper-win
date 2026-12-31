namespace TypeWhisper.WinUI;

// Display data for installed and catalog plugins, not an SDK contract.
public sealed record Plugin(string Id, string Title, string Description, string IconKind,
    string Categories, string Permissions, string Version, string MinimumHostVersion)
{
    /// <summary>The name the plugin gives itself, which a search finds as well as the translated title.</summary>
    public string OwnName { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public bool RuntimeCanToggle { get; init; }
    public string Status { get; init; } = "";
    /// <summary>Whether it is on but does not work, because something failed or is still to be set up.</summary>
    public bool NeedsAttention { get; init; }
    public string? Author { get; init; }
    public bool IsLocal { get; init; }
    /// <summary>Why machine policy refuses this package as a whole, or null.</summary>
    public string? Refusal { get; init; }
    /// <summary>What it is for, one of the purposes of <see cref="PluginTexts"/> each.</summary>
    internal IReadOnlyList<string> Purposes { get; init; } = [];
    /// <summary>Where the package processes content, as its manifest declares it.</summary>
    public TypeWhisper.Core.Models.ContentLocality Locality { get; init; }

    /// <summary>Whether a search finds the plugin by one of its names or by what it does.</summary>
    internal bool Matches(string query) =>
        new[] { Title, OwnName, Description }.Any(text => text.Contains(query, StringComparison.CurrentCultureIgnoreCase));
}
