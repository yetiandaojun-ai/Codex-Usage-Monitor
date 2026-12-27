using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;

namespace UsageDesk;

// The chart has one navigable reading. Its name describes the graph, while
// Value reports the current point even if the client connects after a keypress.
sealed class ChartAutomationPeer(FrameworkElement chart, Func<string> read) :
    FrameworkElementAutomationPeer(chart), IValueProvider
{
    protected override string GetClassNameCore() => Owner.GetType().Name;
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;
    public override object? GetPattern(PatternInterface pattern) =>
        pattern == PatternInterface.Value ? this : base.GetPattern(pattern);

    public bool IsReadOnly => true;
    public string Value => read();
    public void SetValue(string value) => throw new InvalidOperationException();

    internal static void Update(FrameworkElement chart, ref string reading, string value, string instructions)
    {
        string oldValue = reading;
        string oldHelp = AutomationProperties.GetHelpText(chart);
        string help = instructions.Length == 0 ? value : value + "  " + instructions;
        reading = value;
        if (oldHelp != help)
            AutomationProperties.SetHelpText(chart, help);
        if (FromElement(chart) is not ChartAutomationPeer peer)
            return;
        if (oldHelp != help)
            peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.HelpTextProperty, oldHelp, help);
        if (oldValue == value)
            return;
        peer.RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, oldValue, value);
        // Do not interrupt another control for mouse hovers, background refreshes
        // or focus loss. Rapid arrow presses should announce the latest point.
        if (chart.IsKeyboardFocusWithin && ListenerExists(AutomationEvents.Notification))
            peer.RaiseNotificationEvent(AutomationNotificationKind.Other,
                AutomationNotificationProcessing.MostRecent, value, chart.GetType().Name);
    }
}
