using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace TypeWhisper.WinUI;

internal sealed record PriorityItem(string Id, string Name);

// Entries in order of priority, highest first. They can be dragged, moved with the arrow buttons and removed.
internal sealed class PriorityList
{
    private readonly ObservableCollection<PriorityRow> _rows = [];
    private readonly Func<string, string> _moveUpName, _moveDownName, _removeName;
    private IReadOnlyList<PriorityItem>? _shown;
    internal ListView View { get; }
    internal IReadOnlyList<PriorityItem> Items => [.. _rows.Select(row => row.Item)];
    // The user changed the entries. The owner saves Items and passes what is saved to SetItems.
    internal event Action? Changed;

    // The names of the row buttons for screen readers get the name of the entry.
    internal PriorityList(string name, Func<string, string> moveUpName, Func<string, string> moveDownName, Func<string, string> removeName)
    {
        _moveUpName = moveUpName; _moveDownName = moveDownName; _removeName = removeName;
        View = new ListView
        {
            Padding = (Thickness)Application.Current.Resources["VerticalScrollGutter"],
            ItemsSource = _rows, CanDragItems = true, CanReorderItems = true, AllowDrop = true,
            SelectionMode = ListViewSelectionMode.Single,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemContainerStyle = (Style)XamlReader.Load("""
                <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ListViewItem">
                  <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
                  <Setter Property="Padding" Value="0"/>
                  <Setter Property="Margin" Value="0,0,0,6"/>
                  <Setter Property="MinHeight" Value="42"/>
                  <Setter Property="CornerRadius" Value="8"/>
                  <Setter Property="UseSystemFocusVisuals" Value="True"/>
                  <Setter Property="Template">
                    <Setter.Value>
                      <ControlTemplate TargetType="ListViewItem">
                        <Grid>
                          <VisualStateManager.VisualStateGroups>
                            <VisualStateGroup x:Name="CommonStates">
                              <VisualState x:Name="Normal"/>
                              <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="RowSurface.Background" Value="{ThemeResource ElevatedBrush}"/></VisualState.Setters></VisualState>
                              <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="RowSurface.BorderBrush" Value="{ThemeResource AccentBrush}"/></VisualState.Setters></VisualState>
                              <VisualState x:Name="Selected"><VisualState.Setters><Setter Target="RowSurface.BorderBrush" Value="{ThemeResource AccentBrush}"/></VisualState.Setters></VisualState>
                              <VisualState x:Name="PointerOverSelected"><VisualState.Setters><Setter Target="RowSurface.Background" Value="{ThemeResource ElevatedBrush}"/><Setter Target="RowSurface.BorderBrush" Value="{ThemeResource AccentBrush}"/></VisualState.Setters></VisualState>
                              <VisualState x:Name="PressedSelected"><VisualState.Setters><Setter Target="RowSurface.BorderBrush" Value="{ThemeResource FocusBrush}"/></VisualState.Setters></VisualState>
                              <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="RowSurface.Opacity" Value="0.5"/></VisualState.Setters></VisualState>
                            </VisualStateGroup>
                          </VisualStateManager.VisualStateGroups>
                          <Border x:Name="RowSurface" Background="{ThemeResource InkBrush}" BorderBrush="{ThemeResource HairlineBrush}" BorderThickness="1" CornerRadius="8">
                            <ContentPresenter Content="{TemplateBinding Content}" ContentTemplate="{TemplateBinding ContentTemplate}" HorizontalContentAlignment="Stretch"/>
                          </Border>
                        </Grid>
                      </ControlTemplate>
                    </Setter.Value>
                  </Setter>
                </Style>
                """),
            ItemTemplate = (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:local="using:TypeWhisper.WinUI">
                  <Grid Padding="12,4,6,4" ColumnSpacing="10" MinHeight="42">
                    <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                    <TextBlock Text="≡" Width="20" TextAlignment="Center" VerticalAlignment="Center" Foreground="{StaticResource AccentBrush}" ToolTipService.ToolTip="{Binding DragTip}"/>
                    <TextBlock Grid.Column="1" Text="{Binding Name}" FontFamily="{StaticResource InterfaceFont}" FontSize="13" TextTrimming="CharacterEllipsis" VerticalAlignment="Center">
                      <ToolTipService.ToolTip><ToolTip Content="{Binding Name}" Style="{StaticResource HeatmapToolTipStyle}"/></ToolTipService.ToolTip>
                    </TextBlock>
                    <StackPanel Grid.Column="2" Orientation="Horizontal" Spacing="2">
                      <local:HandCursorButton Command="{Binding Up}" IsEnabled="{Binding CanMoveUp}" AutomationProperties.Name="{Binding MoveUpName}" ToolTipService.ToolTip="{Binding MoveUpTip}" Width="32" Height="32" Padding="0" HorizontalContentAlignment="Center" VerticalContentAlignment="Center" Style="{StaticResource MenuButtonStyle}"><FontIcon Glyph="&#xE74A;" FontSize="12"/></local:HandCursorButton>
                      <local:HandCursorButton Command="{Binding Down}" IsEnabled="{Binding CanMoveDown}" AutomationProperties.Name="{Binding MoveDownName}" ToolTipService.ToolTip="{Binding MoveDownTip}" Width="32" Height="32" Padding="0" HorizontalContentAlignment="Center" VerticalContentAlignment="Center" Style="{StaticResource MenuButtonStyle}"><FontIcon Glyph="&#xE74B;" FontSize="12"/></local:HandCursorButton>
                      <local:HandCursorButton Command="{Binding Remove}" AutomationProperties.Name="{Binding RemoveName}" ToolTipService.ToolTip="{Binding RemoveTip}" Width="32" Height="32" Padding="0" HorizontalContentAlignment="Center" VerticalContentAlignment="Center" Style="{StaticResource MenuButtonStyle}"><FontIcon Glyph="&#xE711;" FontSize="12"/></local:HandCursorButton>
                    </StackPanel>
                  </Grid>
                </DataTemplate>
                """)
        };
        AutomationProperties.SetName(View, name);
        View.DragItemsCompleted += (_, _) => Commit();
    }

    internal void SetItems(IReadOnlyList<PriorityItem> items)
    {
        // Unchanged entries keep their rows, and with them the focus and a drag in progress.
        if (_shown is not null && items.SequenceEqual(_shown)) return;
        _shown = items;
        _rows.Clear();
        foreach (var item in items)
        {
            var row = new PriorityRow(item, _rows.Count > 0, _rows.Count < items.Count - 1)
            { MoveUpName = _moveUpName(item.Name), MoveDownName = _moveDownName(item.Name), RemoveName = _removeName(item.Name) };
            row.Up = new ActionCommand(() => Move(row, -1)); row.Down = new ActionCommand(() => Move(row, 1));
            row.Remove = new ActionCommand(() => Remove(row));
            _rows.Add(row);
        }
    }

    private void Move(PriorityRow row, int offset)
    {
        var index = _rows.IndexOf(row);
        if (index < 0 || index + offset < 0 || index + offset >= _rows.Count) return;
        var focused = Look.HasFocus(View);
        _rows.Move(index, index + offset); Commit(); View.SelectedIndex = index + offset;
        if (focused) FocusRow(index + offset);
    }

    private void Remove(PriorityRow row)
    {
        var (index, focused) = (_rows.IndexOf(row), Look.HasFocus(View));
        _rows.Remove(row); Commit();
        if (focused) FocusRow(Math.Min(index, _rows.Count - 1));
    }

    // Saving replaces the rows, and with them the button that was pressed. The keyboard goes on at the entry.
    private void FocusRow(int index)
    {
        if (index < 0 || index >= _rows.Count) return;
        View.UpdateLayout();
        (View.ContainerFromIndex(index) as Control)?.Focus(FocusState.Programmatic);
    }

    // The rows no longer match what was shown, so the next SetItems replaces them, also after a failed save.
    private void Commit() { _shown = null; Changed?.Invoke(); }

    public sealed class PriorityRow(PriorityItem item, bool canMoveUp, bool canMoveDown)
    {
        internal PriorityItem Item => item;
        public string Name => item.Name;
        // Narrator calls the row by this.
        public override string ToString() => item.Name;
        public bool CanMoveUp => canMoveUp;
        public bool CanMoveDown => canMoveDown;
        public string DragTip => Loc.T("Drag to reorder");
        public string MoveUpName { get; init; } = "";
        public string MoveUpTip => Loc.T("Move up");
        public string MoveDownName { get; init; } = "";
        public string MoveDownTip => Loc.T("Move down");
        public string RemoveName { get; init; } = "";
        public string RemoveTip => Loc.T("Remove");
        public System.Windows.Input.ICommand Up { get; set; } = null!;
        public System.Windows.Input.ICommand Down { get; set; } = null!;
        public System.Windows.Input.ICommand Remove { get; set; } = null!;
    }
    private sealed class ActionCommand(Action action) : System.Windows.Input.ICommand
    {
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
