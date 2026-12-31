using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TypeWhisper.WinUI;

/// <summary>The marks that say how a model or a plugin stands, the same on all pages of plugins.</summary>
internal static class PluginMarks
{
    /// <summary>A check mark and words in the accent color, for what is used now.</summary>
    internal static StackPanel Used(string text)
    {
        var words = Look.Text(text, 14, "AccentBrush");
        words.FontWeight = FontWeights.SemiBold; words.TextWrapping = TextWrapping.NoWrap;
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        return new()
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children = { new TypeWhisperGlyph { Kind = "check", Width = 14, Height = 14, Foreground = Look.Brush("AccentBrush"), VerticalAlignment = VerticalAlignment.Center }, words }
        };
    }

    /// <summary>The button with three dots, which asks for its actions when it opens.</summary>
    internal static HandCursorButton More(Func<IEnumerable<EntryActionMenu.Action>> actions)
    {
        var button = Look.Button("", "QuietButtonStyle");
        button.Content = new TypeWhisperGlyph { Kind = "more", Width = 16, Height = 16, Foreground = Look.Brush("MutedBrush") };
        button.Padding = new Thickness(8, 5, 8, 5); button.MinHeight = 36;
        button.Click += (_, _) => EntryActionMenu.Create(actions()).ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        return button;
    }
}

/// <summary>What the row of a model shows.</summary>
internal sealed record PluginModelState
{
    internal string Detail { get; init; } = "";
    /// <summary>What is in the way or going on, or null when the row says it all.</summary>
    internal string? Note { get; init; }
    /// <summary>The one button of the row, or null for a row without one.</summary>
    internal string? Action { get; init; }
    /// <summary>What a screen reader calls the button.</summary>
    internal string ActionName { get; init; } = "";
    internal bool Enabled { get; init; }
    internal string? Tip { get; init; }
    /// <summary>What the row says instead of a button for the model that is used now.</summary>
    internal string? Used { get; init; }
    internal string? Cancel { get; init; }
    internal bool CancelEnabled { get; init; }
    internal bool Busy { get; init; }
    /// <summary>How far the work is, from 0 to 1, or null when nobody knows.</summary>
    internal double? Progress { get; init; }
    internal bool Recommended { get; init; }
    internal bool HasMenu { get; init; }
}

/// <summary>A model on the page of its plugin: its name, one button, and the rarer actions behind three dots.</summary>
internal sealed partial class PluginModelRow : UserControl
{
    private readonly TextBlock _name = Look.Text("", 15), _detail = Look.Text("", 13, "MutedBrush"), _note = Look.Text("", 13), _percent = Look.Text("", 13, "MutedBrush");
    private readonly Border _recommended = new()
    {
        CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), Background = Look.Brush("SelectionSurfaceBrush"), VerticalAlignment = VerticalAlignment.Center,
        BorderBrush = Look.Brush("AccentBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0), Visibility = Visibility.Collapsed
    };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _bar;
    private readonly StackPanel _used;
    private readonly Border _frame;
    private readonly HandCursorButton _action = Look.Button("", "SecondaryButtonStyle"), _cancel = Look.Button("", "SecondaryButtonStyle"), _more;

    internal event Action? Pressed;
    internal event Action? Cancelled;
    internal Func<IEnumerable<EntryActionMenu.Action>> Menu { get; set; } = () => [];
    internal PluginModelState State { get; private set; } = new();
    /// <summary>The first control of the row that can take the focus.</summary>
    internal Control First => new[] { _action, _cancel }.FirstOrDefault(button => button.Visibility == Visibility.Visible && button.IsEnabled) ?? _more;

    /// <param name="name">What the user calls the model.</param>
    /// <param name="detail">Stands where the line with the details would, or null for that line.</param>
    internal PluginModelRow(string name, UIElement? detail = null)
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _name.FontWeight = FontWeights.SemiBold;
        var recommended = Look.Text(Loc.T("Recommended"), 12, "AccentBrush");
        recommended.FontWeight = FontWeights.SemiBold; recommended.TextWrapping = TextWrapping.NoWrap;
        _recommended.Child = recommended;
        AutomationProperties.SetLiveSetting(_note, AutomationLiveSetting.Polite);
        _used = PluginMarks.Used("");
        _more = PluginMarks.More(() => Menu());
        _action.Click += (_, _) => Pressed?.Invoke();
        _cancel.Click += (_, _) => Cancelled?.Invoke();
        // Beside the name, which wraps before the mark is cut off.
        var title = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Left, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, Children = { _name, _recommended } };
        Grid.SetColumn(_recommended, 1);
        // As wide as the text, but not across a wide window.
        _bar = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 4, 0, 0), ColumnDefinitions = { new() { MaxWidth = 420 }, new() { Width = GridLength.Auto } }, Children = { _progress, _percent } };
        Grid.SetColumn(_percent, 1);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, detail ?? _detail, _note, _bar, Extra } };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _used, _action, _cancel } };
        // The dots keep their place on a row without them, so the buttons end at the same line.
        var buttons = new Grid { ColumnSpacing = 4, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(32) } }, VerticalAlignment = VerticalAlignment.Center, Children = { right, _more } };
        Grid.SetColumn(_more, 1);
        var layout = new Grid { ColumnSpacing = 14, RowSpacing = 10, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } }, Children = { words, buttons } };
        _frame = new Border { Child = layout, MinHeight = 62, Padding = new Thickness(0, 11, 0, 11), BorderBrush = Look.Brush("HairlineBrush") };
        Content = _frame;
        _frame.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 400;
            Grid.SetColumnSpan(words, narrow ? 2 : 1);
            Grid.SetColumn(buttons, narrow ? 0 : 1); Grid.SetRow(buttons, narrow ? 1 : 0);
        };
        Name(name);
        Show(State);
    }

    /// <summary>What a model needs beside its line, such as a token for its download.</summary>
    internal StackPanel Extra { get; } = new() { Spacing = 8 };

    /// <summary>Whether a line parts the row from the one above.</summary>
    internal bool Divided { set => _frame.BorderThickness = new Thickness(0, value ? 1 : 0, 0, 0); }

    internal void Name(string name)
    {
        _name.Text = name;
        AutomationProperties.SetName(_more, Loc.T("More for {0}", name));
        AutomationProperties.SetName(_progress, Loc.T("{0} model operation progress", name));
    }

    internal void Show(PluginModelState state)
    {
        // A button that goes would hand the focus to another row.
        var focused = new[] { _action, _cancel }.FirstOrDefault(button => button.FocusState != FocusState.Unfocused);
        var used = State.Used;
        State = state;
        Set(_detail, state.Detail); Set(_note, state.Note ?? "");
        _recommended.Visibility = Shown(state.Recommended);
        var words = (TextBlock)_used.Children[1];
        words.Text = state.Used ?? "";
        _used.Visibility = Shown(state.Used is not null);
        if (state.Used is not null && used is null && IsLoaded) Look.Announce(words);
        if (state.Action is { } action)
        {
            if (_action.Content as string != action) _action.Content = action;
            AutomationProperties.SetName(_action, state.ActionName);
        }
        _action.IsEnabled = state.Enabled;
        ToolTipService.SetToolTip(_action, state.Tip);
        AutomationProperties.SetHelpText(_action, state.Tip ?? state.Detail);
        if (state.Cancel is { } cancel) { _cancel.Content = cancel; AutomationProperties.SetName(_cancel, cancel + ", " + _name.Text); }
        _cancel.IsEnabled = state.CancelEnabled;
        _more.Visibility = Shown(state.HasMenu);
        _action.Visibility = Shown(state.Action is not null);
        _cancel.Visibility = Shown(state.Cancel is not null);
        _bar.Visibility = Shown(state.Busy);
        _progress.IsIndeterminate = state.Busy && state.Progress is null;
        _progress.Value = state.Progress ?? 0;
        Set(_percent, state.Busy && state.Progress is { } done ? $"{done:P0}" : "");
        if (focused is { Visibility: Visibility.Collapsed }) First.Focus(FocusState.Programmatic);

        static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        static void Set(TextBlock block, string text)
        {
            if (block.Text != text) block.Text = text;
            block.Visibility = Shown(text.Length > 0);
        }
    }
}

/// <summary>
/// The models of a plugin: first those on this PC, below them the ones that can be downloaded. A long rest folds away
/// as soon as there is a model to work with.
/// </summary>
internal sealed partial class PluginModelLists : StackPanel
{
    private const int FoldFrom = 4;
    private readonly TextBlock _title = Heading(), _moreTitle = Heading();
    private readonly SettingsCard _here = new(), _more = new();
    private readonly LinkRow _fold = new(null, "");
    private readonly HandCursorButton _help;
    private readonly StackPanel _foot = new() { Margin = new Thickness(0, 4, 0, 0) };
    private (PluginModelRow Row, bool Here)[] _rows = [];
    private bool? _unfolded;

    internal PluginModelLists()
    {
        Spacing = 8;
        Visibility = Visibility.Collapsed;
        _help = SettingsHelp.Button(Loc.T("Models"), "");
        _moreTitle.Margin = new Thickness(2, 14, 0, 0);
        _more.Margin = new Thickness(0);
        _fold.Click += (_, _) => { _unfolded = !Unfolded; Arrange(); };
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _title, _help } });
        foreach (var part in new FrameworkElement[] { _here, _moreTitle, _more, _foot }) Children.Add(part);
    }

    /// <summary>What there is to know about the models, behind the mark beside the heading.</summary>
    internal string Help { set => SettingsHelp.Update(_help, value); }

    /// <summary>A part below the lists that shows only when it has something to say.</summary>
    internal void Below(FrameworkElement part) => _foot.Children.Add(part);

    /// <param name="rows">The rows in the order of the plugin, and whether their model is on this PC.</param>
    /// <param name="always">Whether the heading stays without any model.</param>
    internal void Show(IEnumerable<(PluginModelRow Row, bool Here)> rows, bool always = false)
    {
        var next = rows.ToArray();
        Visibility = next.Length > 0 || always ? Visibility.Visible : Visibility.Collapsed;
        if (next.SequenceEqual(_rows) && _title.Text.Length > 0) { Fold(); return; }
        _rows = next;
        Arrange();
    }

    private int Rest => _rows.Count(row => !row.Here);
    private bool Folds => Rest >= FoldFrom && Rest < _rows.Length;
    // A download that runs shows how far it is, also after the page was opened again.
    private bool Unfolded => _unfolded ?? _rows.Any(row => !row.Here && row.Row.State.Busy);

    private void Arrange()
    {
        var focused = _rows.FirstOrDefault(row => Look.HasFocus(row.Row)).Row;
        var here = _rows.Where(row => row.Here).Select(row => (UIElement)row.Row).ToArray();
        var rest = _rows.Where(row => !row.Here).Select(row => (UIElement)row.Row).ToArray();
        var first = here.Length > 0 ? here : rest;
        var second = here.Length > 0 ? rest : [];
        _title.Text = _rows.Length == 1 ? Loc.T("Model") : here.Length > 0 && rest.Length > 0 ? Loc.T("Your models") : Loc.T("Models");
        _moreTitle.Text = Loc.T("More models");
        // A row can only be in one place, so both lists let go before they are filled.
        if (!_here.Children.SequenceEqual(first) || !_more.Children.SequenceEqual([_fold, .. second]))
        {
            _here.Children.Clear(); _more.Children.Clear();
            foreach (var row in first) _here.Children.Add(row);
            foreach (var row in second.Prepend(_fold)) _more.Children.Add(row);
        }
        for (var index = 0; index < first.Length; index++) ((PluginModelRow)first[index]).Divided = index > 0;
        for (var index = 0; index < second.Length; index++) ((PluginModelRow)second[index]).Divided = index > 0 || Folds;
        _here.Visibility = first.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _more.Visibility = second.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _moreTitle.Visibility = second.Length > 0 && !Folds ? Visibility.Visible : Visibility.Collapsed;
        _more.Margin = new Thickness(0, Folds ? 6 : 0, 0, 0);
        Fold();
        if (focused is null || Look.HasFocus(focused)) return;
        UpdateLayout();
        focused.First.Focus(FocusState.Programmatic);
    }

    private void Fold()
    {
        _fold.Visibility = Folds ? Visibility.Visible : Visibility.Collapsed;
        var open = !Folds || Unfolded;
        foreach (var row in _rows) row.Row.Visibility = row.Here || open || Rest == _rows.Length ? Visibility.Visible : Visibility.Collapsed;
        if (!Folds) return;
        _fold.Title = Loc.T("{0} more models to download", Rest);
        _fold.Arrow = open ? "chevron-up" : "chevron-down";
        Look.SetStatus(_fold, open ? Loc.T("Expanded") : Loc.T("Collapsed"));
    }

    private static TextBlock Heading()
    {
        var title = Look.Text("", 16);
        title.FontWeight = FontWeights.SemiBold; title.Margin = new Thickness(2, 0, 0, 0); title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        return title;
    }
}
