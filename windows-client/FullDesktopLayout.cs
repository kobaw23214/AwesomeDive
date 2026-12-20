using System;

namespace Pogo.WindowsClient;

// The virtual origin can lie left of or above the primary display. All
// desktop pixels are physical, including in mixed-DPI and rotated layouts.
internal readonly record struct ScreenRegion(int X, int Y, int W, int H)
{
    public ScreenRegion Clip(ScreenRegion bounds)
    {
        int x = Math.Max(X, bounds.X), y = Math.Max(Y, bounds.Y);
        long r = Math.Min((long)X + W, (long)bounds.X + bounds.W);
        long b = Math.Min((long)Y + H, (long)bounds.Y + bounds.H);
        if (r <= x || b <= y) throw new InvalidOperationException();
        return new(x, y, checked((int)(r - x)), checked((int)(b - y)));
    }
}

internal readonly record struct ScreenLayout(ScreenRegion Desktop, ScreenRegion Region, int Width, int Height)
{
    public static ScreenLayout Fit(ScreenRegion desktop, ScreenRegion? crop, int longest)
    {
        if (desktop.W is < 1 or > 16384 || desktop.H is < 1 or > 16384 || longest is < 1 or > 1920)
            throw new InvalidOperationException();
        var region = crop?.Clip(desktop) ?? desktop;
        double scale = Math.Min(1, Math.Min((double)longest / Math.Max(region.W,region.H),
            Math.Sqrt(2_095_000d / ((long)region.W * region.H))));
        int w = Math.Max(1, (int)Math.Round(region.W * scale));
        int h = Math.Max(1, (int)Math.Round(region.H * scale));
        return new(desktop, region, w, h);
    }

    public (int X, int Y) Physical(int x, int y)
    {
        if ((uint)x >= Width || (uint)y >= Height) throw new InvalidOperationException();
        return (Region.X + (x * 2 + 1) * Region.W / (2 * Width),
                Region.Y + (y * 2 + 1) * Region.H / (2 * Height));
    }

    public (int X, int Y) Absolute(int x, int y)
    {
        var p = Physical(x,y);
        return (((p.X - Desktop.X) * 2 + 1) * 32768 / Desktop.W,
                ((p.Y - Desktop.Y) * 2 + 1) * 32768 / Desktop.H);
    }

    public int[]? Bounds(ScreenRegion area)
    {
        int x = Math.Max(Region.X, area.X), y = Math.Max(Region.Y, area.Y);
        long r = Math.Min(Region.X + Region.W, (long)area.X + area.W);
        long b = Math.Min(Region.Y + Region.H, (long)area.Y + area.H);
        if (x >= r || y >= b) return null;
        int left = (x - Region.X) * Width / Region.W;
        int top = (y - Region.Y) * Height / Region.H;
        return [left, top, (int)(((r - Region.X) * Width + Region.W - 1) / Region.W) - left,
            (int)(((b - Region.Y) * Height + Region.H - 1) / Region.H) - top];
    }

    // Compare only the action target. Reject a visibly different button,
    // allow a blinking caret or a video elsewhere on the same monitor.
    internal bool Matches(int[] before, int[] now, int x, int y)
    {
        if (before.Length != Width * Height || now.Length != before.Length ||
            (uint)x >= Width || (uint)y >= Height) return false;
        int changes = 0, samples = 0;
        for (int j = Math.Max(0,y - 12); j <= Math.Min(Height - 1,y + 12); j++)
        for (int i = Math.Max(0,x - 20); i <= Math.Min(Width - 1,x + 20); i++)
        {
            int idx = j * Width + i;
            var a = before[idx];
            var b = now[idx];
            if (Math.Abs((a & 255) - (b & 255)) + Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255))
                + Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)) > 60) changes++;
            samples++;
        }
        return changes * 10 <= samples;
    }
}
