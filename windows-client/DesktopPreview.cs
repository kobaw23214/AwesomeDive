using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pogo.WindowsClient;

internal sealed partial class ControlledDesktop : IPreviewSource
{
    public IPreviewFrames OpenPreview(string principal,CancellationToken token)
    {
        var consent=Foreground;
        if (SelfTest || ui==null || consent==null || !ConnectedAccess || consent.Principal!=principal ||
            token.IsCancellationRequested || !ui.CanAccessConsole()) throw new InvalidOperationException();
        object owner=new();
        bool Allowed()=>!token.IsCancellationRequested && ReferenceEquals(Foreground,consent) && ConnectedAccess &&
            ui.SharingPreview(owner) && ui.CanAccessConsole();
        try
        {
            ui.BeginPreview(owner,token);
            if (!Allowed()) throw new InvalidOperationException();
            return new PreviewPipe(Allowed,()=>ui.EndPreview(owner),token);
        }
        catch { ui.EndPreview(owner); throw; }
    }
}

// One private sensor owned by the preview writer's dedicated thread. No
// lease, UI Automation, desktop event hooks, screenshot persistence or audio.
internal sealed class DesktopPreview(Func<bool> allowed,Action onClose) : IPreviewFrames
{
    private readonly DesktopSampler sampler=new(full:true);
    private static readonly ImageCodecInfo jpeg=ImageCodecInfo.GetImageEncoders().Single(x=>x.FormatID==ImageFormat.Jpeg.Guid);
    private readonly MemoryStream encoded=new(256*1024);
    private int[] pixels=[];
    public bool Authorized=>allowed();

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { internal int Size,Flags; internal nint Cursor; internal Native.Pt Position; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);

    private static void Pointer(Bitmap bitmap,ScreenLayout layout,FullDesktopPrivacy privacy)
    {
        CursorInfo cursor=new(){Size=Marshal.SizeOf<CursorInfo>()};
        if (!GetCursorInfo(ref cursor) || cursor.Flags!=1) return;
        var b=layout.Bounds(new ScreenRegion(cursor.Position.X,cursor.Position.Y,1,1));
        if (b==null || privacy.Intersects(b[0],b[1])) return;
        // A fixed pointer shows position only. Never copy a custom cursor
        // bitmap or change the operator's cursor, focus or input state.
        using var g=Graphics.FromImage(bitmap);
        g.TranslateTransform(b[0],b[1]);
        Point[] points=[new(0,0),new(1,17),new(5,13),new(8,19),new(11,17),new(8,11),new(14,11)];
        g.FillPolygon(Brushes.Black,points);
        g.DrawPolygon(Pens.White,points);
    }

    public ReadOnlyMemory<byte> Capture(PreviewOptions options)
    {
        if (!Authorized) throw new InvalidOperationException();
        var privacy=new FullDesktopPrivacy();
        privacy.Survey(out _);
        var f=sampler.Poll([],0);
        var desktop=new ScreenRegion(f.X,f.Y,(int)f.Width,(int)f.Height);
        var (w,h)=options.Size(desktop.W,desktop.H);
        var layout=new ScreenLayout(desktop,desktop,w,h);
        if (pixels.Length!=w*h) pixels=new int[w*h];
        using var picture=new FullDesktopCapture.Picture(layout,pixels,0);
        if (!Authorized) throw new InvalidOperationException();
        sampler.CopyPreview(pixels,w,h,desktop.W,desktop.H);
        privacy.Survey(out _);
        privacy.Redact(picture);
        if (!Authorized) throw new InvalidOperationException();
        var pin=GCHandle.Alloc(pixels,GCHandleType.Pinned);
        try
        {
            using var bitmap=new Bitmap(w,h,w*4,PixelFormat.Format32bppRgb,pin.AddrOfPinnedObject());
            Pointer(bitmap,layout,privacy);
            using var parameters=new EncoderParameters(1);
            parameters.Param[0]=new EncoderParameter(Encoder.Quality,(long)options.Quality);
            encoded.SetLength(0);
            bitmap.Save(encoded,jpeg,parameters);
            if (encoded.Length>PreviewOptions.MaxBytes) throw new InvalidOperationException();
            return encoded.GetBuffer().AsMemory(0,(int)encoded.Length);
        }
        finally { pin.Free(); }
    }

    public void Dispose()
    {
        try
        {
            Array.Clear(pixels);
            Array.Clear(encoded.GetBuffer());
            encoded.Dispose();
            sampler.Dispose();
        }
        finally { onClose(); }
    }
}
