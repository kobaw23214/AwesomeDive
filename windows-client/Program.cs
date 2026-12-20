using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Pogo.WindowsClient;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--preview-pipe"]) return PreviewPipe.Child();
            if (args.Length == 1 && args[0] == "--desktop-lab") return DesktopLab.Run();
            if (args.Length == 2 && args[0] == "--fixture") return TestWindow.RunFixture(args[1]);
            if (args.FirstOrDefault() == "--self-test") return SelfTest(args).GetAwaiter().GetResult();
            bool local = args is ["--local-worker"];
            bool worker = local || args is ["--worker"];
            if (!worker && args.Length != 0) return 2;
            using var mutex = new Mutex(true, @"Local\Pogo.Connect.Interactive.v1", out bool created);
            if (!created)
            {
                if (!worker) MessageBox.Show(NativeText.T("此会话已运行 AwesomeDive。请从托盘打开。"), "AwesomeDive");
                return 1;
            }
            if (local) return LocalWorker.Run();
            return worker ? Worker.Run() : new Application().Run(new MainWindow());
        }
        catch (Exception ex)
        {
            if (args.Length == 0) MessageBox.Show(NativeText.T("无法打开客户端。请确认可使用当前 Windows 桌面。"), "AwesomeDive");
            else if (args[0] is not ("--worker" or "--local-worker")) Console.WriteLine(JsonSerializer.Serialize(new { @event = "error", type = ex.GetType().Name }));
            return 1;
        }
    }

    // Only the private child is controlled. This path never starts the tray,
    // loads a saved device, registers a global hotkey or enumerates the desktop.
    private static async Task<int> SelfTest(string[] args)
    {
        string? url = null, pin = null, path = null;
        int timeout = 300;
        for (int i = 1; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length) return 2;
            switch (args[i])
            {
                case "--url": case "--server": url = args[i + 1]; break;
                case "--pin": pin = args[i + 1]; break;
                case "--log": path = Path.GetFullPath(args[i + 1]); break;
                case "--timeout":
                    if (!int.TryParse(args[i + 1].TrimEnd('s'), out timeout) || timeout is < 1 or > 1800) return 2;
                    break;
                default: return 2;
            }
        }
        if ((url == null) != (pin == null) || (path != null && path.StartsWith(@"\\"))) return 2;
        using var log = path == null ? null : new StreamWriter(
            new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
        { AutoFlush = true };
        void Write(object fields)
        {
            var line = JsonSerializer.Serialize(fields);
            Console.WriteLine(line);
            log?.WriteLine(line);
        }
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        CancellationToken ct = lifetime.Token;
        string stage = "fixture";
        try
        {
            using var fixture = await TestWindow.Open(ct);
            if (url != null)
                fixture.VerifiedTitle = text => Write(new { @event = "fixture_title_verified",
                    sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))) });
            var desktop = new ControlledDesktop(null, fixture);
            Write(new { @event = "fixture", pid = fixture.Child.Id, interactive = false, capture = "wpf_visual", input = "uia" });
            if (url == null)
            {
                stage = "grant";
                var request = new LeaseRequest("local", "test", "r1", "run", "run", "local", "local_confirm", null, desktop.Capabilities, 30000);
                if (!await desktop.RequestAsync(request, ct)) throw new InvalidOperationException();
                stage = "observe";
                var before = await desktop.ObserveAsync(false, ct);
                if (before.Nodes.Single(n => n.Ref == "title").Name != "草稿标题") throw new InvalidOperationException();
                stage = "control";
                await desktop.SetPausedAsync(true, ct);
                await desktop.SetPausedAsync(false, ct);
                if ((await desktop.ActAsync(new("set_value", "title", "stale"), ct)).Status != "not_executed")
                    throw new InvalidOperationException();
                before = await desktop.ObserveAsync(false, ct);
                if (before.Nodes.Single(n => n.Ref == "title").Name != "草稿标题") throw new InvalidOperationException();
                stage = "set_value";
                var result = await desktop.ActAsync(new("set_value", "title", "跨进程中文输入验证"), ct);
                if (result.Status != "verified") throw new InvalidOperationException();
                stage = "read_back";
                var changed = await desktop.ObserveAsync(false, ct);
                if (changed.Nodes.Single(n => n.Ref == "title").Name != "跨进程中文输入验证") throw new InvalidOperationException();
                stage = "invoke";
                if ((await desktop.ActAsync(new("invoke", "save"), ct)).Status != "verified") throw new InvalidOperationException();
                stage = "image";
                var saved = await desktop.ObserveAsync(true, ct);
                if (saved.Nodes.Single(n => n.Ref == "save").Name != "保存（1）" || saved.Frame == null ||
                    saved.Frame.Png.Length < 256 || saved.Frame.Png[0] != 137) throw new InvalidOperationException();
                stage = "scroll";
                if ((await desktop.ActAsync(new("scroll", "list", Direction: "down", Steps: 2), ct)).Status != "verified") throw new InvalidOperationException();
                stage = "release";
                desktop.Release();
                try { await desktop.ObserveAsync(false, ct); return 1; }
                catch (InvalidOperationException) { }
                Write(new
                {
                    @event = "passed",
                    checkedActions = new[] { "tree", "pause", "resume", "stale_rejected", "set_value", "invoke", "scroll", "image", "release" },
                    pngBytes = saved.Frame.Png.Length,
                    capture = "wpf_visual",
                    skipped = new[] { "physical_input", "foreground_point", "lock", "hotkey", "external_window_capture" }
                });
                return 0;
            }
            stage = "pairing";
            using var identity = await Pairing.EnrollAsync(url, pin!, "Pogo UIA Test",
                pair => Write(new { @event = "pairing", code = pair.Code, fingerprint = pair.Fingerprint }),
                (approval, token) => Task.FromResult(!token.IsCancellationRequested && !fixture.Child.HasExited), true, ct);
            stage = "connect";
            Write(new { @event = "paired", device = identity.Device });
            var client = new ManagementClient(identity, desktop, status =>
            {
                if (status == "online")
                {
                    stage = "session";
                    Write(new { @event = "ready", device = identity.Device });
                }
                else Write(new { @event = "management", status });
            }, (_, _, _) => { }, () => true);
            try { await client.RunAsync(ct); }
            finally { desktop.Release(); }
            return 0;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested && stage == "session")
            {
                Write(new { @event = "stopped", reason = "timeout" });
                return 0;
            }
            // No exception text, paths, URLs or server payloads in diagnostics.
            var trace = new StackTrace(ex, true).GetFrames().Take(12).Select(frame => new
            {
                owner = frame.GetMethod()?.DeclaringType?.Name,
                method = frame.GetMethod()?.Name,
                line = frame.GetFileLineNumber(),
                il = frame.GetILOffset()
            });
            Write(new
            {
                @event = "error",
                stage,
                probe = TestWindow.Checkpoint,
                type = ex.GetType().Name,
                hr = ex.HResult,
                inner = ex.InnerException?.GetType().Name,
                trace
            });
            return 1;
        }
    }
}
