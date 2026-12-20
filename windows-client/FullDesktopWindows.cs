using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using Front = Pogo.WindowsClient.WindowActivation.Front;

namespace Pogo.WindowsClient;

// Local diagnostics only. A missing foreground HWND is distinct from an
// existing window whose identity or permissions could not be verified.
internal enum WindowStatus
{
    Unknown, Allowed, NoForeground, Hidden, OwnProcess, Protected, Sensitive,
    Blocked, ViewOnly, OtherSession, OtherUser, Elevated, Unavailable
}

// Immutable local bindings. No window handle, installation path or argument
// can be supplied by the server, an application label, or a model proposal.
internal sealed record ScreenWindow(nint Handle, int Pid, long Started, string ProcessName, string Caption)
{
    // The UI and the worker can run in different processes. Credential
    // stores can expose secrets outside password controls, even without
    // keyboard focus. Keep those protections separate from app eligibility.
    private static readonly Regex OwnClient = new(
        @"^(?:pogo(?:\.windowsclient|[ ._-]*(?:connect|dive))|awesomedive)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Recognize the purpose of a credential surface from its class, title
    // and accessibility labels, regardless of the product or its language.
    private static readonly Regex CredentialPurpose = new(
        @"authenticator|passkey|keychain|keyring|vault|recovery[ _-]?(?:code|key)|security[ _-]?key|(?:two|multi)[ _-]?factor|保险库|保险箱|凭据|凭证管理|通行密钥|钥匙串|安全密钥|身份验证器|双重认证|两步验证|恢复代码|助记词|私钥",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static bool SensitiveLabel(string? text) => !string.IsNullOrEmpty(text) &&
        (UiProbe.Secret.IsMatch(text) || CredentialPurpose.IsMatch(text));

    // Start/search text and the installation catalogue are separate from
    // targeting a running window. Never use a shell or script host as
    // an alternate launcher, including extension and argument spellings.
    private static readonly Regex DispatchCommand = new(
        @"^\s*(?:cmd|powershell(?:[._]ise)?|pwsh|windowsterminal|openconsole|conhost|mintty|wt|rundll32|mshta|wscript|cscript|msiexec|runas)(?:\.exe)?(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out Native.RectI rect);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint hwnd, int command);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x8;
    private const int TokenSessionId = 12, TokenIntegrityLevel = 25;
    private const int HighMandatoryLevel = 0x3000;
    [DllImport("advapi32.dll", EntryPoint="GetTokenInformation", ExactSpelling=true)]
    private static extern bool GetTokenLabel(SafeAccessTokenHandle token, int kind,
        nint buffer, int capacity, out int used);

    // TOKEN_MANDATORY_LABEL contains a pointer to an integrity SID in the
    // same buffer. Read only S-1-16-RID. No adjustment of either token.
    private static int? Integrity(SafeAccessTokenHandle token)
    {
        const int capacity=128;
        var buffer=Marshal.AllocHGlobal(capacity);
        try
        {
            if (!GetTokenLabel(token,TokenIntegrityLevel,buffer,capacity,out int used) ||
                used < IntPtr.Size+12 || used > capacity) return null;
            var label=Marshal.ReadIntPtr(buffer);
            if (label < buffer+IntPtr.Size || label > buffer+used-12) return null;
            return IntegrityRid(label);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static int? IntegrityRid(nint label)
    {
        // SID revision, sub-authority count, 6-byte identifier authority
        // (big-endian), followed by exactly one 32-bit RID.
        if (Marshal.ReadByte(label)!=1 || Marshal.ReadByte(label,1)!=1 ||
            Marshal.ReadInt32(label,2)!=0 || Marshal.ReadByte(label,6)!=0 ||
            Marshal.ReadByte(label,7)!=16) return null;
        int rid=Marshal.ReadInt32(label,8);
        return rid>=0 ? rid : null;
    }

    internal static bool HighIntegrity
    {
        get
        {
            using var self=WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            return Integrity(self.AccessToken)>=HighMandatoryLevel;
        }
    }
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        StringBuilder image, ref int length);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);

    // Kept locally for single-instance launch verification. Reading a module
    // list would require more rights than querying the executable name.
    private string ImagePath { get; init; } = "";
    private uint ThreadId { get; init; }
    private string WindowClass { get; init; } = "";
    internal bool HasImage(string path) => ImagePath.Equals(path, StringComparison.OrdinalIgnoreCase);

    internal static bool Allowed(string name) => !string.IsNullOrWhiteSpace(name) &&
        InputPolicy("",name)==WindowStatus.Allowed && !DispatchCommand.IsMatch(name);

    // #32770 is the generic Win32 dialog class. It says nothing about
    // privileges, content or whether the user can operate this window.
    internal static WindowStatus InputPolicy(string kind,string name)
    {
        if (OwnClient.IsMatch(name)) return WindowStatus.OwnProcess;
        if (name.Equals("consent",StringComparison.OrdinalIgnoreCase) ||
            SensitiveLabel(name) || SensitiveLabel(kind))
            return WindowStatus.Sensitive;
        if (kind is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS") return WindowStatus.ViewOnly;
        return WindowStatus.Allowed;
    }
    internal static bool DesktopChrome(string kind) =>
        kind is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    internal static string Short(string name, int limit = 84) =>
        string.Concat(name.EnumerateRunes().Where(c => !Rune.IsControl(c)).Take(limit)).Trim();

    // Keyboard restrictions on OS navigation fields must not make an
    // ordinary top-level file window disappear from the focus inventory.
    internal bool Shell => DesktopChrome(WindowClass) ||
        ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
        ProcessName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
        ProcessName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
        ProcessName.Equals("SearchApp", StringComparison.OrdinalIgnoreCase);

    internal static ScreenWindow? Read(nint hwnd) => Read(hwnd, out _);
    internal static ScreenWindow? Read(nint hwnd, out WindowStatus status) => Read(hwnd, out status, false);
    internal static ScreenWindow? Read(nint hwnd, out WindowStatus status, bool allowMinimized)
    {
        try
        {
            status = Inspect(hwnd, out var window, allowMinimized, false, out _);
            return status == WindowStatus.Allowed ? window : null;
        }
        catch { status = WindowStatus.Unknown; return null; }
    }

    private static string? Image(SafeProcessHandle process)
    {
        var image = new StringBuilder(1024);
        int length = image.Capacity;
        return !process.IsInvalid && QueryFullProcessImageName(process, 0, image, ref length)
            ? image.ToString() : null;
    }

    // This local comparison key has no Focus, Open or input methods. Only
    // the short name and a stable on-screen rectangle may leave the device.
    internal sealed record ElevatedIdentity(nint Handle, int Pid, uint Thread, long Started,
        string WindowClass, ScreenRegion Region, string Name);
    private static readonly Regex ShortProcess = new(@"\A[A-Za-z0-9._-]{1,48}\z",RegexOptions.CultureInvariant);
    internal static bool CanNameElevated(string kind,string name) =>
        ShortProcess.IsMatch(name) && !name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) &&
        name is not ("." or "..") && !DesktopChrome(kind) && kind is not ("" or "#32770") &&
        InputPolicy(kind,name)==WindowStatus.Allowed && !DispatchCommand.IsMatch(name) &&
        !name.Equals("LogonUI",StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("Winlogon",StringComparison.OrdinalIgnoreCase);

    internal static ElevatedIdentity? ElevatedForeground()
    {
        try
        {
            nint hwnd = Native.GetForegroundWindow();
            if (hwnd == 0 || !Native.Interactive() ||
                Inspect(hwnd,out _,false,true,out var identity)!=WindowStatus.Elevated ||
                hwnd!=Native.GetForegroundWindow()) return null;
            return identity;
        }
        catch { return null; }
    }

    private static WindowStatus Inspect(nint hwnd, out ScreenWindow? window, bool allowMinimized,
        bool identify, out ElevatedIdentity? identity)
    {
        window = null;
        identity = null;
        if (hwnd == 0) return WindowStatus.NoForeground;
        if (!Native.IsWindowVisible(hwnd) || !allowMinimized && Native.IsIconic(hwnd)) return WindowStatus.Hidden;
        if (Native.GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity != 0)
            return WindowStatus.Protected;
        uint thread = Native.GetWindowThreadProcessId(hwnd, out int pid);
        if (thread == 0 || pid <= 0) return WindowStatus.Unavailable;
        if (pid == Environment.ProcessId) return WindowStatus.OwnProcess;

        // Bind creation time, image and token to one limited-query handle.
        // Process.Handle requests all-access and fails for ordinary sandboxed apps.
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid || !Native.OpenProcessToken(process.DangerousGetHandle(), TokenQuery, out var token))
            return WindowStatus.Unavailable;
        WindowStatus status;
        using (token)
        {
            using var user = new WindowsIdentity(token.DangerousGetHandle());
            using var self = WindowsIdentity.GetCurrent();
            status = Account(
                Native.GetTokenInformation(token, TokenSessionId, out int session, 4, out _) ? session : null,
                user.User == null || self.User == null ? null : user.User.Equals(self.User),
                Integrity(token), Integrity(self.AccessToken));
        }
        // A positive owner or session mismatch must not be obscured by
        // missing metadata, class or launch information.
        if (status is not (WindowStatus.Allowed or WindowStatus.Elevated)) return status;
        if (!GetProcessTimes(process, out long started, out _, out _, out _) ||
            Image(process) is not { } path) return WindowStatus.Unavailable;
        string name = Path.GetFileNameWithoutExtension(path);
        string kind = Native.Class(hwnd);
        if (kind.Length==0 || string.IsNullOrWhiteSpace(name)) return WindowStatus.Unavailable;
        string caption = Native.Caption(hwnd);
        if (Native.GetWindowThreadProcessId(hwnd, out int owner) != thread || owner != pid)
            return WindowStatus.Unavailable;
        var policy=InputPolicy(kind,name);
        if (SensitiveLabel(caption) || policy==WindowStatus.Sensitive)
            return WindowStatus.Sensitive;
        if (status==WindowStatus.Elevated)
        {
            if (identify && started>0 && CanNameElevated(kind,name) && !string.IsNullOrWhiteSpace(caption) &&
                Native.GetWindow(hwnd,4)==0 && Native.GetLastActivePopup(hwnd)==hwnd &&
                Focusable(hwnd) && Native.GetWindowRect(hwnd,out var rect) &&
                rect.Right>rect.Left && rect.Bottom>rect.Top)
                identity=new(hwnd,pid,thread,started,kind,
                    new(rect.Left,rect.Top,checked(rect.Right-rect.Left),checked(rect.Bottom-rect.Top)),name);
            return status;
        }
        if (policy!=WindowStatus.Allowed) return policy;
        window = new(hwnd, pid, started, name, caption) { ImagePath = path, ThreadId = thread, WindowClass = kind };
        return WindowStatus.Allowed;
    }

    // UIPI compares the target with the sender. A high-integrity window
    // is a normal input target for a locally authorized peer at that level.
    internal static WindowStatus Account(int? session, bool? sameUser, int? target, int? sender)
    {
        if (session != null && session != Native.SessionId) return WindowStatus.OtherSession;
        if (sameUser == false) return WindowStatus.OtherUser;
        if (session == null || sameUser == null || target == null || sender == null)
            return WindowStatus.Unavailable;
        return target > sender ? WindowStatus.Elevated : WindowStatus.Allowed;
    }

    internal static ScreenWindow? At(int x, int y) =>
        Read(Native.GetAncestor(Native.WindowFromPoint(new() { X=x, Y=y }),2));
    internal static ScreenWindow? Current() => Current(out _);
    internal static ScreenWindow? Current(out WindowStatus status)
    {
        nint hwnd = Native.GetForegroundWindow();
        var result = Read(hwnd, out status);
        if (hwnd == Native.GetForegroundWindow()) return result;
        status = WindowStatus.Unavailable;
        return null;
    }
    internal bool Same(ScreenWindow? other) => other != null && Handle == other.Handle &&
        Pid == other.Pid && Started == other.Started && ThreadId == other.ThreadId &&
        WindowClass == other.WindowClass && ProcessName == other.ProcessName && other.HasImage(ImagePath);
    internal bool IsCurrent => Same(Current());
    internal bool IsMinimized => Native.IsIconic(Handle) && Read(Handle,out _,true) is { } current &&
        Same(current) && Caption==current.Caption && Native.IsIconic(Handle);
    internal ScreenRegion? Region => GetWindowRect(Handle,out var r) && r.Right > r.Left && r.Bottom > r.Top
        ? new ScreenRegion(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top) : null;

    // Keep the Rust visibility rule everywhere except this narrowly scoped
    // restore path. Mirror its owner, popup, style and DWM checks here.
    internal static bool Focusable(nint h)
    {
        const int NoActivate = 0x08000000, Tool = 0x80, Cloaked = 14;
        if (Native.GetAncestor(h, 2) != h || (Native.GetWindowLong(h, -20) & (NoActivate | Tool)) != 0)
            return false;
        if (!Native.IsIconic(h)) return NativeDesktop.Eligible(h);
        return Native.IsWindowVisible(h) && Native.IsWindowEnabled(h) && Native.GetWindow(h, 4) == 0 &&
            Native.GetLastActivePopup(h) == h &&
            Native.DwmGetWindowAttribute(h, Cloaked, out uint hidden, sizeof(uint)) == 0 && hidden == 0;
    }

    private static ScreenWindow? Candidate(nint h) =>
        Focusable(h) && Read(h, out _, allowMinimized: true) is { } w && !DesktopChrome(w.WindowClass) &&
        !string.IsNullOrWhiteSpace(w.Caption) ? w : null;

    internal static List<ScreenWindow> Others(nint active)
    {
        List<ScreenWindow> result = [];
        Native.EnumWindows((h,_) =>
        {
            if (h != active && Candidate(h) is { } w) result.Add(w);
            return result.Count < 12;
        },0);
        return result;
    }

    // Open must search beyond the twelve displayed candidates. Never pick
    // arbitrarily among documents or launch again after a rejected Focus.
    internal static bool MatchExisting(string path, string? image, int pid,
        Func<ScreenWindow?> candidate, ref ScreenWindow? match)
    {
        if (!path.Equals(image, StringComparison.OrdinalIgnoreCase)) return true;
        if (match != null || candidate() is not { } w || w.Pid != pid || !w.HasImage(path)) return false;
        match = w;
        return true;
    }

    internal static bool FindExisting(string path, CancellationToken ct, out ScreenWindow? existing)
    {
        ScreenWindow? match = null;
        bool complete = Native.EnumWindows((h, _) =>
        {
            try
            {
                if (ct.IsCancellationRequested) return false;
                if (!Native.IsWindowVisible(h) || Native.GetWindow(h, 4) != 0 ||
                    (Native.GetWindowLong(h, -20) & 0x80) != 0 ||
                    Native.GetWindowThreadProcessId(h, out int pid) == 0) return true;
                using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                return MatchExisting(path, Image(process), pid, () => Candidate(h), ref match);
            }
            catch { return false; }
        }, 0);
        existing = match;
        return complete && !ct.IsCancellationRequested;
    }

    // The Focus reference is independent of the screenshot foreground. Pin
    // the actual source when the action starts. A protected or absent source
    // permits only the original single native request to a safe visible app.
    internal ActionOutcome Focus(Action check, CancellationToken ct)
    {
        nint original = Native.GetForegroundWindow();
        var source = Read(original);
        Front ReadFront()
        {
            check();
            if (!Same(Candidate(Handle))) return Front.Invalid;
            nint current = Native.GetForegroundWindow();
            bool minimized = Native.IsIconic(Handle);
            if (current == Handle)
                return !minimized && NativeDesktop.Eligible(Handle) && IsCurrent ? Front.Target : Front.Transition;
            if (current == 0 && original != 0) return Front.Transition;
            if (current != original) return Front.Invalid;
            if (source != null && !source.IsCurrent || Native.GetForegroundWindow() != original)
                return Native.GetForegroundWindow() == Handle ? Front.Transition : Front.Invalid;
            return minimized ? Front.Minimized : Front.Source;
        }
        const int Restore = 9;
        return WindowActivation.Desktop(ReadFront, source != null, () => ShowWindowAsync(Handle, Restore),
            () => Native.SetForegroundWindow(Handle), PrepareFocus, ct);
    }

    private Action? PrepareFocus()
    {
        var root = AutomationElement.FromHandle(Handle);
        var info = root.Current;
        if (info.NativeWindowHandle != (int)Handle || info.ProcessId != Pid ||
            !info.IsEnabled || info.IsOffscreen || !info.IsKeyboardFocusable || ScreenHint.Sensitive(root))
            return null;
        return root.SetFocus;
    }
}
