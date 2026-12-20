using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace Pogo.WindowsClient;

// WinUI Notepad exposes the filename, not the full path. The only writer
// is Notepad's selected tab. A manually chosen file is a readback witness.
// A foreground grant never accesses the filesystem, even to verify Save.
internal static class NotepadDocument
{
    private const int MaxBytes = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly ActionOutcome Denied = new("not_executed");
    private static readonly ActionOutcome Unconfirmed = new("dispatched");

    // A Target is created locally for each approval and never shared across
    // grants. Keep hashes, not file contents or UIA objects, between checks.
    private sealed class Binding(string identity, string fileName, string original)
    {
        internal readonly string Identity = identity;
        internal readonly string FileName = fileName;
        internal string Saved = original;
        internal string Expected = original;
    }

    private static readonly ConditionalWeakTable<Target, Binding> Bindings = new();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(nint process, ref uint size, StringBuilder name);

    internal static void CheckApp(Target target)
    {
        using var process = Process.GetProcessById(target.Pid);
        uint size = 128;
        var family = new StringBuilder((int)size);
        if (Native.Class(target.Handle) != "Notepad" ||
            !process.ProcessName.Equals("Notepad", StringComparison.OrdinalIgnoreCase) ||
            GetPackageFamilyName(process.Handle, ref size, family) != 0 ||
            family.ToString() != "Microsoft.WindowsNotepad_8wekyb3d8bbwe")
            throw new InvalidOperationException();
    }

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text.ReplaceLineEndings("\n"))));

    private static string BodyDigest(ValuePattern value)
    {
        var text = value.Current.Value;
        if (text.Length > MaxBytes || Utf8.GetByteCount(text) > MaxBytes ||
            text.Contains('\0') || UiProbe.Secret.IsMatch(text)) throw new InvalidOperationException();
        return Digest(text);
    }

    private static string ReadDisk(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path[2..].Contains(':') ||
            !path.Equals(Path.GetFullPath(path), StringComparison.Ordinal) ||
            !Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed ||
            (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly |
                FileAttributes.System | FileAttributes.Hidden | FileAttributes.Offline)) != 0)
            throw new InvalidOperationException();
        for (var dir = Directory.GetParent(path); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (length > MaxBytes) throw new InvalidOperationException();
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidOperationException();
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[Encoding.UTF8.Preamble.Length..];
        string text = Utf8.GetString(span);
        if (text.Contains('\0') || UiProbe.Secret.IsMatch(text)) throw new InvalidOperationException();
        return Digest(text);
    }

    private static bool Visible(AutomationElement el, Target target)
    {
        var p = el.Current;
        return p.ProcessId == target.Pid && !p.IsOffscreen && !p.IsPassword && p.IsEnabled &&
            !p.BoundingRectangle.IsEmpty;
    }

    private static AutomationElement[] Find(AutomationElement root, ControlType type) =>
        root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type))
            .Cast<AutomationElement>().ToArray();

    private static bool SameTab(Target target, AutomationElement tab, string fileName, bool requireClean = false) =>
        Visible(tab, target) && tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection) &&
        ((SelectionItemPattern)selection).Current.IsSelected &&
        DocumentRules.MatchesTitle(fileName, Native.Caption(target.Handle), tab.Current.Name, requireClean);

    internal static Tree Read(Target target, AutomationElement root, string rootKey, CancellationToken token, bool preview = false)
    {
        token.ThrowIfCancellationRequested();
        CheckApp(target);
        bool foreground = target.ForegroundAccess;
        string? path = foreground ? null : target.NotepadPath ?? throw new InvalidOperationException();
        if (foreground) target.Check();
        Bindings.TryGetValue(target, out var previous);
        if (!preview && previous == null) throw new InvalidOperationException();
        var tab = Find(root, ControlType.TabItem).Single(e =>
            e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection) &&
            ((SelectionItemPattern)selection).Current.IsSelected);
        string fileName = path != null ? Path.GetFileName(path) : !preview ? previous!.FileName :
            DocumentRules.ForegroundName(Native.Caption(target.Handle), tab.Current.Name) ?? throw new InvalidOperationException();
        if (!SameTab(target, tab, fileName, requireClean: preview))
            throw new InvalidOperationException();
        var doc = Find(root, ControlType.Document).Single(e => Visible(e, target));
        nint hwnd = doc.Current.NativeWindowHandle;
        if (hwnd == 0 || Native.GetAncestor(hwnd, 2) != target.Handle || Native.Class(hwnd) != "RichEditD2DPT" ||
            Native.GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid != target.Pid)
            throw new InvalidOperationException();
        var value = (ValuePattern)doc.GetCurrentPattern(ValuePattern.Pattern);
        string identity = rootKey + "/notepad/" + string.Join(".", tab.GetRuntimeId()) + "/" + hwnd +
            (path == null ? "/foreground/" + Digest(fileName) : "/file/" + Digest(path));
        if (!preview && previous!.Identity != identity) throw new InvalidOperationException();
        string expected = BodyDigest(value);
        string saved = path != null ? ReadDisk(path) : preview ? expected : previous!.Saved;
        bool TabState(bool clean) => !foreground ||
            DocumentRules.ForegroundTab(fileName, Native.Caption(target.Handle), tab.Current.Name, clean);
        if (!TabState(expected == saved)) throw new InvalidOperationException();
        if (preview)
        {
            if (value.Current.IsReadOnly || expected != saved) throw new InvalidOperationException();
            Bindings.AddOrUpdate(target, new Binding(identity, fileName, saved));
        }
        if (!Bindings.TryGetValue(target, out var binding) || binding.Identity != identity ||
            binding.Expected != expected || binding.Saved != saved || value.Current.IsReadOnly)
            throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();

        bool Unchanged() => SameTab(target, tab, fileName) && TabState(expected == saved) && Visible(doc, target) &&
            doc.Current.NativeWindowHandle == hwnd && Native.GetAncestor(hwnd, 2) == target.Handle &&
            !value.Current.IsReadOnly && BodyDigest(value) == expected && (path == null || ReadDisk(path) == saved);

        ActionOutcome Edit(string? text, Action finalCheck, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 || text.Any(char.IsControl) ||
                UiProbe.Secret.IsMatch(text) || expected != saved || !Unchanged() ||
                !SameTab(target, tab, fileName, requireClean: true)) return Denied;
            var next = Digest(text);
            if (next == expected) return Denied;
            finalCheck();
            ct.ThrowIfCancellationRequested();
            value.SetValue(text);
            if (!SameTab(target, tab, fileName) || !Visible(doc, target) || value.Current.Value != text)
                return Unconfirmed;
            binding.Expected = next;
            return new("verified", "ui_state");
        }

        ActionOutcome Save(string? text, Action finalCheck, CancellationToken ct)
        {
            if (text != null || expected == saved || !Unchanged()) return Denied;
            var file = Find(root, ControlType.MenuItem).SingleOrDefault(m => Visible(m, target) &&
                m.Current.AutomationId == "File" && m.Current.Name is "文件" or "File");
            if (file == null || !file.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var menu) ||
                ((ExpandCollapsePattern)menu).Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
                return Denied;
            finalCheck();
            ct.ThrowIfCancellationRequested();
            ((ExpandCollapsePattern)menu).Expand();
            // Only a visible, uniquely identified Save in this same window.
            // Never invoke Save As or operate a file dialog.
            var timer = Stopwatch.StartNew();
            AutomationElement? save = null;
            while (save == null && timer.ElapsedMilliseconds < 950)
            {
                ct.ThrowIfCancellationRequested();
                save = Find(root, ControlType.MenuItem).SingleOrDefault(m => Visible(m, target) &&
                    DocumentRules.IsSaveLabel(m.Current.Name));
                if (save == null) Thread.Sleep(35);
            }
            if (save == null || !save.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke) || !Unchanged())
                return Denied;
            finalCheck();
            ct.ThrowIfCancellationRequested();
            ((InvokePattern)invoke).Invoke();
            timer.Restart();
            while (timer.ElapsedMilliseconds < 1500)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(45);
                if (!SameTab(target, tab, fileName) || !Visible(doc, target)) return Unconfirmed;
                try
                {
                    if ((path == null || ReadDisk(path) == expected) && BodyDigest(value) == expected &&
                        SameTab(target, tab, fileName, requireClean: true) && TabState(clean: true))
                    {
                        binding.Saved = expected;
                        return new("verified", foreground ? "ui_state" : "application_receipt");
                    }
                }
                catch (IOException) { /* Notepad may briefly hold an exclusive handle during Save. */ }
            }
            return Unconfirmed;
        }

        target.Check(foreground || !preview);
        return new(identity, [
            new(identity + "/body", "记事本正文", "Edit", "set_value", "body", doc.Current.BoundingRectangle, doc,
                new DocumentAction(identity, Edit)),
            new(identity + "/save", "保存文本文件", "Button", "invoke", "save", root.Current.BoundingRectangle, root,
                new DocumentAction(identity, Save)),
            new(identity + "/status", expected == saved ? "已保存" : "有未保存更改", "Text", null, "status",
                root.Current.BoundingRectangle, root)
        ], false, false);
    }
}
