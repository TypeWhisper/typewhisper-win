using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>A button that opens something in place or in a flyout. Screen readers hear whether it is open.</summary>
internal sealed partial class DisclosureButton : Button
{
    private bool _open;

    internal DisclosureButton() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);

    internal bool IsOpen
    {
        get => _open;
        set
        {
            if (_open == value) return;
            _open = value;
            FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
                ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, State(!value), State(value));
        }
    }

    internal event Action? Pressed;

    protected override void OnTapped(Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) { base.OnTapped(e); e.Handled = true; }
    internal void Press() => Pressed?.Invoke();
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static ExpandCollapseState State(bool open) => open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    private sealed partial class Peer(DisclosureButton owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        public ExpandCollapseState ExpandCollapseState => State(owner.IsOpen);
        public void Expand() { if (!owner.IsOpen) owner.Press(); }
        public void Collapse() { if (owner.IsOpen) owner.Press(); }
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(pattern);
    }
}

/// <summary>One of several choices. Screen readers announce it as a radio button, or as a check box when several can be on.</summary>
internal sealed partial class ChoiceButton : Button
{
    private bool _selected;

    internal ChoiceButton(bool several)
    {
        Several = several;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    }

    internal bool Several { get; }

    internal bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            var peer = FrameworkElementAutomationPeer.FromElement(this);
            if (Several) peer?.RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty, State(!value), State(value));
            else peer?.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !value, value);
        }
    }

    internal event Action? Chosen;
    internal void Choose() => Chosen?.Invoke();

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static ToggleState State(bool on) => on ? ToggleState.On : ToggleState.Off;

    private sealed partial class Peer(ChoiceButton owner) : ButtonAutomationPeer(owner), ISelectionItemProvider, IToggleProvider
    {
        public bool IsSelected => owner.IsSelected;
        public IRawElementProviderSimple? SelectionContainer => null;
        public ToggleState ToggleState => State(owner.IsSelected);
        public void Select() => owner.Choose();
        public void AddToSelection() => owner.Choose();
        public void RemoveFromSelection() { }
        public void Toggle() => owner.Choose();
        protected override AutomationControlType GetAutomationControlTypeCore() => owner.Several ? AutomationControlType.CheckBox : AutomationControlType.RadioButton;
        protected override object GetPatternCore(PatternInterface pattern) => pattern switch
        {
            PatternInterface.Toggle when owner.Several => this,
            PatternInterface.SelectionItem when !owner.Several => this,
            PatternInterface.Toggle or PatternInterface.SelectionItem => null!,
            _ => base.GetPatternCore(pattern)
        };
    }
}

/// <summary>An entry of a list that leads to pages. Screen readers hear which one is open.</summary>
internal sealed partial class NavigationButton : Button
{
    private bool _selected;

    internal NavigationButton() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);

    internal bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !value, value);
        }
    }

    internal event Action? Chosen;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(NavigationButton owner) : ButtonAutomationPeer(owner), ISelectionItemProvider
    {
        public bool IsSelected => owner.IsSelected;
        public IRawElementProviderSimple? SelectionContainer => null;
        public void Select() => owner.Chosen?.Invoke();
        public void AddToSelection() => owner.Chosen?.Invoke();
        public void RemoveFromSelection() { }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.SelectionItem ? this : base.GetPatternCore(pattern);
    }
}
