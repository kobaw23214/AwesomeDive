using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Pogo.WindowsClient;

// Status bar names are untrusted. Accept a whole, standalone item total,
// never a number embedded in a path, a selection, a size or arbitrary text.
internal sealed record DesktopStatusCount(int Count, ScreenRegion Region)
{
    private static readonly Regex Total = new(
        @"\A(?:共有? *|合计 *|total:? +)?(?<n>0|[1-9][0-9]{0,8}|[1-9][0-9]{0,2}(?:,[0-9]{3}){1,2})(?: *(?:个 *)?(?:项目|项|对象)| +items?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    internal static int? Parse(string? label)
    {
        if (label is not { Length: >0 and <=48 } || label.Contains('\n') || label.Contains('\r')) return null;
        var match=Total.Match(label.Replace('\u00a0',' ').Trim(' '));
        return match.Success && int.TryParse(match.Groups["n"].Value,NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture,out int n) ? n : null;
    }

    private static bool Contains(ScreenRegion outer,ScreenRegion inner) =>
        inner.W>0 && inner.H>0 && inner.X>=outer.X && inner.Y>=outer.Y &&
        (long)inner.X+inner.W<=(long)outer.X+outer.W && (long)inner.Y+inner.H<=(long)outer.Y+outer.H;

    internal static bool Visible(ScreenWindow foreground, ScreenLayout layout, FullDesktopPrivacy privacy, ScreenRegion area)
    {
        if (foreground.Region is not { } owner || !Contains(owner,area) || !Contains(layout.Region,area) ||
            !privacy.Uncovered(area) || layout.Bounds(area) is not { } b ||
            privacy.Intersects(b[0],b[1],b[2],b[3])) return false;
        return Native.GetAncestor(Native.WindowFromPoint(new(){X=area.X+area.W/2,Y=area.Y+area.H/2}),2)==foreground.Handle;
    }
}
