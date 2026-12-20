using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace Pogo.WindowsClient;

// Recovery is observation-only. Never activate a candidate from z-order,
// authorize a point on an unbound desktop or replay an input on a new view.
internal static class LocalForeground
{
    internal static string Reason(WindowStatus status, bool changed) => status switch
    {
        WindowStatus.Sensitive => "sensitive",
        WindowStatus.Protected => "protected",
        WindowStatus.OtherSession => "other_session",
        WindowStatus.OtherUser => "other_user",
        WindowStatus.Elevated => "elevated",
        WindowStatus.ViewOnly or WindowStatus.Blocked => "view_only",
        _ when changed => "changed",
        WindowStatus.NoForeground => "no_foreground",
        WindowStatus.Hidden => "hidden",
        WindowStatus.OwnProcess => "own_process",
        WindowStatus.Unavailable => "unavailable",
        _ => "unknown"
    };

    internal static bool Transient(string reason) =>
        reason is "no_foreground" or "hidden" or "own_process" or "changed" or "unavailable";

    // Only after an unbound read. Poll identities, not pixels. A stable
    // normal first shot has zero additional delay. Return false on persistent
    // no-foreground so we can use its existing read-only overview.
    internal static bool Settled(string reason, Action check, Func<bool> interrupted, CancellationToken stop)
    {
        ScreenWindow? previous=null;
        bool transition=reason is "changed" or "unavailable";
        for (int i=0; i<8; i++)
        {
            check();
            if (interrupted()) return false;
            var current=ScreenWindow.Current(out var status);
            if (current!=null && current.Same(previous)) return true;
            if (current==null && !Transient(Reason(status,false))) return true;
            transition |= current!=null || Reason(status,false)!=reason;
            previous=current;
            if (i<7 && stop.WaitHandle.WaitOne(40)) stop.ThrowIfCancellationRequested();
        }
        // A changed view needs replacement even if Windows settled on an
        // empty desktop. A survey with unavailable bounds may also recover.
        return transition;
    }

    // All coordinates are physical on the badge's current display. A small
    // control beneath it can justify one move. Large background panels cannot.
    internal static Rectangle? Avoid(Rectangle work, Rectangle badge, Point cursor, ScreenRegion[] controls)
    {
        if (badge.Width<=0 || badge.Height<=0 || !work.Contains(badge)) return null;
        bool Overlaps(ScreenRegion r, Rectangle b) => r.X<b.Right && r.Y<b.Bottom &&
            (long)r.X+r.W>b.Left && (long)r.Y+r.H>b.Top;
        if (!controls.Any(r=>r.W<=badge.Width*10 && r.H<=badge.Height*3 && Overlaps(r,badge))) return null;
        int gap=Math.Max(6,badge.Width/4), dx=badge.Width+gap, dy=badge.Height+gap;
        foreach ((int x,int y) in new[] { (dx,0),(-dx,0),(0,dy),(0,-dy),(2*dx,0),(-2*dx,0),
            (dx,dy),(-dx,dy),(dx,-dy),(-dx,-dy),(0,2*dy),(0,-2*dy) })
        {
            var target=badge;
            target.Offset(x,y);
            var area=Rectangle.Inflate(target,gap,gap);
            if (work.Contains(area) && !area.Contains(cursor) && !controls.Any(r=>Overlaps(r,area)))
                return target;
        }
        return null;
    }
}
