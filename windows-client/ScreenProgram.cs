using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Pogo.WindowsClient;

// A per-lease catalog. The UI can use completed entries while a slow disk
// or a certificate check delays the rest. Each snapshot gets fresh refs.
internal sealed class ScreenProgramCatalog
{
    // 128 nodes minus 34 hints, 12 windows and 5 fixed nodes leaves 77.
    internal const int Limit=64;
    private readonly ConcurrentQueue<ScreenProgram> entries=new();
    private readonly Task scan;
    private int waited;

    internal ScreenProgramCatalog(bool enabled, CancellationToken lifetime)
        : this(enabled ? publish=>ScreenProgram.Discover(publish,lifetime) : null) { }

    internal ScreenProgramCatalog(Action<Action<ScreenProgram>>? discover)
    {
        scan=discover!=null ? Task.Run(()=>discover(entries.Enqueue)) : Task.CompletedTask;
    }

    internal bool IsScanning => !scan.IsCompleted;
    // Friendly labels are display-only. Match the approved installation by
    // exact executable path, never by a caption or a shared process name.
    internal string Label(ScreenWindow window) =>
        entries.FirstOrDefault(app => window.HasImage(app.PathName))?.Name ?? window.ProcessName;

    internal IReadOnlyList<ScreenProgram> Snapshot(CancellationToken ct, out bool scanning)
    {
        if (Interlocked.Exchange(ref waited,1)==0) scan.Wait(250,ct);
        // Read the flag first. A snapshot labelled complete must contain
        // every entry, including the final concurrent publication.
        scanning=IsScanning;
        return entries.ToArray();
    }
}

// Only the machine's common Programs folder or HKLM can supply a candidate.
// The UI receives a name; launch never accepts a label, path, or parameters.
internal sealed record ScreenProgram(string Name, string PathName, string? Shortcut, InstalledProgram.Identity FileId)
{
    private static readonly Regex UnsafeName = new(
        @"setup|updat|uninst|install|helper|debug|shell|terminal|script|command|python|nodejs|[.]msc|runtime|host[.]exe|卸载|安装|终端|命令|管理工具|控制台|远程桌面|maintenance|console|elevat|\b(admin|bash|prompt|ssh|cmd|runas|repair|unins\d*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PrivateDirectory = new(
        @"^(users|appdata|windows|programdata|temp|tmp|downloads|desktop|documents|public|\$recycle[.]bin)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] roots = new[] { Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.ProgramFilesX86 }.Select(Environment.GetFolderPath)
        .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static readonly string CommonPrograms=Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);

    internal static bool MachineShortcut(string root, string link) => root.Length>0 &&
        link.StartsWith(root+"\\",StringComparison.OrdinalIgnoreCase) &&
        link.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase);

    private static bool SafeName(string text) => !string.IsNullOrWhiteSpace(text) &&
        ScreenWindow.Allowed(text) && !UnsafeName.IsMatch(text) && !text.Any(char.IsControl) &&
        text.IndexOfAny(['/', '\\', ':', '\u2028', '\u2029'])<0 &&
        !text.Any(c=>c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');

    internal static string? DirectPath(string? raw, bool shortcut)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        string path=shortcut ? raw : raw.Trim();
        if (!shortcut && path.Length>2 && path[0]=='"' && path[^1]=='"') path=path[1..^1];
        if (path.Length is <8 or >1023 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
            !path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ||
            path.IndexOfAny(['"', '%', '/', '<', '>', '|', '*', '?', ':'],2)>=0 ||
            path.Any(char.IsControl) || path.Contains(".exe ",StringComparison.OrdinalIgnoreCase)) return null;
        var parts=path[3..].Split('\\');
        if (parts.Length<2 || parts.Any(p=>p.Length==0 || p.EndsWith('.') || p.EndsWith(' ') ||
            PrivateDirectory.IsMatch(p))) return null;
        string exe=parts[^1][..^4];
        return SafeName(exe) && SafeName(parts[^1]) ? path : null;
    }

    internal static string? DisplayName(string description, string? shortcutName)
    {
        if (!SafeName(description) || shortcutName!=null && !SafeName(shortcutName)) return null;
        // A shortcut commonly carries the installed edition and version,
        // whereas the PE description is shared between many versions.
        var label=ScreenWindow.Short(shortcutName ?? description,64);
        return label.Length>=2 && SafeName(label) ? label : null;
    }

    internal static string Versioned(string label, int major, int minor)
    {
        // Prefer the local edition supplied by the machine shortcut. Where
        // only a generic name exists, use numeric PE product version fields.
        if (major <= 0 || label.Any(char.IsAsciiDigit)) return label;
        string version = $" {major}.{minor}";
        return ScreenWindow.Short(label,64-version.Length)+version;
    }

    internal static bool Trusted(string path, bool commonShortcut, string[] programFiles, Func<bool> signed) =>
        programFiles.Any(root=>path.StartsWith(root+"\\",StringComparison.OrdinalIgnoreCase)) ||
        commonShortcut && signed();

    private static ScreenProgram? Inspect(FileStream file, string? link)
    {
        string path=file.Name;
        if (InstalledProgram.Identify(file) is not { } id) return null;
        using var pe=new PEReader(file,PEStreamOptions.LeaveOpen);
        if (pe.PEHeaders.PEHeader?.Subsystem!=Subsystem.WindowsGui || pe.PEHeaders.IsDll) return null;
        var info=FileVersionInfo.GetVersionInfo(path);
        string? label=DisplayName(string.IsNullOrWhiteSpace(info.FileDescription)
            ? Path.GetFileNameWithoutExtension(path) : info.FileDescription,Path.GetFileNameWithoutExtension(link));
        if (label==null) return null;
        // Custom installation volumes require BOTH a direct machine shortcut
        // and an Authenticode signature trusted by the local Windows machine.
        if (!Trusted(path,link!=null,roots,()=>InstalledProgram.Signed(file))) return null;
        return new(Versioned(label,info.ProductMajorPart,info.ProductMinorPart),path,link,id);
    }

    internal static void Discover(Action<ScreenProgram> publish, CancellationToken token)
    {
        HashSet<string> seen=new(StringComparer.OrdinalIgnoreCase), labels=new(StringComparer.OrdinalIgnoreCase);
        bool Done() => token.IsCancellationRequested || labels.Count>=ScreenProgramCatalog.Limit;
        void Offer(string? raw, string? link)
        {
            try
            {
                if (link!=null)
                {
                    if (!MachineShortcut(CommonPrograms,link) || !SafeName(Path.GetFileNameWithoutExtension(link))) return;
                    raw=InstalledProgram.Shortcut(link);
                }
                if (DirectPath(raw,link!=null) is not { } path || seen.Contains(path) || !InstalledProgram.Local(path)) return;
                using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                if (Inspect(file,link) is not { } app || Done() || !labels.Add(app.Name)) return;
                seen.Add(path);
                publish(app);
            }
            catch { /* A broken or inaccessible entry is not launchable. */ }
        }

        void Registered(string category, bool browser)
        {
            foreach (var view in new[]{RegistryView.Registry64,RegistryView.Registry32})
            {
                try
                {
                    using var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,view);
                    using var folder=machine.OpenSubKey(category);
                    if (folder==null) continue;
                    foreach (string key in folder.GetSubKeyNames().Take(256))
                    {
                        if (Done()) return;
                        string sub=browser ? key+@"\shell\open\command" : key;
                        using var item=folder.OpenSubKey(sub);
                        Offer(item?.GetValue(null,null,RegistryValueOptions.DoNotExpandEnvironmentNames) as string,null);
                    }
                }
                catch { /* A missing or inaccessible category offers no actions. */ }
            }
        }

        if (Done()) return;
        Registered(@"SOFTWARE\Clients\StartMenuInternet",true);
        // Prefer the machine's actual launchers over generic App Paths entries.
        try
        {
            if (InstalledProgram.Local(CommonPrograms))
            {
                var options=new EnumerationOptions { RecurseSubdirectories=true, MaxRecursionDepth=5,
                    IgnoreInaccessible=true, AttributesToSkip=FileAttributes.ReparsePoint };
                foreach (string link in Directory.EnumerateFiles(CommonPrograms,"*.lnk",options).Take(512))
                {
                    if (Done()) return;
                    Offer(null,link);
                }
            }
        }
        catch { /* Common Programs may be inaccessible or redirected. */ }
        if (!Done()) Registered(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths",false);
    }

    internal ActionOutcome Start(Action check, CancellationToken ct, Action verify, CancellationToken receipt)
    {
        long started=Environment.TickCount64;
        Process? launched;
        bool issued=false;
        try
        {
            if (ct.IsCancellationRequested || receipt.IsCancellationRequested ||
                DirectPath(PathName,Shortcut!=null)!=PathName || !InstalledProgram.Local(PathName) ||
                Shortcut!=null && (!MachineShortcut(CommonPrograms,Shortcut) ||
                    !PathName.Equals(InstalledProgram.Shortcut(Shortcut),StringComparison.OrdinalIgnoreCase)))
                return new("not_executed");
            // Recheck the exact file and publisher; deny writes and deletion
            // until CreateProcess has consumed the verified executable.
            using var file=new FileStream(PathName,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (Inspect(file,Shortcut)!=this) return new("not_executed");
            if (!ScreenWindow.FindExisting(PathName,ct,out var existing)) return new("not_executed");
            check();
            if (ct.IsCancellationRequested || receipt.IsCancellationRequested) return new("not_executed");
            if (existing!=null) return existing.Focus(check,ct);
            issued=true;
            launched=Process.Start(new ProcessStartInfo(PathName) {
                UseShellExecute=false, WorkingDirectory=Path.GetDirectoryName(PathName)!
            });
        }
        catch { return new(issued ? "unknown" : "not_executed"); }

        if (launched==null) return new("dispatched");
        using var process=launched;
        return VerifyLaunch(started,verify,receipt,() =>
        {
            // A single-instance application can hand activation to an existing
            // process. Require the exact foreground image in that case.
            if (ScreenWindow.Current()?.HasImage(PathName)==true) return true;
            // The new instance may be visible behind another window. Verify
            // its process identity, ownership and actual image independently.
            if (process.HasExited) return false;
            process.Refresh();
            return ScreenWindow.Read(process.MainWindowHandle) is { } window && window.Pid==process.Id &&
                window.Started==process.StartTime.ToFileTimeUtc() && window.HasImage(PathName);
        });
    }

    // The 7.5 s receipt token already includes file checks and Process.Start.
    // Leave headroom for the worker to return before the outer timeout. This
    // loop can only read evidence, never resend an Open or a Focus request.
    internal static ActionOutcome VerifyLaunch(long started, Action verify, CancellationToken receipt, Func<bool> visible)
    {
        const int budgetMs=7200;
        long Remaining()=>budgetMs-(Environment.TickCount64-started);
        try
        {
            while (!receipt.IsCancellationRequested && Remaining()>0)
            {
                verify();
                if (receipt.IsCancellationRequested || Remaining()<=0) break;
                if (visible())
                {
                    if (receipt.IsCancellationRequested || Remaining()<=0) break;
                    verify();
                    if (!receipt.IsCancellationRequested && Remaining()>0) return new("verified","ui_state");
                    break;
                }
                long left=Remaining();
                if (left<=0 || receipt.WaitHandle.WaitOne((int)Math.Min(55,left))) break;
            }
        }
        catch { /* A lost grant or exited process cannot attest to a launch. */ }
        return new("dispatched");
    }
}
