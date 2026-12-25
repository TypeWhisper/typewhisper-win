using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// The page with the models: a sentence that says which one hears the user and which one writes, and below it every
/// model there is, with the one button that fits.
/// </summary>
internal sealed partial class ModelsView : UserControl
{
    private readonly LocalDictationSession _session;
    private readonly StackPanel _page = new() { Margin = new Thickness(0, 0, 0, 28) };
    private readonly TextBlock _speechSentence = Sentence(), _textSentence = Sentence();
    private readonly TextBlock _locked = Look.Caption("");
    private readonly TextBlock _nothingFound = Look.Text("", "MutedBrush");
    private readonly Section _speech, _text;
    private readonly ScrollViewer _scroll;
    private string _query = "";
    private int _queued;

    /// <summary>Raised with the plugin whose settings the user wants to see.</summary>
    internal event Action<string>? PluginRequested;
    /// <summary>Raised with the page the user wants to see.</summary>
    internal event Action<string>? PageRequested;
    /// <summary>Raised after another model writes for the workflows.</summary>
    internal event Action? DefaultsSaved;

    internal ModelsView(LocalDictationSession session)
    {
        _session = session;
        _speech = new Section(this, Loc.T("Speech recognition"), Loc.T("No speech recognition is installed yet.")) { Tag = "DictationModel" };
        _text = new Section(this, Loc.T("Rewrite text"), Loc.T("No plugin that writes texts is installed yet.")) { Tag = "DefaultTextModel" };
        var sentences = new StackPanel { Children = { _speechSentence, _textSentence, _locked } };
        _locked.Margin = new Thickness(0, 6, 0, 0); _locked.Visibility = Visibility.Collapsed;
        _nothingFound.Margin = new Thickness(0, 24, 0, 0); _nothingFound.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_nothingFound, AutomationLiveSetting.Polite);
        var more = new LinkRow(new IconTile("plugin", 24), Loc.T("Find more models"));
        more.State(Loc.T("Plugins bring services and models for this PC."));
        more.Click += (_, _) => PageRequested?.Invoke(SettingsWindow.DiscoverCategory);
        var options = new LinkRow(new IconTile("sliders", 24), Loc.T("Language, recording and text"));
        options.State(Loc.T("How TypeWhisper listens and what it does with your words."));
        options.Click += (_, _) => PageRequested?.Invoke("Dictation");
        _page.Children.Add(sentences); _page.Children.Add(_speech); _page.Children.Add(_text); _page.Children.Add(_nothingFound);
        _page.Children.Add(new StackPanel { Margin = new Thickness(0, 24, 0, 0), Children = { more, options } });
        _scroll = new ScrollViewer { Content = _page, Padding = new Thickness(12, 8, 12, 0), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Content = _scroll;
        PreviewKeyDown += MoveFocus;
        ViewSubscriptions.Attach(this, Subscribe, Unsubscribe);
    }

    private static TextBlock Sentence()
    {
        var sentence = Look.Text("", 22);
        sentence.LineHeight = 34;
        return sentence;
    }

    /// <summary>Starts at the top with all models. Called whenever the page is opened.</summary>
    internal void Present()
    {
        _query = "";
        _notes.Clear();
        _scroll.ChangeView(null, 0, null, true);
        Refresh();
    }

    internal PageSearch Search => new(Loc.T("Search models…"), () => _query, query => { _query = query; Refresh(); }, move => (move < 0 ? Reachable().LastOrDefault() : Reachable().FirstOrDefault())?.Focus(FocusState.Keyboard));

    // Changes --------------------------------------------------------------------------------

    private void Subscribe()
    {
        _session.Changed += Changed; _session.Models.Changed += Changed;
        _session.RegistryModelDownload.Changed += Changed; _session.LocalLlmDownload.Changed += TextModelsChanged; _session.LocalLlmLoadChanged += TextModelsChanged;
        _session.PluginRuntime.Changed += TextModelsChanged;
        WinUIManagedPolicy.Changed += PolicyChanged;
        Refresh();
        ReadTextModels();
    }

    private void Unsubscribe()
    {
        _session.Changed -= Changed; _session.Models.Changed -= Changed;
        _session.RegistryModelDownload.Changed -= Changed; _session.LocalLlmDownload.Changed -= TextModelsChanged; _session.LocalLlmLoadChanged -= TextModelsChanged;
        _session.PluginRuntime.Changed -= TextModelsChanged;
        WinUIManagedPolicy.Changed -= PolicyChanged;
    }

    private void PolicyChanged(TypeWhisper.Core.Models.ManagedPolicySnapshot _) => Changed();

    // A download reports many times a second, from any thread. The page draws the outcome once.
    private void Changed()
    {
        if (Interlocked.Exchange(ref _queued, 1) == 1) return;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _queued = 0; if (IsLoaded) Refresh(); })) _queued = 0;
    }

    private void TextModelsChanged()
    {
        Changed();
        if (!_session.LocalLlmDownload.State.IsBusy) DispatcherQueue.TryEnqueue(ReadTextModels);
    }

    private void Refresh()
    {
        var speech = SpeechEntries();
        var text = TextEntries();
        _speech.Show([.. speech.Where(entry => entry.Matches(_query))], speech.Count == 0);
        _text.Show([.. text.Where(entry => entry.Matches(_query))], text.Count == 0);
        _speech.Visibility = _query.Length == 0 || _speech.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _text.Visibility = _query.Length == 0 || _text.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var nothing = _query.Length > 0 && _speech.Count + _text.Count == 0;
        _nothingFound.Text = nothing ? Loc.T("No model matches “{0}”.", _query.Trim()) : "";
        if (nothing && _nothingFound.Visibility == Visibility.Collapsed) { _nothingFound.Visibility = Visibility.Visible; Look.Announce(_nothingFound); }
        else if (!nothing) _nothingFound.Visibility = Visibility.Collapsed;
        ShowSentences(text);
    }

    // Sentences ------------------------------------------------------------------------------

    private void ShowSentences(IReadOnlyList<ModelEntry> text)
    {
        var (speech, reason) = SpeechSentence();
        Say(_speechSentence, speech, LocalDictationSession.TranscriptionSelectionLocked);
        Say(_textSentence, TextSentence(text), _session.WorkflowDefaults.Managed);
        _locked.Text = reason ?? "";
        _locked.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Say(TextBlock sentence, IReadOnlyList<SentenceWords> words, bool locked)
    {
        // The words stay as they are while nothing changes, because one of them may hold the focus or an open list.
        if (sentence.Tag is (IReadOnlyList<SentenceWords> shown, bool wasLocked) && wasLocked == locked && shown.SequenceEqual(words)) return;
        sentence.Tag = (words, locked);
        sentence.Inlines.Clear();
        foreach (var (text, part) in words)
        {
            if (part == SentencePart.Plain || locked && part != SentencePart.Language)
            {
                sentence.Inlines.Add(new Run { Text = text, FontWeight = part == SentencePart.Plain ? FontWeights.Normal : FontWeights.SemiBold });
                continue;
            }
            var link = new Hyperlink { Foreground = Look.Brush("AccentBrush"), FontWeight = FontWeights.SemiBold, UnderlineStyle = UnderlineStyle.Single, Inlines = { new Run { Text = text } } };
            link.Click += (_, _) => Change(sentence, link, part);
            sentence.Inlines.Add(link);
        }
    }

    // Right below the words that were clicked.
    private static FlyoutShowOptions Below(Hyperlink link)
    {
        var words = link.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        return new() { Position = new(words.Left, words.Bottom + 4), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
    }

    // Keyboard -------------------------------------------------------------------------------

    private IEnumerable<Control> Reachable() => _speech.Buttons.Concat(_text.Buttons);

    // The arrow keys go from row to row, Tab also reaches the menu of each row.
    private void MoveFocus(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Down or VirtualKey.Up) || XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not Control focused) return;
        var rows = _speech.Rows.Concat(_text.Rows).ToList();
        var at = rows.FindIndex(row => row.Holds(focused));
        if (at < 0) return;
        e.Handled = true;
        var to = at + (e.Key == VirtualKey.Down ? 1 : -1);
        if (to >= 0 && to < rows.Count) rows[to].FocusButton(rows[at].IsMenu(focused));
    }

    // Rows -----------------------------------------------------------------------------------

    /// <summary>A heading and the models below it, divided by lines.</summary>
    private sealed partial class Section : StackPanel
    {
        private readonly ModelsView _view;
        private readonly StackPanel _list = new();
        private readonly TextBlock _empty;
        private readonly List<Row> _rows = [];

        internal Section(ModelsView view, string heading, string empty)
        {
            _view = view;
            Margin = new Thickness(0, 28, 0, 0);
            var title = Look.Text(heading, 17);
            title.FontWeight = FontWeights.SemiBold; title.Margin = new Thickness(0, 0, 0, 4);
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            _empty = Look.Text(empty, "MutedBrush"); _empty.Margin = new Thickness(0, 8, 0, 0);
            Children.Add(title); Children.Add(_empty); Children.Add(_list);
        }

        internal int Count => _rows.Count;
        internal IReadOnlyList<Row> Rows => _rows;
        internal IEnumerable<Control> Buttons => _rows.Select(row => row.First);

        internal void Show(IReadOnlyList<ModelEntry> entries, bool none)
        {
            _empty.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
            if (!_rows.Select(row => row.Entry.Key).SequenceEqual(entries.Select(entry => entry.Key)))
            {
                var known = _rows.ToDictionary(row => row.Entry.Key);
                _rows.Clear(); _list.Children.Clear();
                foreach (var entry in entries)
                {
                    var row = known.GetValueOrDefault(entry.Key) ?? new Row(_view, entry);
                    _rows.Add(row); _list.Children.Add(row);
                }
            }
            for (var index = 0; index < entries.Count; index++) _rows[index].Show(entries[index]);
        }
    }

    private sealed partial class Row : UserControl
    {
        private readonly ModelsView _view;
        private readonly TextBlock _name = Look.Text("", 16), _detail = Look.Text("", 14, "MutedBrush"), _note = Look.Text("", 13), _state = Look.Text("", 14, "AccentBrush");
        private readonly TypeWhisperGlyph _place = new() { Width = 20, Height = 20, Foreground = Look.Brush("MutedBrush") };
        private readonly TypeWhisperGlyph _check = new() { Kind = "check", Width = 16, Height = 16 };
        private readonly StackPanel _standing = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        private readonly HandCursorButton _action, _menu;

        internal ModelEntry Entry { get; private set; }
        internal Control First => _action.Visibility == Visibility.Visible && _action.IsEnabled ? _action : _menu;

        internal Row(ModelsView view, ModelEntry entry)
        {
            _view = view; Entry = entry;
            IsTabStop = false;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            _name.FontWeight = FontWeights.SemiBold; _state.FontWeight = FontWeights.SemiBold;
            _note.Margin = new Thickness(0, 4, 0, 0);
            AutomationProperties.SetLiveSetting(_note, AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
            _check.Foreground = Look.Brush("AccentBrush");
            _state.TextWrapping = TextWrapping.NoWrap;
            _standing.Children.Add(_check); _standing.Children.Add(_state);
            _action = Look.Button("", "SecondaryButtonStyle", () => _view.Act(this));
            _menu = Look.Button("", "QuietButtonStyle", ShowMenu);
            _menu.Content = new TypeWhisperGlyph { Kind = "more", Width = 16, Height = 16, Foreground = Look.Brush("MutedBrush") };
            _menu.Padding = new Thickness(8, 5, 8, 5); _menu.Margin = new Thickness(0, 0, -8, 0); _menu.MinHeight = 36;
            // As wide as the text, but not across a wide window.
            var bar = new Grid { ColumnDefinitions = { new() { MaxWidth = 420 } }, Children = { _progress } };
            var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _name, _detail, _note, bar } };
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _standing, _action, _menu } };
            var layout = new Grid { ColumnSpacing = 16, MinHeight = 68, Padding = new Thickness(0, 12, 0, 12) };
            layout.ColumnDefinitions.Add(new() { Width = new GridLength(28) }); layout.ColumnDefinitions.Add(new()); layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _place.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(words, 1); Grid.SetColumn(right, 2);
            layout.Children.Add(_place); layout.Children.Add(words); layout.Children.Add(right);
            Content = new Border { Child = layout, BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
            EntryActionMenu.Attach(this, () => _view.MenuOf(Entry));
        }

        internal bool Holds(Control control) => ReferenceEquals(control, _action) || ReferenceEquals(control, _menu);
        internal bool IsMenu(Control control) => ReferenceEquals(control, _menu);
        internal void FocusButton(bool menu) => (menu ? _menu : First).Focus(FocusState.Keyboard);
        internal FrameworkElement ActionButton => _action;
        internal bool ByKeyboard => _action.FocusState == FocusState.Keyboard;

        private void ShowMenu() => EntryActionMenu.Create(_view.MenuOf(Entry)).ShowAt(_menu, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });

        internal void Show(ModelEntry entry)
        {
            Entry = entry;
            Set(_name, entry.Name);
            Set(_detail, entry.Detail);
            _place.Kind = entry.Facts.Locality switch { TypeWhisper.Core.Models.ContentLocality.Local => "drive", TypeWhisper.Core.Models.ContentLocality.Cloud => "cloud", _ => "globe" };
            var note = entry.Note ?? "";
            if (_note.Text != note)
            {
                _note.Text = note;
                _note.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (note.Length > 0) Look.Announce(_note);
            }
            else if (note.Length == 0) _note.Visibility = Visibility.Collapsed;

            var working = entry.State is ModelState.Downloading or ModelState.Removing or ModelState.Loading;
            _progress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
            _progress.IsIndeterminate = working && entry.Progress is null;
            _progress.Value = entry.Progress ?? 0;

            var state = ModelTexts.State(entry.State) ?? (entry.State == ModelState.Downloading && entry.Progress is { } part ? part.ToString("P0", System.Globalization.CultureInfo.CurrentCulture) : "");
            Set(_state, state);
            _check.Visibility = entry.State == ModelState.InUse ? Visibility.Visible : Visibility.Collapsed;
            _state.Foreground = Look.Brush(entry.State == ModelState.InUse ? "AccentBrush" : "MutedBrush");
            _standing.Visibility = state.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            var action = ModelTexts.Action(entry.State);
            // A button that goes away or can no longer be used leaves the focus in its row.
            var focused = _action.FocusState;
            var enabled = _view.CanAct(entry);
            var hides = action is null || !enabled;
            if (hides && focused != FocusState.Unfocused) _menu.Focus(focused);
            if (action is not null && _action.Tag as string != action)
            {
                _action.Tag = action;
                _action.Content = entry.State != ModelState.Available ? action : new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new TypeWhisperGlyph { Kind = "download", Width = 16, Height = 16 }, new TextBlock { Text = action } }
                };
            }
            _action.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
            _action.IsEnabled = enabled;
            if (action is not null) Label(_action, action + ": " + entry.Name);
            Label(_menu, Loc.T("More for {0}", entry.Name));
            Label(this, string.Join(", ", new[] { entry.Name, state, entry.Detail, note }.Where(text => text.Length > 0)));
        }

        private static void Set(TextBlock block, string text) { if (block.Text != text) block.Text = text; }
        private static void Label(DependencyObject element, string name) { if (AutomationProperties.GetName(element) != name) AutomationProperties.SetName(element, name); }
    }
}
