using System.Text;

namespace TypeWhisper.Presentation;

/// <summary>A bounded navigation request; files are queued for explicit processing, never automatically transcribed.</summary>
public sealed record ApplicationActivationRequest(string? Route, IReadOnlyList<string> Files, string? Error, bool ShowWindow)
{
    /// <summary>Opaque authorization callback; never include its query in diagnostics.</summary>
    public Uri? AccountCallback { get; init; }
    /// <summary>The settings page requested with --page, as the category the settings window shows.</summary>
    public string? SettingsCategory { get; init; }
    /// <summary>The row the page scrolls to, given as --page &lt;page&gt;/&lt;row key&gt; with a settings search key.</summary>
    public string? SettingsRowKey { get; init; }
    /// <summary>The History entry to open, given as --history &lt;entry id&gt;.</summary>
    public string? HistoryRecordId { get; init; }
    /// <summary>Opened by Windows sharing; the shared files follow in their own request once startup has finished.</summary>
    public bool AwaitsSharedFiles { get; init; }
    /// <summary>Only opens a window or a settings page: no files, shared files, account callback or error to handle.</summary>
    public bool OnlyNavigates => ShowWindow && Files.Count == 0 && !AwaitsSharedFiles && AccountCallback is null && Error is null;
    /// <summary>Redacts authorization callback data from diagnostic output.</summary>
    public override string ToString() => $"Activation: {Route ?? "default"}; account callback: {AccountCallback is not null}";
    /// <summary>Maximum files in one activation.</summary>
    public const int MaximumFiles = 20;
    private static readonly string[] Routes = ["--account", "--sync-backup", "--dashboard", "--statistics", "--history", "--dictionary", "--snippets", "--files", "--setup", "--compare-selects", "--settings"];
    // Page names stay English and stable; the categories are the settings window's own.
    private static readonly Dictionary<string, string> SettingsPages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["start"] = "Start", ["more"] = "More", ["memory"] = "Memory", ["home"] = "Home", ["general"] = "General", ["appearance"] = "Appearance", ["dictation"] = "Dictation", ["audio"] = "Audio",
        ["recovery"] = "Files & recovery", ["shortcuts"] = "Shortcuts", ["file-transcription"] = "File transcription", ["watch-folder"] = "Watch folder",
        ["recorder"] = "Recorder", ["history"] = "Privacy", ["statistics"] = "Statistics", ["dictionary"] = "Dictionary",
        ["snippets"] = "Snippets", ["workflows"] = "Workflows", ["models"] = "Models", ["premium"] = "Premium", ["plugins"] = "Integrations",
        ["sync-backup"] = "Sync & backup", ["advanced"] = "Advanced", ["about"] = "Account & about"
    };

    /// <summary>Maps a --page name to a settings category; "plugin:&lt;id&gt;" opens that plugin's page.</summary>
    public static string? SettingsCategoryFor(string page)
    {
        if (SettingsPages.TryGetValue(page, out var category)) return category;
        const string plugin = "plugin:";
        if (!page.StartsWith(plugin, StringComparison.OrdinalIgnoreCase)) return null;
        var id = page[plugin.Length..];
        return id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? plugin + id : null;
    }

    /// <summary>Parses already separated arguments, excluding the executable name.</summary>
    public static ApplicationActivationRequest Parse(IEnumerable<string> arguments, bool startup = false)
    {
        var args = arguments.Take(128).ToArray();
        if (args.Any(value => value.StartsWith("typewhisper:", StringComparison.OrdinalIgnoreCase)))
            return args.Length == 1 && Uri.TryCreate(args[0], UriKind.Absolute, out var callback) && PremiumAccountClient.IsCallback(callback)
                ? new(null, [], null, true) { AccountCallback = callback } : Failure(Loc.T("Invalid account callback."));
        if (args.Length >= 128 || args.Sum(value => (long)value.Length) > 32767) return Failure(Loc.T("Too many activation arguments."));
        string? route = null;
        string? category = null;
        string? rowKey = null;
        string? historyId = null;
        var paths = new List<string>();
        bool minimized = startup;
        for (int i = 0; i < args.Length; i++)
        {
            var value = args[i];
            if (value.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) { minimized = true; continue; }
            if (Routes.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                var next = value.ToLowerInvariant();
                if (route is not null && route != next) return Failure(Loc.T("Choose one navigation destination per activation."));
                route = next;
                // "--history <entry id>" opens History on that entry. Restored entries use "backup:<fingerprint>".
                if (next == "--history" && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    var id = args[++i];
                    if (id.Length is 0 or > 128 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':'))
                        return Failure(Loc.T("Unknown activation argument: {0}", id));
                    historyId = id;
                }
                continue;
            }
            if (value.Equals("--page", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) return Failure(Loc.T("Provide a page name after --page."));
                if (category is not null || route is not null && route != "--settings") return Failure(Loc.T("Choose one navigation destination per activation."));
                // "advanced/ManagedPolicy" opens Advanced and scrolls to the row with that settings search key.
                var page = args[++i];
                var slash = page.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase) ? -1 : page.IndexOf('/');
                if (slash >= 0)
                {
                    rowKey = page[(slash + 1)..];
                    page = page[..slash];
                    if (rowKey.Length is 0 or > 64 || !rowKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return Failure(Loc.T("Unknown settings page: {0}", args[i]));
                }
                category = SettingsCategoryFor(page);
                if (category is null) return Failure(Loc.T("Unknown settings page: {0}", args[i]));
                route = "--settings"; continue;
            }
            if (value.Equals("--transcribe-file", StringComparison.OrdinalIgnoreCase))
            {
                int before = paths.Count;
                while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    var path = args[++i];
                    if (!AbsoluteWindowsPath(path) || path.Length > 32767 || path.IndexOfAny(['\0', '"', '*', '?']) >= 0)
                        return Failure(Loc.T("File activation requires absolute Windows file paths."));
                    paths.Add(path);
                    if (paths.Count > MaximumFiles) return Failure(Loc.T("Add at most 20 files per activation."));
                }
                if (paths.Count == before) return Failure(Loc.T("Provide a file path after --transcribe-file."));
                continue;
            }
            // Existing visual-test flags are not navigation destinations.
            if (value == "--settings-small") continue;
            // 1.0 startup shortcuts were created by Velopack, which prefixes their arguments with -a.
            if (value == "-a") continue;
            return Failure(Loc.T("Unknown activation argument: {0}", value));
        }
        if (paths.Count > 0 && route is not null && route != "--files") return Failure(Loc.T("File activation cannot be combined with another destination."));
        return new(paths.Count > 0 ? "--files" : route, Array.AsReadOnly(paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()), null,
            paths.Count > 0 || route is not null || !minimized) { SettingsCategory = paths.Count > 0 ? null : category, SettingsRowKey = paths.Count > 0 ? null : rowKey,
            HistoryRecordId = paths.Count > 0 ? null : historyId };
    }

    private static bool AbsoluteWindowsPath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
        || path.StartsWith("\\\\", StringComparison.Ordinal) && path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length >= 3;
    private static ApplicationActivationRequest Failure(string error) => new(null, [], error, true);

    /// <summary>Tokenizes Windows command lines using the backslash-before-quote rules; the first token is the executable.</summary>
    public static ApplicationActivationRequest ParseCommandLine(string commandLine, bool startup = false)
    {
        if (commandLine.Length > 32767) return Failure(Loc.T("The activation command line is too long."));
        return Parse(TokenizeCommandLine(commandLine).Skip(1), startup);
    }

    /// <summary>Accepts native activation arguments with or without this host's executable token.</summary>
    public static ApplicationActivationRequest ParseLaunchArguments(string arguments, string? executable, bool startup = false)
    {
        if (arguments.Length > 32767) return Failure(Loc.T("The activation command line is too long."));
        var tokens = TokenizeCommandLine(arguments);
        // App SDK's unpackaged fallback includes the executable; native packaged arguments do not.
        var includesExecutable = tokens.Count > 0 && !string.IsNullOrEmpty(executable) &&
            (string.Equals(tokens[0], executable, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(tokens[0], executable.Split(['\\', '/'])[^1], StringComparison.OrdinalIgnoreCase));
        return Parse(includesExecutable ? tokens.Skip(1) : tokens, startup);
    }

    private static List<string> TokenizeCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < commandLine.Length)
        {
            while (i < commandLine.Length && char.IsWhiteSpace(commandLine[i])) i++;
            if (i == commandLine.Length) break;
            var value = new StringBuilder(); bool quoted = false;
            while (i < commandLine.Length && (quoted || !char.IsWhiteSpace(commandLine[i])))
            {
                int slashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { slashes++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    value.Append('\\', slashes / 2);
                    if (slashes % 2 != 0) { value.Append('"'); i++; }
                    else if (quoted && i + 1 < commandLine.Length && commandLine[i + 1] == '"') { value.Append('"'); i += 2; }
                    else { quoted = !quoted; i++; }
                }
                else
                {
                    value.Append('\\', slashes);
                    if (i < commandLine.Length && (quoted || !char.IsWhiteSpace(commandLine[i]))) value.Append(commandLine[i++]);
                }
            }
            tokens.Add(value.ToString());
        }
        return tokens;
    }
}

/// <summary>Thread-safe bounded admission while the primary window is initializing.</summary>
public sealed class ActivationInbox
{
    private readonly Queue<ApplicationActivationRequest> _requests = new();
    private bool _closed;
    private bool _overflow;
    /// <summary>Admits at most eight pending activations; overflow becomes a visible error on drain.</summary>
    public void Add(ApplicationActivationRequest request) => TryAdd(request);
    /// <summary>Reports whether a request was admitted, so external senders are not acknowledged after rejection.</summary>
    public bool TryAdd(ApplicationActivationRequest request)
    {
        lock (_requests)
        {
            if (_closed) return false;
            if (_requests.Count >= 8) { _overflow = true; return false; }
            _requests.Enqueue(request);
            return true;
        }
    }
    /// <summary>Removes pending requests without executing them.</summary>
    public IReadOnlyList<ApplicationActivationRequest> Drain()
    {
        lock (_requests)
        {
            var result = _requests.ToList(); _requests.Clear();
            if (_overflow) result.Add(new(null, [], Loc.T("Some activation requests were rejected because startup was busy. Retry those files."), true));
            _overflow = false; return result;
        }
    }
    /// <summary>Consumes each pending request once; one handler failure cannot discard subsequent requests.</summary>
    public void Dispatch(Action<ApplicationActivationRequest> handle, Action<Exception> reportError) => Run(Drain(), handle, reportError);
    /// <summary>
    /// For use before startup has finished: consumes the pending requests that only navigate, up to the first one that
    /// needs the initialized session, so requests keep their order. Dispatch reports an overflow later.
    /// </summary>
    public void DispatchNavigation(Action<ApplicationActivationRequest> handle, Action<Exception> reportError)
    {
        var navigation = new List<ApplicationActivationRequest>();
        lock (_requests)
            while (_requests.TryPeek(out var request) && request.OnlyNavigates) navigation.Add(_requests.Dequeue());
        Run(navigation, handle, reportError);
    }
    private static void Run(IReadOnlyList<ApplicationActivationRequest> requests, Action<ApplicationActivationRequest> handle, Action<Exception> reportError)
    {
        var errors = new List<Exception>();
        foreach (var request in requests)
        {
            try { handle(request); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                errors.Add(ex);
            }
        }
        // Report after navigation so a successful later route cannot immediately overwrite the error.
        foreach (var error in errors)
        {
            try { reportError(error); }
            catch (Exception reportingError) when (reportingError is not OutOfMemoryException)
            { System.Diagnostics.Trace.TraceError("Activation error reporting failed: {0}", reportingError); }
        }
    }
    /// <summary>Rejects subsequent requests and discards pending work when shutting down.</summary>
    public void Close() { lock (_requests) { _closed = true; _requests.Clear(); _overflow = false; } }
}
