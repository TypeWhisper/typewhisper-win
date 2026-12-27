using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// The page with the models. Its two tabs, one for what hears the user and one for what writes, look the same: the model
/// in use on top, and below it the others by the place where they work.
/// </summary>
internal sealed partial class ModelsView : UserControl
{
    private readonly LocalDictationSession _session;
    private readonly StackPanel _page = new() { Margin = new Thickness(0, 0, 0, 28) };
    private readonly InUseCard _inUse;
    private readonly TextBlock _locked = Look.Caption("");
    // The answer to a click that could not do anything, or whose choice failed.
    private readonly TextBlock _answer = Look.Text("", 13);
    private readonly TextBlock _nothingFound = Look.Text("", "MutedBrush");
    private readonly TextBlock _source = Look.Caption("");
    private readonly Dictionary<ModelPlace, Section> _sections = [];
    private readonly LinkRow _service, _more;
    // Stands for the many files of the same model, until the user wants to see them.
    private readonly LinkRow _files = new(Icon("more"), "") { Arrow = "chevron-down" };
    private bool _unfolded;
    private readonly SpokenLanguageEditor _language;
    private readonly ScrollViewer _scroll;
    private string _query = "";
    private int _queued;
    // Whether the page shows what writes instead of what hears the user.
    private bool _writes;
    // The model on top, which stays there until another one has taken its place.
    private string? _used;
    // The recordings that the errors come from, or null for a language without any.
    private string? _tested;
    // Whether there is no room for columns.
    private bool _narrow;

    /// <summary>Raised with the plugin whose settings the user wants to see.</summary>
    internal event Action<string>? PluginRequested;
    /// <summary>Raised with the page the user wants to see.</summary>
    internal event Action<string>? PageRequested;
    /// <summary>Raised after another model writes for the workflows.</summary>
    internal event Action? DefaultsSaved;

    internal ModelsView(LocalDictationSession session)
    {
        _session = session;
        _language = new SpokenLanguageEditor(session, "globe", Loc.T("Dictation language"), () => true, error => { _told = error is null ? null : (error, false); Refresh(); });
        _inUse = new InUseCard(this, _language.Picker);
        foreach (var place in Enum.GetValues<ModelPlace>()) _sections.Add(place, new Section(this));
        _service = Link("add", Loc.T("Add another service"));
        _more = Link("plugin", Loc.T("Find more models"));
        _more.State(Loc.T("Plugins bring services and models for this PC."));
        _sections[ModelPlace.Cloud].Last = _service; _sections[ModelPlace.More].Last = _more; _sections[ModelPlace.More].Files = _files;
        _files.Click += (_, _) => Unfold();
        _locked.Margin = new Thickness(0, 10, 0, 0); _locked.Visibility = Visibility.Collapsed;
        _answer.Margin = new Thickness(0, 10, 0, 0); _answer.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_answer, AutomationLiveSetting.Polite);
        _nothingFound.Margin = new Thickness(0, 24, 0, 0); _nothingFound.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_nothingFound, AutomationLiveSetting.Polite);
        _source.Margin = new Thickness(0, 14, 0, 0);
        _page.Children.Add(_inUse); _page.Children.Add(_locked); _page.Children.Add(_answer);
        foreach (var section in _sections.Values) _page.Children.Add(section);
        _page.Children.Add(_nothingFound); _page.Children.Add(_source);
        _scroll = new ScrollViewer { Content = _page, Padding = new Thickness(12, 8, 12, 0), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Content = _scroll;
        PreviewKeyDown += MoveFocus;
        SizeChanged += (_, e) =>
        {
            var narrow = SettingsWindow.TextRoom(e.NewSize.Width) < 760;
            if (narrow == _narrow) return;
            _narrow = narrow;
            if (IsLoaded) Refresh();
        };
        ViewSubscriptions.Attach(this, Subscribe, Unsubscribe);

        LinkRow Link(string icon, string title)
        {
            var row = new LinkRow(Icon(icon), title);
            row.Click += (_, _) => PageRequested?.Invoke(SettingsWindow.DiscoverCategory);
            return row;
        }
    }

    private static IconTile Icon(string icon) => new(new TypeWhisperGlyph { Kind = icon, Width = 16, Height = 16, Foreground = Look.Brush("TextBrush") }, IconSize) { Background = Look.Brush("InkBrush") };

    /// <summary>Starts at the top with all models. Called whenever the page is opened.</summary>
    /// <param name="writes">Whether to show the models that write for the workflows.</param>
    internal void Present(bool writes)
    {
        _query = ""; _unfolded = false;
        // What ended while nobody looked at the page is still news.
        if (_unseen) _unseen = false; else { _notes.Clear(); _told = null; }
        if (_writes != writes) { _writes = writes; _used = null; }
        Tag = writes ? "DefaultTextModel" : "DictationModel";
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
        if (!DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _queued = 0; if (IsLoaded) Refresh(); })) _queued = 0;
    }

    private void TextModelsChanged()
    {
        Changed();
        if (!_session.LocalLlmDownload.State.IsBusy) DispatcherQueue.Enqueue(ReadTextModels);
    }

    private void Refresh()
    {
        var entries = _writes ? TextEntries() : SpeechEntries();
        _tested = _writes ? null : ModelAccuracy.Tested(SpokenLanguages, Loc.Language);
        var used = InUse(entries);
        _used = used?.Key;
        var focused = Focused();
        // A search for the model in use finds it where it stands.
        var usedFound = _query.Length == 0 || used?.Matches(_query) == true;
        _inUse.Show(used, used is null ? Nobody(entries) : "", usedFound);
        var found = entries.Where(entry => entry.Key != _used && entry.Matches(_query)).ToLookup(ModelTexts.PlaceOf);
        foreach (var (place, section) in _sections)
        {
            section.Head(ModelTexts.Heading(place), ModelTexts.About(place, !_writes));
            var folded = place == ModelPlace.More && !_unfolded && _query.Length == 0 ? ModelTexts.Folded(found[place]) : [];
            section.Files?.Title = string.Join(", ", folded.Select(entry => entry.OneOf).Distinct());
            section.Files?.State(Loc.T("{0} files of different sizes", folded.Count));
            section.Files?.Visibility = folded.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            section.Show([.. ModelTexts.Ordered(found[place].Except(folded), ErrorsOf)]);
            // Without anything in it, a place only says how to get something there.
            section.Last?.Visibility = _query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            section.Visibility = section.Count > 0 || section.Last is not null && _query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        _service.State(_writes ? "" : ModelTexts.OtherServices(entries.Select(entry => entry.PluginId)));
        Follow(focused);
        var nothing = _query.Length > 0 && !usedFound && _sections.Values.All(section => section.Count == 0);
        _nothingFound.Text = nothing ? Loc.T("No model matches “{0}”.", _query.Trim()) : "";
        if (nothing && _nothingFound.Visibility == Visibility.Collapsed) { _nothingFound.Visibility = Visibility.Visible; Look.Announce(_nothingFound); }
        else if (!nothing) _nothingFound.Visibility = Visibility.Collapsed;
        _source.Text = _tested is null ? "" : ModelAccuracy.Source(_tested);
        _source.Visibility = _tested is null || nothing ? Visibility.Collapsed : Visibility.Visible;
        ShowRemarks();
    }

    private void Unfold()
    {
        var known = Rows.ToHashSet();
        // A screen reader can press the row without the focus on it.
        var state = _files.FocusState == FocusState.Unfocused ? FocusState.Programmatic : _files.FocusState;
        _unfolded = true;
        Refresh();
        Rows.FirstOrDefault(row => !known.Contains(row))?.First.Focus(state);
    }

    // Another model needs a moment until it is ready. So long the one before stays on top instead of jumping into the list.
    private ModelEntry? InUse(IReadOnlyList<ModelEntry> entries) => entries.FirstOrDefault(entry => entry.State == ModelState.InUse)
        ?? (_working is not null || !_writes && LoadsModel ? entries.FirstOrDefault(entry => entry.Key == _used && entry.State != ModelState.Removing) : null)
        ?? (_working is null ? entries.FirstOrDefault(entry => entry.State == ModelState.Loading) : null);

    private string Nobody(IReadOnlyList<ModelEntry> entries) => _writes ? Loc.T("No model writes for your workflows yet.")
        : LoadsModel || _working is { State: ModelState.Loading } && entries.All(entry => entry.State != ModelState.Downloading) ? Loc.T("Getting ready…") : Loc.T("TypeWhisper cannot understand you yet. Choose a model below.");

    private ModelErrors? ErrorsOf(ModelEntry entry) => _tested is null ? null : ModelAccuracy.Of(entry.PluginId, entry.ModelId ?? entry.UsedModelId, _tested);

    // Whether a large file is wrong as often as the small one of the same model.
    private bool NoBetter(ModelEntry entry) => entry.SmallerModelId is { } smaller && _tested is not null
        && ErrorsOf(entry) is { } large && ModelAccuracy.Of(entry.PluginId, smaller, _tested) is { } small && large.To >= small.To;

    // What TypeWhisper has to say about the model in use, below it.
    private void ShowRemarks()
    {
        _locked.Text = string.Join("\n", (_writes ? [_session.WorkflowDefaults.Managed ? Loc.T("The text model is managed by your organization.") : null, TextIssue()] : new[] { SpeechLock() }).OfType<string>());
        _locked.Visibility = _locked.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_told is { Busy: true } && CanStart) _told = null;
        var answer = _told?.Text ?? "";
        if (_answer.Text == answer) return;
        _answer.Text = answer;
        _answer.Visibility = answer.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (answer.Length > 0) Look.Announce(_answer);
    }

    // Keyboard -------------------------------------------------------------------------------

    private IEnumerable<Row> Rows => _sections.Values.SelectMany(section => section.Rows);

    private IEnumerable<Control> Reachable() => Rows.Select(row => row.First);

    // The arrow keys go from row to row, Tab also reaches the menu of each row.
    private void MoveFocus(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Down or VirtualKey.Up) || XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not Control focused) return;
        var rows = Rows.ToList();
        var at = rows.FindIndex(row => row.Holds(focused));
        if (at < 0) return;
        e.Handled = true;
        var to = at + (e.Key == VirtualKey.Down ? 1 : -1);
        if (to >= 0 && to < rows.Count) rows[to].FocusButton(rows[at].IsMenu(focused));
    }

    private (string Key, FocusState State)? Focused() => Rows.FirstOrDefault(row => Look.HasFocus(row)) is { } row ? (row.Entry.Key, row.Focused) : null;

    // A model that is used or downloaded goes to another place on the page, and the focus goes with it.
    private void Follow((string Key, FocusState State)? before)
    {
        if (before is not var (key, state)) return;
        if (key == _used) _inUse.TakeFocus(state);
        else if (Rows.FirstOrDefault(row => row.Entry.Key == key) is { } row && !Look.HasFocus(row)) row.First.Focus(state);
    }

    // Rows -----------------------------------------------------------------------------------

    private const double IconSize = 36;

    private static Border Line() => new() { Height = 1, Background = Look.Brush("HairlineBrush"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(IconSize + 14, 0, 8, 0) };

    /// <summary>The logo of a plugin, or the place where its model works if it has none.</summary>
    private static Border Logo(string pluginId, double size) => new()
    {
        Width = size, Height = size, CornerRadius = Look.TileRadius, Background = Look.Brush("InkBrush"), VerticalAlignment = VerticalAlignment.Center,
        BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0),
        Child = new PluginBrandIcon(pluginId) { Width = Math.Round(size * 0.55), Height = Math.Round(size * 0.55) }
    };

    /// <summary>How often a model is wrong, in words and as a bar. A contrast theme has no second color for the bar.</summary>
    private sealed partial class Errors : UserControl
    {
        private readonly TextBlock _text = Look.Text("", 13, "MutedBrush");
        private readonly Border _fill = new() { Height = 4, CornerRadius = new CornerRadius(2), Background = Look.Brush("AccentBrush") };
        private readonly Grid _bar = new() { Height = 4, ColumnDefinitions = { new(), new() } };

        internal Errors()
        {
            IsTabStop = false; Width = 200;
            HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalAlignment = VerticalAlignment.Center;
            var track = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Look.Brush("HairlineBrush") };
            Grid.SetColumnSpan(track, 2);
            _bar.Children.Add(track); _bar.Children.Add(_fill);
            Content = new StackPanel { Spacing = 5, Children = { _text, _bar } };
        }

        internal void Show(ModelErrors? errors)
        {
            _text.Text = ModelAccuracy.Text(errors);
            _bar.Visibility = errors is null || Look.HighContrast ? Visibility.Collapsed : Visibility.Visible;
            var part = ModelAccuracy.Part(errors);
            _bar.ColumnDefinitions[0].Width = new GridLength(part, GridUnitType.Star); _bar.ColumnDefinitions[1].Width = new GridLength(1 - part, GridUnitType.Star);
        }
    }

    /// <summary>The model in use, larger than the others, with the language it listens for.</summary>
    private sealed partial class InUseCard : UserControl
    {
        private readonly ModelsView _view;
        private readonly TextBlock _name = Look.Text("", 20), _detail = Look.Text("", 14, "MutedBrush"), _note = Look.Text("", 13), _state = Look.Text("", 14, "AccentBrush"), _nobody = Look.Text("", 16);
        private readonly TypeWhisperGlyph _check = new() { Kind = "check", Width = 16, Height = 16, Foreground = Look.Brush("AccentBrush") };
        private readonly Border _logo = new();
        private readonly Errors _errors = new();
        private readonly ChoicePicker _language;
        private readonly HandCursorButton _menu;
        private readonly StackPanel _right = new() { Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Center };
        private readonly Grid _layout = new() { ColumnSpacing = 18 };
        private readonly Border _card;
        private string? _plugin;
        private ModelEntry? _entry;

        internal InUseCard(ModelsView view, ChoicePicker language)
        {
            _view = view; _language = language;
            IsTabStop = false;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            _name.FontWeight = FontWeights.SemiBold; _state.FontWeight = FontWeights.SemiBold; _state.TextWrapping = TextWrapping.NoWrap;
            AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite); AutomationProperties.SetLiveSetting(_note, AutomationLiveSetting.Polite);
            language.UseRowHeight(); language.MinWidth = 130; language.MaxWidth = 220; language.VerticalAlignment = VerticalAlignment.Center;
            _menu = MenuButton(() => _entry is { } entry ? view.MenuOf(entry) : []);
            _right.Children.Add(_errors); _right.Children.Add(language);
            _right.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _check, _state } });
            _right.Children.Add(_menu);
            var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _name, _detail, _note } };
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) _layout.ColumnDefinitions.Add(new() { Width = width });
            _layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumn(words, 1);
            _layout.Children.Add(_logo); _layout.Children.Add(words); _layout.Children.Add(_right);
            Content = _card = new Border { CornerRadius = Look.CardRadius, Background = Look.Brush("SurfaceBrush"), Padding = new Thickness(20, 18, 14, 18), Child = new Grid { Children = { _layout, _nobody } } };
        }

        internal void TakeFocus(FocusState state) => _menu.Focus(state);

        /// <param name="nobody">What to say without a model.</param>
        internal void Show(ModelEntry? entry, string nobody, bool visible)
        {
            _entry = entry;
            Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            _nobody.Text = nobody;
            _nobody.Visibility = entry is null ? Visibility.Visible : Visibility.Collapsed;
            _layout.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
            _card.BorderBrush = Look.Brush(entry is null ? "HairlineBrush" : "AccentBrush"); _card.BorderThickness = new Thickness(entry is null ? 1 : 2);
            if (entry is null) return;
            if (_plugin != entry.PluginId) { _plugin = entry.PluginId; _logo.Child = Logo(entry.PluginId, 52); }
            _name.Text = entry.Facts.Model ?? entry.Name;
            _detail.Text = ModelTexts.InUse(entry);
            _note.Text = entry.Note ?? "";
            _note.Visibility = _note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var used = entry.State == ModelState.InUse;
            // While another one gets ready, the one before says nothing.
            var state = ModelTexts.State(entry.State) ?? "";
            if (_state.Text != state) { _state.Text = state; if (state.Length > 0) Look.Announce(_state); }
            _state.Foreground = Look.Brush(used ? "AccentBrush" : "MutedBrush");
            _check.Visibility = used ? Visibility.Visible : Visibility.Collapsed;
            _errors.Visibility = _view._tested is null ? Visibility.Collapsed : Visibility.Visible;
            _errors.Show(_view.ErrorsOf(entry));
            _language.Visibility = entry.Facts.Speech ? Visibility.Visible : Visibility.Collapsed;
            if (entry.Facts.Speech) _view._language.Refresh();
            Grid.SetRow(_right, _view._narrow ? 1 : 0); Grid.SetColumn(_right, _view._narrow ? 1 : 2);
            _right.Margin = new Thickness(0, _view._narrow ? 12 : 0, 0, 0);
            AutomationProperties.SetName(_menu, Loc.T("More for {0}", _name.Text));
            AutomationProperties.SetName(this, string.Join(", ", new[] { _name.Text, state, _detail.Text, _view._tested is null ? "" : ModelAccuracy.Text(_view.ErrorsOf(entry)), _note.Text }.Where(text => text.Length > 0)));
        }
    }

    private static HandCursorButton MenuButton(Func<IEnumerable<EntryActionMenu.Action>> actions)
    {
        var button = Look.Button("", "QuietButtonStyle");
        button.Content = new TypeWhisperGlyph { Kind = "more", Width = 16, Height = 16, Foreground = Look.Brush("MutedBrush") };
        button.Padding = new Thickness(8, 5, 8, 5); button.MinHeight = 36;
        button.Click += (_, _) => EntryActionMenu.Create(actions()).ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        return button;
    }

    /// <summary>A place with its models on a card, divided by lines.</summary>
    private sealed partial class Section : StackPanel
    {
        private readonly ModelsView _view;
        private readonly StackPanel _list = new(), _card = new();
        private readonly TextBlock _title = Look.Text("", 16), _about = Look.Text("", 13, "MutedBrush");
        private readonly List<Row> _rows = [];
        private readonly Border _line = Line();

        internal Section(ModelsView view)
        {
            _view = view;
            Spacing = 8; Margin = new Thickness(0, 22, 0, 0);
            _title.FontWeight = FontWeights.SemiBold;
            _title.TextWrapping = TextWrapping.NoWrap; _about.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level2);
            var head = new Grid { ColumnSpacing = 10, Margin = new Thickness(2, 0, 2, 0), ColumnDefinitions = { new() { Width = GridLength.Auto }, new() }, Children = { _title, _about } };
            Grid.SetColumn(_about, 1);
            _card.Children.Add(_list);
            Children.Add(head);
            Children.Add(new Border { Child = _card, CornerRadius = Look.CardRadius, Background = Look.Brush("SurfaceBrush"), Padding = new Thickness(18, 2, 10, 2), BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) });
        }

        internal int Count => _rows.Count;
        internal IReadOnlyList<Row> Rows => _rows;

        /// <summary>A row under the models that leads to more of them.</summary>
        internal LinkRow? Last { get; set { field = value; if (value is not null) _card.Children.Add(value); } }

        /// <summary>A row that stands for models not shown.</summary>
        internal LinkRow? Files { get; set { field = value; if (value is not null) { _card.Children.Insert(1, value); _card.Children.Insert(2, _line); } } }

        internal void Head(string title, string about)
        {
            _title.Text = title; _about.Text = about;
            _about.Visibility = about.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void Show(IReadOnlyList<ModelEntry> entries)
        {
            var keys = entries.Select(entry => entry.Key).ToArray();
            if (!_rows.Select(row => row.Entry.Key).SequenceEqual(keys)) Rearrange(entries, keys);
            for (var index = 0; index < entries.Count; index++) { _rows[index].Show(entries[index]); _rows[index].Divided = index + 1 < entries.Count || Last?.Visibility == Visibility.Visible || Files?.Visibility == Visibility.Visible; }
            _line.Visibility = Files?.Visibility == Visibility.Visible && Last?.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        }

        // The rows that stay are not taken out: Windows would move the focus to the next button behind them. The models
        // of a plugin come a moment after the page opens, when somebody may already be on a row.
        private void Rearrange(IReadOnlyList<ModelEntry> entries, string[] keys)
        {
            var focused = _rows.FindIndex(row => Look.HasFocus(row));
            // A row that goes gives the focus to the one that follows, or else to the one before.
            if (focused >= 0 && !keys.Contains(_rows[focused].Entry.Key))
                _rows.Skip(focused + 1).Concat(_rows.Take(focused).Reverse()).FirstOrDefault(row => keys.Contains(row.Entry.Key))?.TakeFocus(_rows[focused]);
            focused = _rows.FindIndex(row => Look.HasFocus(row));
            var known = _rows.ToDictionary(row => row.Entry.Key);
            var added = entries.ToDictionary(entry => entry.Key);
            TypeWhisper.Presentation.ListChanges.Apply([.. _rows.Select(row => row.Entry.Key)], keys, focused,
                index => { _rows.RemoveAt(index); _list.Children.RemoveAt(index); },
                (index, key) =>
                {
                    var row = known.GetValueOrDefault(key) ?? new Row(_view, added[key]);
                    _rows.Insert(index, row); _list.Children.Insert(index, row);
                });
        }
    }

    private sealed partial class Row : UserControl
    {
        private readonly ModelsView _view;
        private readonly TextBlock _name = Look.Text("", 15), _detail = Look.Text("", 13, "MutedBrush"), _note = Look.Text("", 13), _state = Look.Text("", 14, "MutedBrush"), _size = Look.Text("", 13, "MutedBrush");
        private readonly Border _recommended = new()
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), Background = Look.Brush("SelectionSurfaceBrush"), VerticalAlignment = VerticalAlignment.Center,
            BorderBrush = Look.Brush("AccentBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0)
        };
        private readonly Errors _errors = new();
        private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        private readonly HandCursorButton _action, _menu;
        private readonly Border _line = Line();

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
            _state.TextWrapping = _size.TextWrapping = TextWrapping.NoWrap;
            _state.VerticalAlignment = _size.VerticalAlignment = VerticalAlignment.Center;
            var recommended = Look.Text(Loc.T("Recommended"), 12, "AccentBrush"); recommended.FontWeight = FontWeights.SemiBold; recommended.TextWrapping = TextWrapping.NoWrap;
            _recommended.Child = recommended;
            _action = Look.Button("", "SecondaryButtonStyle", () => _view.Act(this));
            _menu = MenuButton(() => _view.MenuOf(Entry));
            // Beside the name, which wraps before the mark is cut off.
            var title = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Left, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, Children = { _name, _recommended } };
            Grid.SetColumn(_recommended, 1);
            // As wide as the text, but not across a wide window.
            var bar = new Grid { ColumnDefinitions = { new() { MaxWidth = 420 } }, Children = { _progress } };
            var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, _detail, _note, bar } };
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _state, _action } };
            // The buttons end at the same line, whatever they say.
            var buttons = new Grid { ColumnSpacing = 4, ColumnDefinitions = { new() { MinWidth = 150 }, new() { Width = GridLength.Auto } }, VerticalAlignment = VerticalAlignment.Center, Children = { right, _menu } };
            Grid.SetColumn(_menu, 1);
            _size.TextAlignment = TextAlignment.Right; _size.MinWidth = 70;
            var layout = new Grid { ColumnSpacing = 14, MinHeight = 62, Padding = new Thickness(0, 10, 0, 10) };
            foreach (var width in new[] { new GridLength(IconSize), new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto }) layout.ColumnDefinitions.Add(new() { Width = width });
            FrameworkElement[] parts = [Logo(entry.PluginId, IconSize), words, _errors, _size, buttons];
            for (var column = 0; column < parts.Length; column++) { Grid.SetColumn(parts[column], column); layout.Children.Add(parts[column]); }
            Content = new Grid { Children = { layout, _line } };
            EntryActionMenu.Attach(this, () => _view.MenuOf(Entry));
        }

        internal bool Divided { set => _line.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
        internal bool Holds(Control control) => ReferenceEquals(control, _action) || ReferenceEquals(control, _menu);
        internal bool IsMenu(Control control) => ReferenceEquals(control, _menu);
        internal void FocusButton(bool menu) => (menu ? _menu : First).Focus(FocusState.Keyboard);
        // How this row has the focus, so a click shows no focus frame where it goes.
        internal FocusState Focused => _action.FocusState != FocusState.Unfocused ? _action.FocusState : _menu.FocusState != FocusState.Unfocused ? _menu.FocusState : FocusState.Programmatic;
        internal void TakeFocus(Row other) => First.Focus(other.Focused);
        internal FrameworkElement ActionButton => _action;
        internal bool ByKeyboard => _action.FocusState == FocusState.Keyboard;

        internal void Show(ModelEntry entry)
        {
            Entry = entry;
            var errors = _view.ErrorsOf(entry);
            var size = ModelTexts.Size(entry.Facts.Size) ?? "";
            var tested = _view._tested is not null;
            Set(_name, entry.Name);
            // Without room for columns the line under the name says the same.
            var detail = ModelTexts.Line(entry, _view.NoBetter(entry));
            Set(_detail, _view._narrow ? string.Join(", ", new[] { detail, size, errors is null ? "" : ModelAccuracy.Text(errors) }.Where(text => text.Length > 0)) : detail);
            _detail.Visibility = _detail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Set(_size, size);
            _size.Visibility = _view._narrow ? Visibility.Collapsed : Visibility.Visible;
            _errors.Visibility = tested && !_view._narrow ? Visibility.Visible : Visibility.Collapsed;
            _errors.Show(errors);
            _recommended.Visibility = entry.Facts.Recommended ? Visibility.Visible : Visibility.Collapsed;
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
            _state.Visibility = state.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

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
            Label(this, string.Join(", ", new[] { entry.Name, state, entry.Facts.Recommended ? Loc.T("recommended") : "", detail, size, tested ? ModelAccuracy.Text(errors) : "", note }.Where(text => text.Length > 0)));
        }

        private static void Set(TextBlock block, string text) { if (block.Text != text) block.Text = text; }
        private static void Label(DependencyObject element, string name) { if (AutomationProperties.GetName(element) != name) AutomationProperties.SetName(element, name); }
    }
}
