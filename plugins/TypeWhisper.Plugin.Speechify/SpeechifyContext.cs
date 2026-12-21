using System.Runtime.CompilerServices;
using System.Text.Json;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Speechify;

/// <summary>
/// What <c>input.context</c> tells Speechify about a dictation: the dictionary terms and, when the user allowed it, the
/// app, the kind of field and the text around the cursor, so Homer can match capitalization and format.
/// </summary>
internal static class SpeechifyContext
{
    /// <summary><c>dictionary</c> takes up to 200 terms; more end the dictation.</summary>
    internal const int MaximumTermCount = 200;
    internal const int MaximumTermLength = 100;
    /// <summary><c>before_cursor</c> and <c>after_cursor</c> take up to 2,000 characters each.</summary>
    internal const int MaximumCursorTextLength = 2_000;
    /// <summary><c>app_name</c> takes up to 200 characters.</summary>
    internal const int MaximumAppNameLength = 200;

    internal static readonly DictionaryTermsBudget TermsBudget = new(MaxTerms: MaximumTermCount, MaxCharsPerTerm: MaximumTermLength);

    /// <summary>The dictionary terms in <paramref name="prompt"/> that Speechify takes.</summary>
    internal static IReadOnlyList<string> Terms(string? prompt) =>
        PluginDictionaryTerms.Clip(PluginDictionaryTerms.ParsePrompt(prompt, [',', ';', '\n', '\r']).Where(term => !term.Any(char.IsControl)), TermsBudget);

    /// <summary>The <c>input.context</c> message, or null when there is nothing to send.</summary>
    internal static string? Message(IReadOnlyList<string> terms, SpeechifyField? field)
    {
        var context = new Dictionary<string, object>();
        if (terms.Count > 0) context["dictionary"] = terms.Take(MaximumTermCount).ToArray();
        if (field is not null)
        {
            var appName = (field.AppName ?? field.ProcessName)?.Trim();
            if (!string.IsNullOrEmpty(appName)) context["app_name"] = appName.Length > MaximumAppNameLength ? appName[..MaximumAppNameLength] : appName;
            if (FieldType(field) is { } fieldType) context["field_type"] = fieldType;
            if (Clip(field.Before, fromEnd: true) is { Length: > 0 } before) context["before_cursor"] = before;
            if (Clip(field.After, fromEnd: false) is { Length: > 0 } after) context["after_cursor"] = after;
        }
        return context.Count == 0 ? null : JsonSerializer.Serialize(new Dictionary<string, object> { ["type"] = "input.context", ["context"] = context });
    }

    /// <summary>The text nearest the cursor, within Speechify's limit, without cutting a surrogate pair.</summary>
    private static string Clip(string text, bool fromEnd)
    {
        if (text.Length <= MaximumCursorTextLength) return text;
        if (fromEnd)
        {
            var start = text.Length - MaximumCursorTextLength;
            return text[(char.IsLowSurrogate(text[start]) ? start + 1 : start)..];
        }
        var end = MaximumCursorTextLength;
        return text[..(char.IsHighSurrogate(text[end - 1]) ? end - 1 : end)];
    }

    private static readonly HashSet<string> EmailApps = new(StringComparer.OrdinalIgnoreCase)
    { "outlook", "olk", "thunderbird", "mailbird", "MailClient", "Mailspring", "Spark", "betterbird" };
    private static readonly HashSet<string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    { "slack", "Discord", "Telegram", "WhatsApp", "WhatsApp.Root", "ms-teams", "Teams", "Signal", "Element", "Zoom", "Messenger", "Beeper" };
    private static readonly HashSet<string> CodeApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code", "Code - Insiders", "Cursor", "Windsurf", "Zed", "devenv", "sublime_text", "notepad++", "WindowsTerminal", "powershell",
        "pwsh", "cmd", "wezterm-gui", "alacritty", "idea64", "rider64", "pycharm64", "webstorm64", "clion64", "goland64", "phpstorm64",
        "rubymine64", "datagrip64", "rustrover64", "studio64"
    };
    private static readonly HashSet<string> DocumentApps = new(StringComparer.OrdinalIgnoreCase)
    { "WINWORD", "Notepad", "wordpad", "ONENOTE", "Obsidian", "Notion", "soffice.bin", "swriter", "Typora", "Scrivener", "Joplin", "Logseq" };

    /// <summary>
    /// The field type Speechify takes for the field and its app: <c>search</c>, <c>email</c>, <c>chat</c>, <c>code</c> or
    /// <c>document</c>; null when unknown, such as in a browser.
    /// </summary>
    internal static string? FieldType(SpeechifyField field)
    {
        if (field.IsSearchField) return "search";
        var process = field.ProcessName;
        if (string.IsNullOrEmpty(process)) return null;
        if (EmailApps.Contains(process)) return "email";
        if (ChatApps.Contains(process)) return "chat";
        if (CodeApps.Contains(process)) return "code";
        if (DocumentApps.Contains(process)) return "document";
        return null;
    }

    /// <summary>
    /// Reads the field through the host's reader of the current dictation, or null when the host offers none. Hosts before
    /// 1.4.0 lack the reader's types, so only methods that run once the host has them name those types, and a missing
    /// member counts as no reader.
    /// </summary>
    internal static Func<CancellationToken, Task<SpeechifyField?>>? HostFieldReader()
    {
        try { return ReadHostFieldReader(); }
        catch (Exception ex) when (ex is MissingMemberException or TypeLoadException) { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Func<CancellationToken, Task<SpeechifyField?>>? ReadHostFieldReader() =>
        TranscriptionRequestContext.DictationField is { } reader ? ct => ReadAsync(reader, ct) : null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<SpeechifyField?> ReadAsync(IDictationFieldReader reader, CancellationToken ct) =>
        await reader.ReadAsync(MaximumCursorTextLength, ct).ConfigureAwait(false) is { } field
            ? new(field.AppName, field.ProcessName, field.IsSearchField, field.TextBeforeCursor, field.TextAfterCursor)
            : null;
}

/// <summary>The field a dictation goes into, as the host read it.</summary>
/// <param name="AppName">The app's display name.</param>
/// <param name="ProcessName">The app's process name without ".exe".</param>
/// <param name="IsSearchField">Whether the field is a search field.</param>
/// <param name="Before">Text before the cursor.</param>
/// <param name="After">Text after the cursor.</param>
internal sealed record SpeechifyField(string? AppName, string? ProcessName, bool IsSearchField, string Before, string After);
