using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace Pogo.WindowsClient;

// UIA references stay on the MTA thread that read them. A fresh walk must
// resolve the same control and ancestry before any actuation.
internal sealed record DocumentAction(string Identity,
    Func<string?, Action, CancellationToken, ActionOutcome> Execute);
internal sealed record Element(string Key, string Label, string Role, string? Op,
    string AutomationId, System.Windows.Rect Bounds, AutomationElement Current, DocumentAction? Document = null,
    string? State = null, bool Focusable = false);
internal sealed record Tree(string WindowKey, List<Element> Elements, bool Truncated, bool ImageSafe);

internal static class UiProbe
{
    internal static Regex Secret => DocumentRules.Secret;
    private static readonly Regex HighRisk = new(
        "删除|移除|确认|确定|登录|退出|提交|安装|支付|汇款|购买|付款|上传|下载|发送|执行|运行|授权|清空|发布|导入|导出|转账|允许|命令|终端|脚本|地址栏|搜索|delete|remove|confirm|accept|install|submit|payment|purchase|send|upload|download|run|execute|authorize|allow|approve|publish|checkout|script|terminal|address|search|\\bok\\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Id() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private static string Runtime(AutomationElement el) => string.Join(".", el.GetRuntimeId());
    private static string Label(string s) => string.Concat(s.EnumerateRunes().Take(160));

    internal static bool StillMatches(Element item)
    {
        var p = item.Current.Current;
        if (p.IsPassword || p.AutomationId != item.AutomationId) return false;
        var name = p.Name ?? "";
        return item.Label == Label(name) && !Secret.IsMatch(name) && !HighRisk.IsMatch(name);
    }

    // A walk owns one request, not a cache of nodes. Fetch only properties
    // of the node being visited. Full keeps live references usable for the
    // separate hit, password, label and provider checks at dispatch time.
    private static CacheRequest ObservationCache()
    {
        var request = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        request.Add(AutomationElement.ProcessIdProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.AutomationIdProperty);
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.LabeledByProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.IsKeyboardFocusableProperty);
        return request;
    }

    internal static Tree Read(Target target, CancellationToken token, bool preview = false, bool genericOnly = false, bool readChoices = true)
    {
        token.ThrowIfCancellationRequested();
        target.Check(!preview);
        target.Fixture?.Mark("uia-root");
        var root = AutomationElement.FromHandle(target.Handle);
        target.Fixture?.Mark("uia-process");
        if (root.Current.ProcessId != target.Pid) throw new InvalidOperationException();
        var elements = new List<Element>();
        bool truncated = false, imageSafe = true;
        int visited = 0;
        var walker = TreeWalker.ControlViewWalker;
        var keys = new HashSet<string>();
        target.Fixture?.Mark("uia-runtime-id");
        string rootKey = Runtime(root);
        if (target.Fixture is { } fixture)
        {
            // Only the three controls created by RunFixture are reachable
            // in non-interactive sessions. Never walk other desktop windows.
            foreach (var id in new[] { "title", "save", "list" })
            {
                fixture.Mark("uia-find-" + id);
                var el = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
                if (el == null || el.Current.ProcessId != target.Pid || el.Current.IsPassword) throw new InvalidOperationException();
                fixture.Mark("uia-read-" + id);
                string name = id == "title" ? ((ValuePattern)el.GetCurrentPattern(ValuePattern.Pattern)).Current.Value : el.Current.Name;
                string op = id switch { "title" => "set_value", "save" => "invoke", _ => "scroll" };
                var role = el.Current.ControlType.ProgrammaticName.Split('.')[^1];
                elements.Add(new(rootKey + "/" + Runtime(el), Label(name), role, op, id, el.Current.BoundingRectangle, el));
            }
            target.Check();
            return new(rootKey, elements, false, true);
        }
        // Never fall back to a ribbon, search field or other tab if the
        // selected document can't be positively identified.
        if (!genericOnly)
        {
            if (target.IsExcel) return ExcelDocument.Read(target, root, rootKey, token, preview);
            if (target.IsNotepad) return NotepadDocument.Read(target, root, rootKey, token, preview);
        }
        var area = genericOnly ? Area.Read(target.Handle) : default;
        var client = new System.Windows.Rect(area.X, area.Y, area.Width, area.Height);
        var cache = genericOnly ? ObservationCache() : null;
        void Walk(AutomationElement parent, string lineage, int depth)
        {
            if (depth > 12) { truncated = true; return; }
            for (var e = cache == null ? walker.GetFirstChild(parent) : walker.GetFirstChild(parent, cache);
                 e != null; e = cache == null ? walker.GetNextSibling(e) : walker.GetNextSibling(e, cache))
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 512 || elements.Count >= 128) { truncated = true; return; }
                var p = cache == null ? e.Current : e.Cached;
                if (p.ProcessId != target.Pid || p.IsPassword) { imageSafe = false; continue; }
                if (p.IsOffscreen) continue;
                var bounds = p.BoundingRectangle;
                if (bounds.IsEmpty) continue;
                var type = p.ControlType;
                // Title bar, resize and system menu controls lie outside
                // the captured client area and must not become actions.
                if (genericOnly && (type == ControlType.TitleBar || !client.IntersectsWith(bounds))) continue;
                var aid = p.AutomationId ?? "";
                var name = p.Name ?? "";
                if (Secret.IsMatch(name) || Secret.IsMatch(aid) ||
                    (p.LabeledBy is { } by && (by.Current.IsPassword || Secret.IsMatch(by.Current.Name))))
                { imageSafe = false; continue; }
                if (type == ControlType.Window || type == ControlType.Document || type == ControlType.Custom)
                {
                    imageSafe = false;
                    continue;
                }
                string role = type.ProgrammaticName.Split('.')[^1];
                string label = Label(name);
                string key = lineage + "/" + Runtime(e) + ":" + role + ":" + aid;
                if (!keys.Add(key)) throw new InvalidOperationException();
                string? op = null, state = null;
                bool focusable = false;
                // During a safety-only walk a labeled node counts toward
                // the same limit with or without an action. Avoid fetching
                // its patterns. Unlabeled controls still need the full test.
                if ((!genericOnly || readChoices || label.Length == 0) &&
                    (!genericOnly || client.Contains(bounds)) &&
                    p.IsEnabled && !HighRisk.IsMatch(name) && !HighRisk.IsMatch(aid) &&
                    !string.IsNullOrWhiteSpace(name + aid))
                {
                    if (genericOnly && role is "CheckBox" or "ListItem" or "RadioButton")
                    {
                        if (readChoices && !string.IsNullOrWhiteSpace(name) && name == label)
                        {
                            state = ControlActions.Read(e, role, target.Pid);
                            if (state != null) op = "invoke";
                        }
                    }
                    else if (type == ControlType.Button && label.Length > 0 && e.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                        op = "invoke";
                    else if (type == ControlType.Edit && e.TryGetCurrentPattern(ValuePattern.Pattern, out var value)
                         && !((ValuePattern)value).Current.IsReadOnly)
                    {
                        op = "set_value";
                        focusable = genericOnly && p.IsKeyboardFocusable;
                    }
                    else if (e.TryGetCurrentPattern(ScrollPattern.Pattern, out var scroll) &&
                             ((ScrollPattern)scroll).Current.VerticallyScrollable) op = "scroll";
                }
                if (label.Length > 0 || op != null)
                    elements.Add(new(key, label, role, op, aid, bounds, e, State: state, Focusable: focusable));
                if (type != ControlType.Edit && type != ControlType.Button) Walk(e, key, depth + 1);
                if (truncated) return;
            }
        }
        Walk(root, rootKey, 0);
        target.Check(!preview);
        token.ThrowIfCancellationRequested();
        return new(rootKey, elements, truncated, imageSafe && !truncated);
    }

    // Capture only the window's own client surface. A failed or blank render
    // never falls back to a monitor grab. No image is written to a file.
    internal static Screenshot Capture(Target target, Area area, CancellationToken token)
    {
        target.Check();
        token.ThrowIfCancellationRequested();
        if (target.Fixture != null) return target.Fixture.Render(token);
        int width = area.Width, height = area.Height;
        if (width > 4096 || height > 4096 || (long)width * height > 4_000_000)
            throw new InvalidOperationException();
        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var drawing = Graphics.FromImage(bitmap))
        {
            nint dc = drawing.GetHdc();
            try
            {
                if (!Native.PrintWindow(target.Handle, dc, 3)) throw new InvalidOperationException();
            }
            finally { drawing.ReleaseHdc(dc); }
        }
        target.Check();
        if (area != Area.Read(target.Handle)) throw new InvalidOperationException();
        var first = bitmap.GetPixel(0, 0);
        bool varied = false;
        for (int y = 0; !varied && y < height; y += 8)
            for (int x = 0; x < width; x += 8)
                if (bitmap.GetPixel(x, y) != first) { varied = true; break; }
        if (!varied) throw new InvalidOperationException();
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        token.ThrowIfCancellationRequested();
        if (png.Length > 2 * 1024 * 1024) throw new InvalidOperationException();
        return new(png.ToArray(), width, height, Id());
    }

    internal static bool Hit(Target target, Element item, Native.Pt point)
    {
        if (!item.Bounds.Contains(point.X, point.Y)) return false;
        nint window = Native.WindowFromPoint(point);
        if (window == 0 || Native.GetAncestor(window, 2) != target.Handle) return false;
        var hit = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
        for (int n = 0; n < 5 && hit != null && hit.Current.ProcessId == target.Pid; n++)
        {
            if (hit.Current.IsPassword) return false;
            if (Automation.Compare(hit, item.Current)) return true;
            hit = TreeWalker.ControlViewWalker.GetParent(hit);
        }
        return false;
    }
}
