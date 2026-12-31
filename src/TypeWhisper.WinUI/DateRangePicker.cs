using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// A small source-owned calendar using the approved picker surface and buttons.
public sealed class DateRangePicker : UserControl
{
    private readonly HandCursorButton _button;
    private readonly Flyout _flyout;
    private readonly StackPanel _panel = new() { Width = 320, Spacing = 12 };
    private readonly StackPanel _calendar = new() { Spacing = 6 };
    private readonly TextBlock _message = Label("", 11);
    private TextBox _from = null!;
    private TextBox _to = null!;
    private HandCursorButton _apply = null!;
    private DateOnly _start, _end, _month;
    private bool _editingStart = true;
    internal bool IsOpen { get; private set; }
    internal event Action<DateOnly, DateOnly>? Applied;

    internal DateRangePicker(DateOnly start, DateOnly end, bool active)
    {
        _start = start; _end = end; _month = new(start.Year, start.Month, 1);
        _button = Button(active ? $"{Render(start)} – {Render(end)}" : Loc.T("Custom…"), () => _flyout!.ShowAt(_button!), active);
        AutomationProperties.SetName(_button, Loc.T("Choose custom date range"));
        if (active) Look.SetStatus(_button, (string)_button.Content);
        ToolTipService.SetToolTip(_button, Loc.T("Choose an inclusive start and end date"));
        _flyout = new Flyout { Content = new ScrollViewer { Padding = (Thickness)Application.Current.Resources["VerticalScrollGutter"], Content = _panel, MaxHeight = 540, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight, FlyoutPresenterStyle = (Style)Application.Current.Resources["RangeFlyoutStyle"] };
        _flyout.Opening += (_, _) => { IsOpen = true; Build(); };
        _flyout.Opened += (_, _) => { _from.Focus(FocusState.Programmatic); _from.SelectAll(); };
        _flyout.Closed += (_, _) => { IsOpen = false; _button.Focus(FocusState.Programmatic); };
        _panel.KeyDown += (_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape) { Close(); e.Handled = true; }
        };
        Unloaded += (_, _) => Close(); Content = _button;
    }
    internal void Close() => _flyout.Hide();
    // Dates follow the Windows regional format: Loc.Use switches only the UI culture, so CurrentCulture stays the user's own.
    private static CultureInfo Culture => CultureInfo.CurrentCulture;
    private static string Render(DateOnly date) => date.ToString("d", Culture);
    // Typed dates may also use ISO yyyy-MM-dd, which reads the same in every region.
    private static bool Parse(string text, out DateOnly date) =>
        DateOnly.TryParse(text.Trim(), Culture, DateTimeStyles.None, out date)
        || DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    // The regional pattern as users read it, such as DD.MM.YYYY; German spells the letters TT.MM.JJJJ.
    private static string Pattern()
    {
        var letters = Loc.T("DMY") is { Length: 3 } translated ? translated : "DMY";
        return string.Concat(Culture.DateTimeFormat.ShortDatePattern.Replace("'", "").Select(c => c switch { 'd' => letters[0], 'M' => letters[1], 'y' => letters[2], _ => c }));
    }
    private void Build()
    {
        _panel.Children.Clear(); _editingStart = true; _month = new(_start.Year, _start.Month, 1);
        _panel.Children.Add(Label(Loc.T("Custom date range"), 16));
        var fields = new Grid { ColumnSpacing = 12 }; fields.ColumnDefinitions.Add(new()); fields.ColumnDefinitions.Add(new());
        _from = Field(Loc.T("From"), _start, fields, 0); _to = Field(Loc.T("To"), _end, fields, 1); _panel.Children.Add(fields);
        _panel.Children.Add(Label(Loc.T("{0} · both dates are included", Pattern()), 11));
        _panel.Children.Add(_calendar); _panel.Children.Add(_message);
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Look.AnnounceChanges(_message);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        actions.Children.Add(Button(Loc.T("Cancel"), Close)); _apply = Button(Loc.T("Apply"), Apply, true); actions.Children.Add(_apply); _panel.Children.Add(actions);
        _from.TextChanged += (_, _) => Validate(); _to.TextChanged += (_, _) => Validate();
        _from.GotFocus += (_, _) => SelectField(true); _to.GotFocus += (_, _) => SelectField(false);
        Validate(); RenderCalendar();
    }
    private TextBox Field(string name, DateOnly date, Grid grid, int column)
    {
        var field = new StackPanel { Spacing = 6 }; field.Children.Add(Label(name, 12));
        // Room for the widest regional date, which some regions follow with a suffix, and for ISO yyyy-MM-dd.
        var input = new TextBox { Text = Render(date), MaxLength = Math.Max(10, Render(new DateOnly(2000, 12, 28)).Length), Height = 38, Padding = new Thickness(8), Style = (Style)Application.Current.Resources["SearchTextBoxStyle"], IsSpellCheckEnabled = false };
        AutomationProperties.SetName(input, Loc.T("{0} date as {1}", name, Pattern()));
        var border = new Border { Child = input, BorderThickness = new Thickness(1), BorderBrush = Brush("HairlineBrush"), CornerRadius = new CornerRadius(7), Background = Brush("InkBrush") };
        input.GotFocus += (_, _) => border.BorderBrush = Brush("FocusBrush"); input.LostFocus += (_, _) => border.BorderBrush = Brush("HairlineBrush");
        field.Children.Add(border); Grid.SetColumn(field, column); grid.Children.Add(field); return input;
    }
    private void SelectField(bool start)
    {
        _editingStart = start;
        if (Parse((start ? _from : _to).Text, out var date) && date.Year is >= 1900 and <= 2100) _month = new(date.Year, date.Month, 1);
        RenderCalendar();
    }
    private void Validate()
    {
        var valid = Parse(_from.Text, out var from) & Parse(_to.Text, out var to);
        var error = valid ? UsageData.ValidateRange(from, to) : Loc.T("Enter valid dates as {0} or YYYY-MM-DD.", Pattern());
        _message.Text = error ?? Loc.T("Select a date below or type it above."); _apply.IsEnabled = error is null;
    }
    private void Apply()
    {
        if (!Parse(_from.Text, out var start) || !Parse(_to.Text, out var end) || UsageData.ValidateRange(start, end) is not null) return;
        _start = start; _end = end; Close(); Applied?.Invoke(start, end);
    }
    // The calendar is drawn again, and with it the button that was pressed, so the new one gets the focus.
    private void Turn(int months)
    {
        _month = _month.AddMonths(months); RenderCalendar();
        var heading = ((Grid)_calendar.Children[0]).Children.OfType<HandCursorButton>().ToArray();
        var (pressed, other) = months < 0 ? (heading[0], heading[1]) : (heading[1], heading[0]);
        if (!pressed.Focus(FocusState.Programmatic)) other.Focus(FocusState.Programmatic);
    }
    private void RenderCalendar()
    {
        _calendar.Children.Clear();
        var heading = new Grid(); heading.ColumnDefinitions.Add(new() { Width = new GridLength(38) }); heading.ColumnDefinitions.Add(new()); heading.ColumnDefinitions.Add(new() { Width = new GridLength(38) });
        var previous = Button("‹", () => Turn(-1)); previous.IsEnabled = _month > new DateOnly(1900, 1, 1); AutomationProperties.SetName(previous, Loc.T("Previous month")); heading.Children.Add(previous);
        var title = Label(_month.ToString("Y", Culture), 13); title.VerticalAlignment = VerticalAlignment.Center; title.HorizontalAlignment = HorizontalAlignment.Center; Grid.SetColumn(title, 1); heading.Children.Add(title);
        var next = Button("›", () => Turn(1)); next.IsEnabled = _month < new DateOnly(2100, 12, 1); AutomationProperties.SetName(next, Loc.T("Next month")); Grid.SetColumn(next, 2); heading.Children.Add(next); _calendar.Children.Add(heading);
        _calendar.Children.Add(Label(_editingStart ? Loc.T("Selecting start date") : Loc.T("Selecting end date"), 11));
        var days = new Grid { ColumnSpacing = 3, RowSpacing = 3 };
        for (var col = 0; col < 7; col++) days.ColumnDefinitions.Add(new());
        for (var row = 0; row < 7; row++) days.RowDefinitions.Add(new() { Height = new GridLength(row == 0 ? 22 : 32) });
        var names = new[] { Loc.T("Mo"), Loc.T("Tu"), Loc.T("We"), Loc.T("Th"), Loc.T("Fr"), Loc.T("Sa"), Loc.T("Su") };
        for (var i = 0; i < 7; i++) { var dayName = Label(names[i], 10); dayName.HorizontalAlignment = HorizontalAlignment.Center; Grid.SetColumn(dayName, i); days.Children.Add(dayName); }
        var offset = ((int)_month.DayOfWeek + 6) % 7;
        Parse(_from.Text, out var start); Parse(_to.Text, out var end);
        for (var day = 1; day <= DateTime.DaysInMonth(_month.Year, _month.Month); day++)
        {
            var date = new DateOnly(_month.Year, _month.Month, day);
            var button = Button(day.ToString(), () =>
            {
                (_editingStart ? _from : _to).Text = Render(date);
                if (_editingStart) { _to.Focus(FocusState.Programmatic); _to.SelectAll(); return; }
                RenderCalendar(); Validate();
                if (!_apply.Focus(FocusState.Programmatic)) _to.Focus(FocusState.Programmatic);
            }, date == start || date == end);
            button.Padding = new Thickness(0); button.MinHeight = 28; button.MinWidth = 0; button.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (date > start && date < end) button.Background = Brush("ElevatedBrush");
            AutomationProperties.SetName(button, date.ToString("D", CultureInfo.CurrentCulture));
            Grid.SetRow(button, 1 + (offset + day - 1) / 7); Grid.SetColumn(button, (offset + day - 1) % 7); days.Children.Add(button);
        }
        _calendar.Children.Add(days);
    }
    private static HandCursorButton Button(string text, Action click, bool primary = false)
    {
        var button = new HandCursorButton { Content = text, Style = (Style)Application.Current.Resources[primary ? "PrimaryButtonStyle" : "SecondaryButtonStyle"] };
        button.Click += (_, _) => click(); return button;
    }
    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static TextBlock Label(string text, double size) => new() { Text = text, FontSize = size, Foreground = Brush(size <= 12 ? "MutedBrush" : "TextBrush"), TextWrapping = TextWrapping.Wrap };
}
