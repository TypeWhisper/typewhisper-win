namespace TypeWhisper.PluginSDK;

/// <summary>A bounded text setting rendered by the host without a framework-specific plugin view.</summary>
public sealed record PluginTextSetting(string Id, string Title, string Description, string Value, int MaxLength = 32768)
{
    /// <summary>Logical section used by the host to place related settings together.</summary>
    public PluginSettingsSection Section { get; init; } = PluginSettingsSection.General;
    /// <summary>Choice changes are committed immediately; text fields always require explicit saving.</summary>
    public bool SaveChoiceOnChange { get; init; }
    /// <summary>Gets whether the host should allow multiple lines. Defaults to a single-line field.</summary>
    public bool IsMultiline { get; init; }
    /// <summary>Optional allowed values rendered as a selection instead of free text.</summary>
    public IReadOnlyList<PluginSettingChoice> Choices { get; init; } = [];
    /// <summary>Optional suggestions for free text. Values outside this list remain valid.</summary>
    public IReadOnlyList<string> Suggestions { get; init; } = [];
    /// <summary>
    /// Optional display condition evaluated against current editor values, including unsaved edits. Since plugin API 1.3.1 a
    /// setting is also hidden while the setting its condition reads is hidden.
    /// </summary>
    public PluginSettingCondition? VisibleWhen { get; init; }
    /// <summary>
    /// What the setting holds, so the host can offer a matching picker beside a single-line field; the value stays
    /// editable text. Fields with choices or suggestions ignore it. Plugin API 1.1.7.
    /// </summary>
    public PluginTextSettingKind Kind { get; init; }
    /// <summary>Optional hint shown while the field is empty, for example what an empty value means. Plugin API 1.1.7.</summary>
    public string? Placeholder { get; init; }
}

/// <summary>What a text setting holds.</summary>
public enum PluginTextSettingKind
{
    /// <summary>Plain text.</summary>
    Text,
    /// <summary>The full path of a folder. The host offers its folder picker beside the field.</summary>
    Folder,
    /// <summary>
    /// A secret such as a second API key. The host shows a masked field that starts empty and never displays
    /// <see cref="PluginTextSetting.Value"/>, so the plugin returns an empty value and keeps the secret in the host's secret
    /// store. A save passes what the user typed; an empty value means the user typed nothing and the stored secret stays.
    /// The plugin offers its own action to remove the secret, and may set <see cref="PluginTextSetting.Placeholder"/> to say
    /// that one is stored. Fields with choices or suggestions ignore it. Plugin API 1.3.2: a plugin that uses it needs a
    /// <c>minHostVersion</c> of at least 1.3.2, since older hosts show the field as plain text.
    /// </summary>
    Secret
}

/// <summary>A setting is shown when another setting has one of the given values.</summary>
public sealed record PluginSettingCondition(string SettingId, IReadOnlyList<string> Values);

/// <summary>A stable setting value with a localized display title.</summary>
public sealed record PluginSettingChoice(string Value, string Title);

/// <summary>Provides persistent text settings. Hosts call this capability within the package configuration lease.</summary>
public interface IPluginTextSettings
{
    /// <summary>Returns current values; the host must preserve unsaved edits while capabilities refresh.</summary>
    IReadOnlyList<PluginTextSetting> TextSettings { get; }
    /// <summary>Persists a value before publishing it. Failed writes must retain the preceding value.</summary>
    Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken);
}

/// <summary>Host-owned settings sections in display order.</summary>
public enum PluginSettingsSection
{
    /// <summary>Provider authentication, before models and other settings.</summary>
    Connection,
    /// <summary>Audio transcription preferences.</summary>
    Transcription,
    /// <summary>Speech synthesis preferences.</summary>
    Speech,
    /// <summary>Text processing preferences.</summary>
    TextProcessing,
    /// <summary>Unsectioned settings for existing plugins.</summary>
    General
}

/// <summary>Optional connection UI state. Hiding key entry never removes the stored key.</summary>
public interface IPluginConnectionSettings
{
    /// <summary>Opaque identity of the configured connection. Hosts discard unsaved key input when it changes.</summary>
    string? ConnectionIdentity => null;

    /// <summary>Whether the currently selected connection method exposes host API-key entry.</summary>
    bool ShowApiKeySettings { get; }
}
