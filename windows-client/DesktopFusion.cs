using System;

namespace Pogo.WindowsClient;

// Only a second explicit local + per-task opt-in can open the overview
// handle. Neither the desktop nor a cached tile supplies action coordinates.
internal sealed class DesktopFusion : IDisposable
{
    private readonly DesktopSampler sensor;
    private readonly DesktopEvents events;
    private readonly DesktopHint[] hints = new DesktopHint[64];
    private readonly Area target;
    private readonly GrantTrace trace;
    private long nextAudit;

    internal readonly bool Overview;
    private DesktopReport last;
    internal DesktopFusion(Area area, int pid, GrantTrace trace, bool overview = false)
    {
        target = area;
        this.trace = trace;
        Overview = overview;
        sensor = new DesktopSampler(overview);
        try
        {
            sensor.BindTarget(area.X, area.Y, area.Width, area.Height);
            events = new DesktopEvents(pid);
        }
        catch { sensor.Dispose(); throw; }
    }

    // Standalone tests cover negative monitor coordinates, straddling blocks,
    // clipping and stale/foreign events. Off-surface pixels cannot be selected.
    internal static bool Relevant(DesktopReport frame, ReadOnlySpan<byte> map, Area window)
    {
        if (frame.Reason == 0) return false;
        if ((frame.Reason & (1 | 8 | 128)) != 0) return true; // first, scoped UIA or overflow
        long x = (long)window.X - frame.X, y = (long)window.Y - frame.Y;
        long x0 = Math.Max(0,x), y0 = Math.Max(0,y);
        long x1 = Math.Min(frame.Width,x + window.Width), y1 = Math.Min(frame.Height,y + window.Height);
        if (x1 <= x0 || y1 <= y0) return false;
        for (int row = (int)(y0 / 64); row <= (y1 - 1) / 64; row++)
            for (int col = (int)(x0 / 64); col <= (x1 - 1) / 64; col++)
                if (map[checked(row * (int)frame.Columns + col)] is 1 or 4 or 5 or 6 or 7) return true;
        return false;
    }

    internal static bool Intersects(Area target, DesktopHint h) =>
        h.Width == 0 && h.Height == 0 ||
        (long)h.X + h.Width > target.X && h.X < (long)target.X + target.Width &&
        (long)h.Y + h.Height > target.Y && h.Y < (long)target.Y + target.Height;

    internal bool ShouldSample(bool requested, out bool semantic)
    {
        int n = events.Drain(hints);
        int accepted = 0;
        for (int i = 0; i < n; i++)
            if (Intersects(target, hints[i])) hints[accepted++] = hints[i];
        DesktopReport frame;
        try { frame = sensor.Poll(hints, accepted); }
        finally { Array.Clear(hints, 0, n); }
        last = frame;
        bool selected = Relevant(frame, sensor.Classification, target);
        semantic = selected && (frame.Reason & 8) != 0;
        long now = Environment.TickCount64;
        // Selected changes wake the bound window immediately. Explicit reads
        // and pre-action freshness checks never depend on the heuristic.
        // An audit also catches paint changes concealed by overlapping tiles.
        bool sample = requested || selected || now >= nextAudit;
        if (sample) nextAudit = now + 850;
        trace.Fusion(frame, events.Available, selected, sample, requested);
        return sample;
    }

    internal (int Width, int Height) OverviewSize() =>
        OverviewLayout.Fit(target.Width, target.Height, (int)last.Width, (int)last.Height);

    internal void Copy(int[] destination, int width, int height)
    {
        if (!Overview) throw new InvalidOperationException();
        sensor.CopyOverview(destination, width, height);
        trace.Overview();
    }

    public void Dispose()
    {
        events.Dispose();
        sensor.Dispose();
        Array.Clear(hints);
    }
}

// The target stays at (0,0) at native resolution. The right side is always
// context-only. Fail rather than omit or shrink the authorized target.
internal static class OverviewLayout
{
    internal const int Gap = 8;
    internal static (int Width, int Height) Fit(int w, int h, int sw, int sh)
    {
        if (w is <1 or >4096 || h is <1 or >4096 || sw is <1 or >16384 || sh is <1 or >16384)
            throw new InvalidOperationException();
        int room = Math.Min(4096, 4_000_000/h) - w - Gap;
        // Bound the context-only image independently of the native action
        // surface. Keep aspect ratio and never upscale the desktop.
        double scale = Math.Min(1.0, Math.Min(Math.Min(512, room)/(double)sw, 384.0/sh));
        int ow = (int)Math.Round(sw*scale), oh = (int)Math.Round(sh*scale);
        if (ow<1 || oh<1 || ow>room || (w+Gap+ow)*Math.Max(h,oh)>4_000_000)
            throw new InvalidOperationException();
        return (ow,oh);
    }
    internal static void Append(int[] canvas, int stride, int[] thumb, int width, int height)
    {
        for(int y=0;y<height;y++)
            Array.Copy(thumb, y*width, canvas, (y+1)*stride-width, width);
    }
}
