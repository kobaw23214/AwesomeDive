using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace Pogo.WindowsClient;

// Resolve the native Office model from the user-selected window on each
// pass. Never use the globally active Excel instance or model-supplied paths,
// sheet names or range expressions.
internal static class ExcelDocument
{
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint parent, Native.EnumProc callback, nint param);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint hwnd, uint id, ref Guid iid,
        [MarshalAs(UnmanagedType.IDispatch)] out object result);

    private static nint Grid(Target target)
    {
        using var process = Process.GetProcessById(target.Pid);
        string path = process.MainModule?.FileName ?? "";
        if (Native.Class(target.Handle) != "XLMAIN" ||
            !new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
                .Any(folder => string.Equals(path, Path.Combine(Environment.GetFolderPath(folder),
                    @"Microsoft Office\root\Office16\EXCEL.EXE"), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException();

        List<nint> grids = [];
        EnumChildWindows(target.Handle, (child, _) =>
        {
            if (Native.IsWindowVisible(child) && Native.Class(child) == "EXCEL7" &&
                Native.GetAncestor(child, 2) == target.Handle &&
                Native.GetWindowThreadProcessId(child, out int pid) != 0 && pid == target.Pid)
                grids.Add(child);
            return true;
        }, 0);
        return grids.Single();
    }

    private static void CheckFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path[1] != ':' || path.IndexOf(':', 2) >= 0 ||
            !path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed || !File.Exists(path))
            throw new InvalidOperationException();
        for (string? entry = path; entry != null; entry = Path.GetDirectoryName(entry))
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException();
    }

    // All COM wrappers belong to this one synchronous probe or action. No
    // wrapper is retained in the permission list, a ref or a callback.
    private sealed class Model : IDisposable
    {
        private readonly Stack<object> owned = new();
        private dynamic Keep(object value)
        {
            if (!Marshal.IsComObject(value)) throw new InvalidOperationException();
            owned.Push(value);
            return value;
        }

        private dynamic window = null!, sheet = null!, book = null!;
        private int top, bottom, left, right;
        internal string PathName { get; private set; } = "";
        internal bool Saved => (bool)book.Saved;

        internal string Open(Target target, bool preview)
        {
            nint grid = Grid(target);
            Guid dispatch = new("00020400-0000-0000-C000-000000000046");
            const uint nativeObjectModel = 0xfffffff0;
            Marshal.ThrowExceptionForHR(AccessibleObjectFromWindow(grid, nativeObjectModel, ref dispatch, out var obj));
            window = Keep(obj);
            dynamic app = Keep(window.Application);
            sheet = Keep(window.ActiveSheet);
            book = Keep(sheet.Parent);
            if ((int)window.Hwnd != (int)target.Handle || (int)Keep(app.ActiveWindow).Hwnd != (int)target.Handle ||
                (int)Keep(app.Workbooks).Count != 1 || (int)Keep(book.Windows).Count != 1 ||
                (int)Keep(window.SelectedSheets).Count != 1 || (int)Keep(window.Panes).Count != 1 ||
                (int)sheet.Type != -4167 || (int)sheet.Visible != -1 || (bool)sheet.ProtectContents ||
                (int)Keep(sheet.ListObjects).Count != 0 || (int)Keep(book.Connections).Count != 0 ||
                (int)book.FileFormat != 51 || (bool)book.ReadOnly || (bool)book.MultiUserEditing ||
                (bool)book.HasVBProject || (bool)book.HasPassword || (bool)book.ProtectStructure ||
                (bool)book.ProtectWindows || (preview && !Saved))
                throw new InvalidOperationException();
            PathName = (string)book.FullName;
            CheckFile(PathName);
            string name = (string)sheet.Name;
            if (UiProbe.Secret.IsMatch(name)) throw new InvalidOperationException();
            dynamic visible = Keep(window.VisibleRange);
            top = (int)visible.Row;
            left = (int)visible.Column;
            bottom = top + (int)Keep(visible.Rows).Count - 1;
            right = left + (int)Keep(visible.Columns).Count - 1;
            string key = $"{grid}\0{PathName}\0{(int)sheet.Index}\0{name}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        }

        internal object? Editable(int row, int column)
        {
            if (row < top || row > bottom || column < left || column > right) return null;
            dynamic cell = Keep(sheet.Range[Address(row, column)]);
            if (cell.HasFormula is not false || cell.MergeCells is not false || (bool)cell.HasArray ||
                (double)cell.Width <= 0 || (double)cell.Height <= 0 || !DocumentRules.PlainFormat((object?)cell.NumberFormat))
                return null;
            return cell;
        }

        internal bool Save(Action check)
        {
            CheckFile(PathName);
            var before = File.GetLastWriteTimeUtc(PathName);
            if ((string)book.FullName != PathName) throw new InvalidOperationException();
            check();
            book.Save();
            return Saved && (string)book.FullName == PathName && File.Exists(PathName) &&
                File.GetLastWriteTimeUtc(PathName) != before;
        }

        public void Dispose()
        {
            while (owned.TryPop(out object? obj)) Marshal.ReleaseComObject(obj);
        }
    }

    private static string Address(int row, int column) => $"{(char)('A' + column - 1)}{row}";

    internal static Tree Read(Target target, AutomationElement root, string rootKey,
        CancellationToken token, bool preview = false)
    {
        using var model = new Model();
        string identity = model.Open(target, preview);
        string key = rootKey + "/excel/" + identity;
        var bounds = root.Current.BoundingRectangle;
        List<Element> items = [new(key + "/state", model.Saved ? "已保存" : "有未保存更改",
            "Text", null, "", bounds, root)];
        void Add(int row, int column)
        {
            bool save = row == 0;
            string id = save ? "save" : Address(row, column);
            items.Add(new(key + "/" + id, save ? "保存工作簿" : "单元格 " + id,
                save ? "Button" : "Edit", save ? "invoke" : "set_value", id, bounds, root,
                new DocumentAction(identity, (text, check, ct) =>
                    Execute(target, identity, row, column, text, check, ct))));
        }
        Add(0, 0);
        // Coordinates originate only here. No cell contents go into the tree.
        for (int row = 1; row <= 8; ++row)
            for (int column = 1; column <= 4; ++column)
            {
                token.ThrowIfCancellationRequested();
                if (model.Editable(row, column) != null) Add(row, column);
            }
        token.ThrowIfCancellationRequested();
        target.Check(!preview);
        return new Tree(key, items, false, false);
    }

    private static ActionOutcome Execute(Target target, string identity, int row, int column,
        string? text, Action check, CancellationToken token)
    {
        var denied = new ActionOutcome("not_executed");
        using var model = new Model();
        token.ThrowIfCancellationRequested();
        if (model.Open(target, false) != identity) return denied;
        bool verified;
        if (row == 0)
        {
            if (text != null || model.Saved) return denied;
            verified = model.Save(check);
        }
        else
        {
            object? value = DocumentRules.PlainValue(text);
            object? item = model.Editable(row, column);
            if (value == null || item == null) return denied;
            dynamic cell = item;
            if (cell.NumberFormat is "@") value = text!;
            check();
            cell.Value2 = value;
            verified = cell.HasFormula is false && Equals(value, (object?)cell.Value2);
        }
        return verified ? new("verified", "ui_state") : new("dispatched");
    }
}
