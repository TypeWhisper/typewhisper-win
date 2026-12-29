using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

// The spoken languages of the active model: automatic detection, one language, or several in order of preference for a
// model that accepts them. Dictation settings and the setup wizard share it.
internal sealed class SpokenLanguageEditor
{
    private readonly LocalDictationSession _session;
    private readonly Func<bool> _canChange;
    private readonly PriorityList _order = new(Loc.T("Selected languages, most important first"), name => Loc.T("Move {0} up", name),
        name => Loc.T("Move {0} down", name), name => Loc.T("Remove {0}", name));
    internal ChoicePicker Picker { get; } = new();
    /// <summary>The order of several selected languages; collapsed otherwise.</summary>
    internal ListView Order => _order.View;
    /// <summary>How many languages the active model takes, or empty when Notice says it.</summary>
    internal string Description { get; private set; } = "";
    /// <summary>Why selected languages are not used, or empty.</summary>
    internal string Notice { get; private set; } = "";

    // canChange: whether the owner allows a change besides the session. saved: the error of a change, or null.
    internal SpokenLanguageEditor(LocalDictationSession session, string icon, string automationName, Func<bool> canChange, Action<string?> saved)
    {
        _session = session; _canChange = canChange;
        // The page scrolls, not the list, so the entries end where the pickers do.
        Order.Padding = new Thickness(0);
        Picker.Configure(Loc.T("Spoken language"), icon, automationName);
        Picker.SelectionChanged += id => Save(id == "auto" ? [] : [id]);
        Picker.Toggled += id =>
        {
            var languages = id == "auto" ? [] : SpokenLanguageSelection.Toggle(session.SelectedLanguages, id);
            // A model that cannot detect the language keeps at least one.
            if (languages.Count > 0 || session.DetectsLanguage) Save(languages);
        };
        _order.Changed += () => Save([.. _order.Items.Select(item => item.Id)]);

        void Save(IReadOnlyList<string> languages)
        {
            var error = session.SelectLanguages(languages);
            Refresh();
            saved(error);
        }
    }

    internal void Refresh()
    {
        var supported = _session.SupportedLanguages;
        var several = _session.AcceptsLanguageHints;
        var selected = _session.SelectedLanguages;
        var selectable = _session.SelectableLanguages;
        var detail = supported.Count > 0 ? Loc.T("Supported by the active model")
            : several ? Loc.T("Preferred input language") : Loc.T("Used for spoken commands and formatting; the model still detects the language");
        var options = selectable.Distinct().Select(code => new Choice(code, LanguageName(code), detail));
        if (supported.Count == 0) options = options.OrderBy(choice => choice.Label, StringComparer.CurrentCulture);
        if (_session.DetectsLanguage) options = options.Prepend(new("auto", LanguageName("auto"), Loc.T("Language detection by the model")));
        // A saved language the model does not list stays visible, so it can be removed. A regional one can still be used.
        if (several) options = options.Concat(selected.Except(selectable, StringComparer.OrdinalIgnoreCase)
            .Select(code => SpokenLanguageSelection.Listed(code, selectable) is not null ? new Choice(code, LanguageName(code), detail)
                : new Choice(code, Loc.T("{0} (unavailable)", LanguageName(code)), Loc.T("Not supported by this provider."))));
        var choices = options.ToArray();
        // With language packs, automatic means the languages of the packs on this PC, so they are named.
        var shown = _session.SpokenLanguages;
        if (several) Picker.SetOptions(choices, selected.Count == 0 ? ["auto"] : selected,
            shown.Count == 0 ? LanguageName("auto") : string.Join(", ", shown.Select(LanguageName)));
        else Picker.SetOptions(choices, choices.Length > 0 ? _session.Language : "auto");
        Picker.IsEnabled = Order.IsEnabled = selectable.Count > 0 && _canChange()
            && (_session.UsesRegistryProvider ? _session.CanChangeProvider && _session.IsReady : _session.CanSelectModel);
        _order.SetItems([.. selected.Select(code => new PriorityItem(code, LanguageName(code)))]);
        Order.Visibility = several && selected.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Notice = !several && selected.Count > 1 && _session.Language != "auto"
            ? Loc.T("Only {0} is used. The other selected languages stay saved for models that take several.", LanguageName(_session.Language)) : "";
        Description = Notice.Length > 0 ? "" : several ? Loc.T("Select every language you speak, the most important one first.")
            : supported.Count > 0 ? Loc.T("The active model takes one language at a time.") : "";
    }

    internal static string LanguageName(string code)
    {
        if (code == "auto") return Loc.T("Automatic");
        try { return System.Globalization.CultureInfo.GetCultureInfo(code).DisplayName; }
        catch (System.Globalization.CultureNotFoundException) { return code; }
    }
}
