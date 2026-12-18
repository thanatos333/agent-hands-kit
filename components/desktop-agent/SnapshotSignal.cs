using System.Windows.Automation;

namespace DesktopAgent;

// Events are hints only. Every result still comes from a fresh delta scan.
// UIA providers can omit notifications or disappear while unregistering.
internal sealed class SnapshotSignal : IDisposable
{
    private static readonly object Registration = new();
    private static readonly SemaphoreSlim Slots = new(4);
    private readonly AutoResetEvent wake = new(false);
    private AutomationElement? root;
    private bool properties, structure, acquired;

    /// <summary>SPEC-3: lets a signal wait sleep on this signal together with
    /// other handles (WaitHandle.WaitAny). Consumption is the AutoResetEvent's.</summary>
    internal WaitHandle WakeHandle => wake;

    internal void Listen(nint hwnd)
    {
        if (!Slots.Wait(0)) return;
        acquired = true;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
            lock (Registration)
            {
                Automation.AddStructureChangedEventHandler(root, TreeScope.Subtree, Changed);
                structure = true;
                Automation.AddAutomationPropertyChangedEventHandler(root, TreeScope.Subtree, Changed,
                    AutomationElement.NameProperty, AutomationElement.IsEnabledProperty,
                    AutomationElement.BoundingRectangleProperty, AutomationElement.HasKeyboardFocusProperty,
                    ValuePattern.ValueProperty, TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty,
                    ExpandCollapsePattern.ExpandCollapseStateProperty);
                properties = true;
            }
        }
        catch (Exception) { /* timed scans remain active */ }
    }

    private void Changed(object sender, AutomationEventArgs args)
    {
        try { wake.Set(); } catch (ObjectDisposedException) { }
    }

    internal void Wait(int ms)
    {
        // Coalesce property storms to at most one extra scan per 16 ms.
        long start = Environment.TickCount64;
        if (wake.WaitOne(ms))
        {
            long remaining = Math.Min(16, ms) - (Environment.TickCount64 - start);
            if (remaining > 0) Thread.Sleep((int)remaining);
        }
    }

    public void Dispose()
    {
        lock (Registration)
        {
            if (properties)
                try { Automation.RemoveAutomationPropertyChangedEventHandler(root!, Changed); } catch (Exception) { }
            if (structure)
                try { Automation.RemoveStructureChangedEventHandler(root!, Changed); } catch (Exception) { }
        }
        wake.Dispose();
        if (acquired) Slots.Release();
    }
}
