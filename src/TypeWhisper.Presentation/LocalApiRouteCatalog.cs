namespace TypeWhisper.Presentation;

/// <summary>One supported HTTP method and URL path.</summary>
/// <param name="Method">Uppercase HTTP method.</param>
/// <param name="Path">Case-sensitive absolute URL path; a trailing <c>{id}</c> stands for one non-empty path segment.</param>
public sealed record LocalApiRoute(string Method, string Path);

/// <summary>The shared macOS API contract and additional Windows discovery/documentation routes.</summary>
public static class LocalApiRouteCatalog
{
    /// <summary>The 34 method/path pairs shared with the macOS API.</summary>
    public static IReadOnlyList<LocalApiRoute> MacRoutes { get; } = Array.AsReadOnly<LocalApiRoute>([
        new("POST", "/v1/transcribe"), new("POST", "/v1/transcribe/local-file"),
        new("GET", "/v1/status"), new("GET", "/v1/models"),
        new("POST", "/v1/models/load"), new("POST", "/v1/models/unload"), new("DELETE", "/v1/models"),
        new("GET", "/v1/history"), new("DELETE", "/v1/history"),
        new("GET", "/v1/rules"), new("PUT", "/v1/rules/toggle"),
        new("GET", "/v1/profiles"), new("PUT", "/v1/profiles/toggle"),
        new("POST", "/v1/dictation/start"), new("POST", "/v1/dictation/stop"),
        new("GET", "/v1/dictation/status"), new("GET", "/v1/dictation/transcription"),
        new("GET", "/v1/workflows"), new("DELETE", "/v1/workflows/{id}"),
        new("PUT", "/v1/browser/context"),
        new("POST", "/v1/recorder/start"), new("POST", "/v1/recorder/stop"),
        new("GET", "/v1/recorder/status"), new("GET", "/v1/recorder/session"),
        new("GET", "/v1/dictionary/terms"), new("PUT", "/v1/dictionary/terms"), new("DELETE", "/v1/dictionary/terms"),
        new("GET", "/v1/dictionary/corrections"), new("PUT", "/v1/dictionary/corrections"), new("DELETE", "/v1/dictionary/corrections"),
        new("GET", "/v1/settings/export"), new("POST", "/v1/settings/import"),
        new("GET", "/v1/settings/audio"), new("PATCH", "/v1/settings/audio")
    ]);

    /// <summary>All concrete routes, including capabilities and both documentation URL spellings.</summary>
    public static IReadOnlyList<LocalApiRoute> Routes { get; } = Array.AsReadOnly<LocalApiRoute>([
        .. MacRoutes, new("GET", "/v1/capabilities"), new("GET", "/docs"), new("GET", "/docs/")
    ]);

    /// <summary>Checks a method and request path; OPTIONS preflight is handled by the transport.</summary>
    public static bool Contains(string method, string path) => Routes.Any(route => route.Method == method && Matches(route.Path, path));

    /// <summary>Checks whether any method is registered for a request path.</summary>
    public static bool ContainsPath(string path) => Routes.Any(route => Matches(route.Path, path));

    /// <summary>Returns the decoded ID of a <c>/v1/workflows/{id}</c> request path, or null for every other path.</summary>
    public static string? WorkflowId(string path) =>
        Matches("/v1/workflows/{id}", path) ? Uri.UnescapeDataString(path["/v1/workflows/".Length..]) : null;

    private static bool Matches(string route, string path)
    {
        if (!route.EndsWith("{id}", StringComparison.Ordinal)) return route == path;
        var prefix = route[..^"{id}".Length];
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.Ordinal)
            && !path.AsSpan(prefix.Length).Contains('/');
    }
}
