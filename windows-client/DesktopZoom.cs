using System;
using System.Collections.Generic;

namespace Pogo.WindowsClient;

// Regions are computed by the worker from the visible foreground. A model
// can request a short-lived reference, never pass an arbitrary crop or HWND.
internal sealed record DesktopZoom(string Label, ScreenRegion Window, ScreenRegion Region)
{
    private static readonly string[] Rows = ["top", "middle", "bottom"];
    private static readonly string[] Columns = ["left", "center", "right"];

    internal static IEnumerable<DesktopZoom> Regions(ScreenLayout view, ScreenRegion? foreground)
    {
        if (foreground is not { } frame || view.Bounds(frame)==null) yield break;
        var r=frame.Clip(view.Desktop);
        if (r.W<160 || r.H<120) yield break;
        // Two strips retain vertical context (e.g. indentation, a table's
        // row labels). Overlap the grid so that edge labels stay readable.
        if (r.W>=480)
        {
            int pane=Math.Clamp(r.W*3/10,300,r.W/2+60);
            yield return new("left pane",frame,new(r.X,r.Y,pane,r.H));
            yield return new("right pane",frame,new(r.X+r.W-pane,r.Y,pane,r.H));
        }
        int w=Math.Min(r.W,Math.Max(120,(r.W*42+99)/100));
        int h=Math.Min(r.H,Math.Max(96,(r.H*46+99)/100));
        for (int row=0;row<3;row++)
        for (int col=0;col<3;col++)
        {
            string name=row==1 && col==1 ? "center" : Rows[row]+" "+Columns[col];
            yield return new(name,frame,new(r.X+(r.W-w)*col/2,r.Y+(r.H-h)*row/2,w,h));
        }
    }

    // Prefer a fresh native crop to enlarging the earlier, downsampled
    // overview. Bound the magnification and the encoder's memory budget.
    internal static ScreenLayout Enlarge(ScreenLayout raw,int longest)
    {
        if (longest is <1 or >1920 || raw.Width!=raw.Region.W || raw.Height!=raw.Region.H)
            return raw;
        double scale=Math.Min(2,Math.Min((double)longest/Math.Max(raw.Width,raw.Height),
            Math.Sqrt(2_095_000d/((long)raw.Width*raw.Height))));
        if (scale<1.1) return raw;
        return raw with { Width=(int)(raw.Width*scale), Height=(int)(raw.Height*scale) };
    }

    // The exact same sampling transform is used for the action-time
    // comparison. Only call after masking excluded desktop pixels.
    internal static FullDesktopCapture.Picture Resample(FullDesktopCapture.Picture raw,ScreenLayout target)
    {
        var source=raw.Layout;
        if (target.Region!=source.Region || target.Desktop!=source.Desktop ||
            target.Width<source.Width || target.Height<source.Height ||
            target.Width>1920 || target.Height>1920 ||
            (long)target.Width*target.Height>2_095_000 ||
            target.Width>2*source.Width || target.Height>2*source.Height)
            throw new DesktopReadException();
        // Integer fixed-point axis weights. Clamp both outer edges so
        // interpolation never touches pixels outside the selected region.
        var columns=new (int lo,int hi,int weight)[target.Width];
        for(int x=0;x<columns.Length;x++) columns[x]=Axis(x,target.Width,source.Width);
        int[] pixels=new int[target.Width*target.Height];
        for(int y=0;y<target.Height;y++)
        {
            var (a,b,w)=Axis(y,target.Height,source.Height);
            int first=a*source.Width,second=b*source.Width;
            for(int x=0;x<target.Width;x++)
            {
                var (l,r,t)=columns[x];
                int top=Blend(raw.Pixels[first+l],raw.Pixels[first+r],t);
                int bottom=Blend(raw.Pixels[second+l],raw.Pixels[second+r],t);
                pixels[y*target.Width+x]=Blend(top,bottom,w);
            }
        }
        return new(target,pixels,raw.Revision,raw.Foreground,raw.ForegroundEpoch);
    }

    private static (int,int,int) Axis(int i,int count,int input)
    {
        int pos=Math.Clamp((2*i+1)*input*128/count-128,0,256*(input-1));
        return (pos>>8, Math.Min((pos>>8)+1,input-1), pos&255);
    }

    private static int Blend(int a,int b,int t)
    {
        const uint rb=0xff00ff,g=0xff00;
        uint x=(uint)a,y=(uint)b,w=(uint)t;
        return (int)((((x&rb)*(256-w)+(y&rb)*w)>>8 & rb) |
            (((x&g)*(256-w)+(y&g)*w)>>8 & g));
    }
}
