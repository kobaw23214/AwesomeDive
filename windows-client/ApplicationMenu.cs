using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Pogo.WindowsClient;

// The gateway can only invoke an opaque reference from the current menu.
// All actual destinations stay inside this grant in the local process.
internal sealed class ApplicationMenu<T> where T : class
{
    private readonly Dictionary<string, T?> refs = new();
    private long observed;
    private bool consumed;

    public void Invalidate() => refs.Clear();

    public DesktopObservation Observe(IReadOnlyList<(string Name, T Window)> windows, bool truncated, bool canLaunch)
    {
        Invalidate();
        if (consumed || windows.Count > 64) throw new InvalidOperationException();
        observed = Stopwatch.GetTimestamp();
        List<DesktopNode> nodes = [];
        void Offer(string label, T? target)
        {
            var id = Wire.Id();
            refs.Add(id, target);
            nodes.Add(new DesktopNode(id, "Button", label, ["invoke"]));
        }
        // A partial inventory cannot establish uniqueness. Even on a complete
        // list never let the caller guess among indistinguishable windows.
        if (!truncated)
            foreach (var w in windows)
                if (DesktopApp.ValidName(w.Name) &&
                    windows.Count(other => string.Equals(other.Name, w.Name, StringComparison.OrdinalIgnoreCase)) == 1)
                    Offer("focus:" + w.Name, w.Window);
        if (canLaunch) Offer("launch:notepad", null);
        return new DesktopObservation(nodes.ToArray(), truncated);
    }

    // A null target on success means exactly the fixed notepad launch.
    public bool Take(DesktopAction action, out T? target)
    {
        target = null;
        if (consumed) return false;
        consumed = true;
        bool ok = action.Kind == "invoke" && action.Text == null && action.Ref != null &&
            Stopwatch.GetElapsedTime(observed) < TimeSpan.FromSeconds(10) &&
            refs.TryGetValue(action.Ref, out target);
        Invalidate();
        return ok;
    }
}
