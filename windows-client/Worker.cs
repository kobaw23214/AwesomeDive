using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;

namespace Pogo.WindowsClient;

// The only IPC is an inherited pair of Windows pipes. Commands cannot supply
// HWNDs, perform automation, confirm a grant, approve a receipt, or read images.
internal static class Worker
{
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(nint handle);
    private const int MaxLine = 8192;

    public static int Run()
    {
        nint read = GetStdHandle(-10), write = GetStdHandle(-11);
        const uint pipe = 3;
        if (GetFileType(read) != pipe || GetFileType(write) != pipe || read == write) return 2;
        using var input = new FileStream(new SafeFileHandle(read, false), FileAccess.Read);
        using var output = new FileStream(new SafeFileHandle(write, false), FileAccess.Write);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var window = new MainWindow(worker: true);
        app.MainWindow = window;
        // Create an HWND for the emergency hotkey without showing the old
        // standalone panel. No user-session hotkey is registered over SSH.
        if (Environment.UserInteractive) new WindowInteropHelper(window).EnsureHandle();
        _ = Task.Run(() =>
        {
            try { Serve(input, output, window); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
            finally
            {
                // Losing the parent stops the session, including an open
                // permission prompt. A later process cannot inherit its grant.
                window.Dispatcher.InvokeAsync(window.Close);
            }
        });
        return app.Run();
    }

    private static void Serve(Stream input, Stream output, MainWindow window)
    {
        var data = new byte[MaxLine];
        int used = 0;
        while (true)
        {
            int count = input.Read(data, used, data.Length - used);
            if (count == 0) return;
            used += count;
            int start = 0;
            for (int i = 0; i < used; i++)
            {
                if (data[i] != '\n') continue;
                var line = data.AsMemory(start, i - start);
                var reply = window.Dispatcher.Invoke(() => window.HandleCommand(line));
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(reply, Wire.Json);
                output.Write(bytes);
                output.WriteByte((byte)'\n');
                output.Flush();
                if (reply.Shutdown) return;
                start = i + 1;
            }
            if (start == 0 && used == data.Length) return;
            Buffer.BlockCopy(data, start, data, 0, used - start);
            used -= start;
        }
    }
}

internal sealed record WorkerEvent(long At, string Kind, string Title, string Detail);
internal sealed record WorkerReply(string Id, string? Error, object State,
    [property: System.Text.Json.Serialization.JsonIgnore] bool Shutdown);

internal partial class MainWindow
{
    private readonly bool worker;
    private readonly Queue<WorkerEvent> history = new();
    private CancellationTokenSource? dialog;
    private string phase = "idle";
    private LeaseRequest? request;
    private string[] granted = [];

    private void Record(string kind, string title, string detail = "")
    {
        if (!worker) return;
        if (history.Count >= 80) history.Dequeue();
        history.Enqueue(new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind, title, detail));
    }

    private object Snapshot()
    {
        return new
        {
            phase,
            appearance = Dialogs.Appearance(this),
            paired = identity != null || failedLoad,
            server = identity?.Server ?? (phase == "pairing" ? Server.Text : ""),
            name = identity?.Name ?? DeviceName.Text,
            device = identity?.Device ?? "",
            code = phase == "pairing" ? Code.Text : "",
            fingerprint = phase == "pairing" ? Fingerprint.Text : identity?.Fingerprint ?? "",
            message = NativeText.Status(Status.Text),
            hotkey,
            interactive = Native.Interactive(),
            high_integrity = ScreenWindow.HighIntegrity,
            foreground_access = desktop.Foreground != null,
            desktop_overview = desktop.Foreground?.DesktopOverview == true,
            desktop_fusion = desktop.Foreground?.DesktopFusion == true,
            management_online = managementState is "online" or "locked",
            control_active = (phase is "active" or "paused") && granted.Length > 0,
            pending = identity?.Pending().Length ?? 0,
            agent = request?.Agent ?? "",
            run = request?.Run ?? "",
            capabilities = phase is "active" or "paused" ? granted : phase == "authorizing" ? request?.Capabilities ?? [] : desktop.Capabilities,
            control = desktop.Control,
            visual = desktop.Visual,
            events = history.Reverse().Select(entry => entry with
            {
                Title = NativeText.Status(entry.Title),
                Detail = NativeText.Detail(entry.Detail)
            }).ToArray()
        };
    }

    internal WorkerReply HandleCommand(ReadOnlyMemory<byte> data)
    {
        string id = "";
        try
        {
            var m = Wire.Parse(data);
            id = m.Text("id");
            string command = m.Key("cmd");
            if (command == "language")
            {
                bool wasEnglish = NativeText.English;
                NativeText.SetLanguage(m);
                if (wasEnglish != NativeText.English)
                {
                    overlay?.RefreshLanguage();
                    activityIndicator?.RefreshLanguage();
                    banner?.RefreshLanguage();
                }
                return new(id, null, Snapshot(), false);
            }
            m.Fields(command switch
            {
                "pair" => "id cmd server pin name",
                "appearance" => "id cmd dark",
                "limits" => "id cmd control visual",
                _ => "id cmd"
            });
            string? error = HandleCommand(command, m);
            return new(id, error == null ? null : NativeText.T(error), Snapshot(), command == "shutdown");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        {
            return new(id, NativeText.T("请求无效，请核对输入。"), Snapshot(), false);
        }
    }

    private string? HandleCommand(string cmd, JsonElement m)
    {
        if (cmd == "status") return null;
        if (cmd == "appearance")
        {
            Dialogs.SetAppearance(m.GetProperty("dark").GetBoolean());
            return null;
        }
        if (cmd is "stop" or "shutdown")
        {
            Stop();
            return null;
        }
        if (closing || running != null || dialog != null || !desktop.IsIdle)
            return "请先断开连接并等待操作结束。";
        if (cmd == "limits")
        {
            bool control = m.GetProperty("control").GetBoolean();
            bool visual = m.GetProperty("visual").GetBoolean();
            desktop.SetLimits(control, visual);
            return null;
        }
        if (cmd is not ("pair" or "connect" or "connect_foreground" or "connect_fusion" or "connect_overview" or "forget" or "review")) return "不支持的请求。";
        if (!Native.Interactive()) return "请先在本机解锁 Windows 桌面。";
        switch (cmd)
        {
            case "pair":
                if (identity != null || failedLoad) return "此电脑已有本机凭据，请先解除原配对。";
                var server = Transport.Origin(m.Text("server", 256).Trim());
                string pin = Transport.Pin(m.Text("pin", 64).Trim());
                string name = m.Text("name", 40).Trim();
                if (name.Length == 0 || name.Contains('<') || name.Contains('>')) return "请输入有效的电脑名称。";
                Server.Text = server.GetLeftPart(UriPartial.Authority);
                Pin.Text = pin;
                DeviceName.Text = name;
                Start(this, new RoutedEventArgs());
                break;
            case "connect":
            case "connect_foreground":
            case "connect_fusion":
            case "connect_overview":
                if (identity == null || failedLoad) return "未找到可用的设备凭据。";
                if ((cmd is "connect_fusion" or "connect_overview") && (!desktop.Control || !desktop.Visual))
                    return "桌面访问初始化失败，请重新打开 AwesomeDive。";
                Connect(cmd != "connect", cmd is "connect_fusion" or "connect_overview", cmd == "connect_overview");
                break;
            case "forget":
                if (identity == null && !failedLoad) return "此电脑没有已保存的凭据。";
                if (identity?.Pending().Length > 0) return "请先核对未决操作。";
                ShowLocalDialog(token => ForgetIdentity(token));
                break;
            case "review":
                if (identity?.Pending().FirstOrDefault() is not { } item) return "没有待核对的操作。";
                ShowLocalDialog(token =>
                {
                    if (Dialogs.Review(this, item, token)) ConfirmPending(item, token);
                });
                break;
        }
        return null;
    }

    // Schedule the native dialog after replying. ShowDialog pumps the STA, so
    // stop, status and EOF remain effective while the operator decides.
    private void ShowLocalDialog(Action<CancellationToken> action)
    {
        var source = dialog = new CancellationTokenSource();
        int epoch = Volatile.Read(ref operatorEpoch);
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (!closing && !source.IsCancellationRequested && Native.Interactive() && epoch == Volatile.Read(ref operatorEpoch))
                    action(source.Token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                dialog = null;
                source.Dispose();
            }
        });
    }
}
