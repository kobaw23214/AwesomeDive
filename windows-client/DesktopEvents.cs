using System;
using System.Runtime.InteropServices;
using System.Threading;
#if WINDOWS
using System.Collections.Generic;
using System.Windows.Automation;
#endif

namespace Pogo.WindowsClient;

// Layout shared with the Rust selector. Coordinates stay in physical desktop
// pixels, including negative coordinates on monitors left of the primary.
[StructLayout(LayoutKind.Sequential)]
internal struct DesktopHint
{
    internal const uint Focus = 1, State = 2, Layout = 3, Popup = 4, Overflow = 5;
    public int X, Y, Width, Height;
    public uint Kind;

    internal static DesktopHint FromBounds(uint kind, double x, double y, double width, double height)
    {
        double left = Math.Floor(x), top = Math.Floor(y);
        double right = Math.Ceiling(x + width), bottom = Math.Ceiling(y + height);
        if (!(width > 0 && height > 0 && left >= int.MinValue && top >= int.MinValue &&
            right <= int.MaxValue && bottom <= int.MaxValue &&
            right - left is > 0 and <= int.MaxValue && bottom - top is > 0 and <= int.MaxValue))
            return new() { Kind = kind }; // unknown geometry, never a guessed screen location
        return new() { Kind = kind, X = (int)left, Y = (int)top, Width = (int)(right - left), Height = (int)(bottom - top) };
    }
}

// Event handlers and the frame thread exchange only value types. All provider
// calls are outside the queue lock. A busy handler cannot stall sampling.
internal sealed class DesktopHintQueue
{
    private readonly DesktopHint[] items = new DesktopHint[64];
    private int count;
    private bool overflow, closed;

    // On bursts protect the latest focus and popup hints from layout noise.
    private static int Priority(uint kind) => kind switch
    {
        DesktopHint.Focus => 3, DesktopHint.Popup => 2, DesktopHint.State => 1, _ => 0
    };

    internal void Post(int pid, bool password, DesktopHint hint)
    {
        if (pid <= 0 || pid == Environment.ProcessId || password) return;
        lock (items)
        {
            if (closed) return;
            int slot = count;
            for (int i = 0; i < count; i++)
            {
                var old = items[i];
                if (old.Kind == hint.Kind && (hint.Kind == DesktopHint.Focus ||
                    (old.X == hint.X && old.Y == hint.Y && old.Width == hint.Width && old.Height == hint.Height)))
                {
                    items[i] = hint;
                    return;
                }
                if (slot == count && Priority(old.Kind) <= Priority(hint.Kind)) slot = i;
            }
            if (count == items.Length)
            {
                overflow = true;
                if (slot == count) return;
            }
            else count++;
            Array.Copy(items, slot, items, slot + 1, count - slot - 1);
            items[slot] = hint;
        }
    }

    internal int Drain(DesktopHint[] output)
    {
        if (output.Length == 0 || !Monitor.TryEnter(items)) return 0;
        try
        {
            bool truncated = overflow || count > output.Length;
            int n = Math.Min(count, output.Length - (truncated ? 1 : 0));
            Array.Copy(items, output, n);
            if (truncated) output[n++] = new() { Kind = DesktopHint.Overflow };
            Array.Clear(items, 0, count);
            count = 0;
            overflow = false;
            return n;
        }
        finally { Monitor.Exit(items); }
    }

    internal void Close()
    {
        lock (items)
        {
            closed = true;
            Array.Clear(items);
            count = 0;
            overflow = false;
        }
    }
}

#if WINDOWS
// Desktop lab and scoped realtime sensor. This listener neither grants access nor
// performs actions. No live UIA reference leaves the subscription/callback.
internal sealed class DesktopEvents : IDisposable
{
    // A new surface can start before a slow provider finishes detaching
    // the previous one. UIA registrations must never overlap in this process.
    private static readonly object SubscriptionLane = new();
    private readonly DesktopHintQueue hints = new();
    private readonly object lifetime = new();
    private volatile bool closed, available;
    internal bool Available => available;

    private readonly int? targetPid;
    internal DesktopEvents(int? targetPid = null)
    {
        this.targetPid = targetPid;
        var thread = new Thread(Listen) { Name = "Desktop UIA hints", IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    internal int Drain(DesktopHint[] output) => hints.Drain(output);

    private void Publish(object sender, uint kind)
    {
        if (!available || sender is not AutomationElement source) return;
        try
        {
            // Use the event's cache only, never query a disappearing or hung
            // provider. No names, text, key input, or ValuePattern values.
            var info = source.Cached;
            if (targetPid.HasValue && info.ProcessId != targetPid.Value) return;
            var r = info.BoundingRectangle;
            hints.Post(info.ProcessId, info.IsPassword, DesktopHint.FromBounds(kind, r.X, r.Y, r.Width, r.Height));
        }
        catch (Exception) { /* stale or incomplete provider data: pixel sampling continues */ }
    }

    private void Listen()
    {
        var remove = new Stack<Action>();
        if (!Monitor.TryEnter(SubscriptionLane, 1000)) return;
        try
        {
            if (closed) return;
            var root = AutomationElement.RootElement;
            var cache = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                TreeFilter = Automation.RawViewCondition,
                // Focus registration resolves the root under this cache.
                // WPF needs a live handle here, even for cached-only callbacks.
                AutomationElementMode = AutomationElementMode.Full
            };
            cache.Add(AutomationElement.ProcessIdProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsPasswordProperty);
            int registered = 0;
            void Register(Action add, Action undo)
            {
                if (closed) return;
                // WPF can attach a managed listener before native setup fails.
                remove.Push(undo);
                try { add(); registered++; }
                catch (Exception) { /* let independent subscriptions continue */ }
            }
            using (cache.Activate())
            {
                AutomationFocusChangedEventHandler focus = (sender, _) => Publish(sender, DesktopHint.Focus);
                Register(() => Automation.AddAutomationFocusChangedEventHandler(focus),
                    () => Automation.RemoveAutomationFocusChangedEventHandler(focus));

                if (closed) return;
                StructureChangedEventHandler layout = (sender, _) => Publish(sender, DesktopHint.Layout);
                Register(() => Automation.AddStructureChangedEventHandler(root, TreeScope.Subtree, layout),
                    () => Automation.RemoveStructureChangedEventHandler(root, layout));

                if (closed) return;
                AutomationPropertyChangedEventHandler property = (sender, e) =>
                    Publish(sender, e.Property == AutomationElement.BoundingRectangleProperty ||
                        e.Property == AutomationElement.IsOffscreenProperty ? DesktopHint.Layout : DesktopHint.State);
                Register(() => Automation.AddAutomationPropertyChangedEventHandler(root, TreeScope.Subtree, property,
                    AutomationElement.BoundingRectangleProperty, AutomationElement.IsOffscreenProperty,
                    AutomationElement.IsEnabledProperty, TogglePattern.ToggleStateProperty,
                    SelectionItemPattern.IsSelectedProperty, ExpandCollapsePattern.ExpandCollapseStateProperty),
                    () => Automation.RemoveAutomationPropertyChangedEventHandler(root, property));

                void Watch(AutomationEvent id, uint kind)
                {
                    if (closed) return;
                    AutomationEventHandler handler = (sender, _) => Publish(sender, kind);
                    Register(() => Automation.AddAutomationEventHandler(id, root, TreeScope.Subtree, handler),
                        () => Automation.RemoveAutomationEventHandler(id, root, handler));
                }

                Watch(WindowPattern.WindowOpenedEvent, DesktopHint.Popup);
                Watch(AutomationElement.MenuOpenedEvent, DesktopHint.Popup);
                Watch(TextPattern.TextChangedEvent, DesktopHint.State);
            }
            lock (lifetime)
            {
                if (closed) return;
                if (registered == 0) return;
                available = true;
                while (!closed) Monitor.Wait(lifetime);
            }
        }
        catch (Exception) { /* UIA is optional. Availability stays false if registration fails. */ }
        finally
        {
            available = false;
            // Unwind even a partial subscription, on the registering MTA.
            while (remove.TryPop(out var unsubscribe))
                try { unsubscribe(); }
                catch (Exception) { /* attempt the remaining handlers independently */ }
            Monitor.Exit(SubscriptionLane);
        }
    }

    public void Dispose()
    {
        // Never join a potentially blocked UIA provider on the frame thread.
        lock (lifetime)
        {
            available = false;
            closed = true;
            hints.Close();
            Monitor.PulseAll(lifetime);
        }
    }
}
#endif
