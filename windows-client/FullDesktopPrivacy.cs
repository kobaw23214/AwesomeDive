using System;
using System.Collections.Generic;

namespace Pogo.WindowsClient;

// The virtual screen includes other applications and monitors. Check the
// visible top-level windows on BOTH sides of the pixel copy. Retain the
// union of the exclusion regions. Pixel isolation and input admission are
// separate: the operator can see a window without granting it any input.
internal sealed class FullDesktopPrivacy(bool collectLayers=false)
{
    private readonly HashSet<nint> excluded = [];
    private readonly HashSet<(nint Owner, ScreenRegion Area, bool Mask)> regions = [];
    private readonly HashSet<nint> masked = [];
    private readonly List<int[]> inputBounds = [];
    // A regular always-on-top window may obscure only part of a UIA label
    // without requiring a privacy mask. Keep both surveys' overlap checks.
    private readonly List<Native.RectI> overlays = [];
    // Z-order is local to one survey. Other visible windows can obscure
    // a launcher label even when neither window requires pixel redaction.
    internal ScreenLayer[] Layers { get; private set; } = [];
    internal void ReleaseLayers() => Layers=[];
    private bool knownStack = true;
    private bool knownInputBounds = true;
    internal bool Uncovered(ScreenRegion area) => knownStack &&
        !overlays.Exists(r => area.X < r.Right && area.Y < r.Bottom &&
            (long)area.X+area.W > r.Left && (long)area.Y+area.H > r.Top);
    internal int MaskedCount => masked.Count;
    internal int InputExcludedCount => excluded.Count;
    internal void ExcludeInput(nint hwnd) { if (hwnd!=0) excluded.Add(hwnd); }
    internal bool Excluded(nint hwnd) => excluded.Contains(hwnd);
    internal ScreenWindow.ElevatedIdentity? ElevatedForeground { get; private set; }

    internal ScreenWindow? Survey(out WindowStatus status)
    {
        ElevatedForeground=null;
        var foreground = ScreenWindow.Current(out status);
        var elevated = status==WindowStatus.Elevated ? ScreenWindow.ElevatedForeground() : null;
        // Only explicit capture protection or a known foreign user/session
        // warrants a pixel mask. A failed query for an input binding is not
        // an OS capture denial. DXGI refusal fails separately, before encoding.
        // A minimized or cloaked window (including another virtual desktop)
        // has no exposed pixels. An unclassified visible window does.
        const int Cloaked = 14; // DWMWA_CLOAKED
        ScreenRegion? cover=null;
        bool above=foreground!=null;
        List<ScreenLayer>? stack=collectLayers ? [] : null;
        bool complete = Native.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) ||
                    Native.DwmGetWindowAttribute(hwnd,Cloaked,out var hidden,sizeof(uint)) == 0 && hidden != 0)
                    return true;
                if (above && hwnd==foreground!.Handle) above=false;
                if (above && knownStack)
                {
                    if (overlays.Count>=128 || !Native.GetWindowRect(hwnd,out var overlay)) knownStack=false;
                    else overlays.Add(overlay);
                }
                var allowed=ScreenWindow.Read(hwnd,out var kind);
                if (stack!=null)
                {
                    if (stack.Count>=192 || !Native.GetWindowRect(hwnd,out var box)) stack=null;
                    else if (box.Right>box.Left && box.Bottom>box.Top)
                        stack.Add(new(allowed,new(box.Left,box.Top,box.Right-box.Left,box.Bottom-box.Top)));
                }
                if (allowed is { } window)
                {
                    // EnumWindows walks front to back. Never let a maximized
                    // background tool black out the usable foreground client.
                    if (window.Same(foreground) && !window.Shell) cover=ClientCover(hwnd);
                    return true;
                }
                if (kind==WindowStatus.Hidden) return true;
                excluded.Add(hwnd);
                bool mask=kind is WindowStatus.Protected or WindowStatus.OtherSession or WindowStatus.OtherUser;
                if (!Native.GetWindowRect(hwnd,out var r))
                {
                    if (!Native.IsWindowVisible(hwnd)) return true;
                    if (mask) return false;
                    // No safe hit area can be established behind this window.
                    knownInputBounds=false;
                    return true;
                }
                int width = checked(r.Right-r.Left), height = checked(r.Bottom-r.Top);
                if (width <= 0 || height <= 0) return true;
                var area=new ScreenRegion(r.Left,r.Top,width,height);
                Exclude(hwnd,area,cover,mask);
                if (kind==WindowStatus.Elevated && cover==null && elevated!=null &&
                    hwnd==elevated.Handle && area==elevated.Region)
                    ElevatedForeground=elevated;
                return regions.Count <= 256;
            }
            catch { return false; } // Never propagate an exception across the native callback.
        },0);
        Layers=stack?.ToArray() ?? [];
        if (above) knownStack=false;
        if (!complete) throw new DesktopReadException();
        if (!knownInputBounds && foreground!=null)
        {
            status=WindowStatus.Unavailable;
            excluded.Add(foreground.Handle);
            return null;
        }
        return foreground;
    }

    // Only the desktop worker can supply this handle. Its read-only overlay
    // remains stationary and non-interactive throughout an observation.
    // Protect the complete rectangle even when the z-order survey believes a
    // different window covers it. Reject a moved or unprotected surface.
    private ScreenRegion? pinned, pinnedBadge;
    internal void VerifyOverlay(nint hwnd)
    {
        if (hwnd == 0) return;
        if (!Native.GetWindowDisplayAffinity(hwnd, out uint affinity) || affinity != 0x11)
            throw new DesktopReadException(true);
        Pin(hwnd, ref pinned);
    }

    // Keep the local emergency stop visible to the user while removing
    // its pixels and hit area from observations. Only the worker can set
    // this handle, never a remote caller or an annotation payload.
    internal void VerifyLocalBadge(nint hwnd)
    {
        if (hwnd == 0) return;
        if (Native.GetWindowThreadProcessId(hwnd,out int pid) == 0 || pid != Environment.ProcessId)
            throw new DesktopReadException(true);
        Pin(hwnd, ref pinnedBadge);
    }

    private void Pin(nint hwnd, ref ScreenRegion? rect)
    {
        if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) ||
            !Native.GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top)
            throw new DesktopReadException(true);
        var area = new ScreenRegion(r.Left, r.Top, checked(r.Right - r.Left), checked(r.Bottom - r.Top));
        if (rect is { } expected && expected != area) throw new DesktopReadException(true);
        rect = area;
        excluded.Add(hwnd);
        Exclude(hwnd, area, null, true);
    }

    private static ScreenRegion? ClientCover(nint hwnd)
    {
        const int Transparent=0x20, Layered=0x80000, NoRedirection=0x200000;
        Native.Pt origin=new();
        if ((Native.GetWindowLong(hwnd,-20) & (Transparent|Layered|NoRedirection))!=0 ||
            !Native.GetClientRect(hwnd,out var r) || !Native.ClientToScreen(hwnd,ref origin) ||
            r.Right<=32 || r.Bottom<=32) return null;
        // Stay inside the client, away from the rounded corners and frame.
        return new(origin.X+16,origin.Y+16,r.Right-32,r.Bottom-32);
    }

    private void Exclude(nint owner,ScreenRegion area,ScreenRegion? cover,bool mask)
    {
        void Add(ScreenRegion r) => regions.Add((owner,r,mask));
        if (cover is not { } c) { Add(area); return; }
        int left=Math.Max(area.X,c.X), right=Math.Min(area.X+area.W,c.X+c.W);
        int top=Math.Max(area.Y,c.Y), bottom=Math.Min(area.Y+area.H,c.Y+c.H);
        if (left>=right || top>=bottom) { Add(area); return; }
        if (area.Y<top) Add(new(area.X,area.Y,area.W,top-area.Y));
        if (area.Y+area.H>bottom) Add(new(area.X,bottom,area.W,area.Y+area.H-bottom));
        if (area.X<left) Add(new(area.X,top,left-area.X,bottom-top));
        if (area.X+area.W>right) Add(new(right,top,area.X+area.W-right,bottom-top));
    }

    internal void Redact(FullDesktopCapture.Picture frame)
    {
        var layout = frame.Layout;
        inputBounds.Clear();
        masked.Clear();
        foreach (var (owner,rect,mask) in regions)
        {
            if (layout.Bounds(rect) is not { } bounds) continue;
            // Outward rounding plus a border for downsampling at the edges.
            int left = Math.Max(0,bounds[0]-1), top = Math.Max(0,bounds[1]-1);
            int right = Math.Min(layout.Width,bounds[0]+bounds[2]+1);
            int bottom = Math.Min(layout.Height,bounds[1]+bounds[3]+1);
            inputBounds.Add([left,top,right,bottom]);
            if (!mask) continue;
            masked.Add(owner);
            for (int row=top; row<bottom; row++)
                Array.Clear(frame.Pixels,row*layout.Width+left,right-left);
        }
    }

    // This includes readable but non-interactive windows. Neither a UIA
    // hint nor a spatial gesture may target controls behind an exclusion.
    internal bool Intersects(int x,int y,int width=1,int height=1) =>
        inputBounds.Exists(r => x < r[2] && y < r[3] && x+width > r[0] && y+height > r[1]);
}
