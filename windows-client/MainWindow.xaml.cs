using System;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Pogo.WindowsClient;

internal partial class MainWindow : Window
{
    private readonly ControlledDesktop desktop;
    private readonly Forms.NotifyIcon? tray;
    private readonly Icon? appIcon;
    private readonly DispatcherTimer guard;
    private CancellationTokenSource? running;
    private string managementState = "idle";
    private volatile bool consoleLocked, suspended;
    internal bool CanAccessConsole() => !consoleLocked && !suspended && Native.Interactive();
    private NodeIdentity? identity;
    private string? notice;
    private bool hotkey, failedLoad, closing;
    private int operatorEpoch;
    private Window? indicator;
    private GrantBanner? banner;
    private DiveOverlay? overlay, activityIndicator;
    private volatile object? previewOwner;
    private const int KeyId = 0x5410;

    internal MainWindow(bool worker = false)
    {
        this.worker = worker;
        InitializeComponent();
        desktop = new ControlledDesktop(this);
        desktop.StopRequested += reason => Notify(reason switch
        {
            "LOCKED" => "已锁屏或切换会话，窗口授权已撤销。",
            "USER_STOP" => "已按本机要求停止控制。",
            "TIMEOUT" => "授权时间已到，已停止控制。",
            _ => "窗口状态、权限或位置发生变化，已停止控制。"
        });
        DeviceName.Text = Environment.MachineName;
        if (!worker)
        {
            Resources["LocalApproval"] = NativeText.T("本机确认模式");
            Resources["ConnectHeading"] = NativeText.T("连接到服务器");
            Resources["Gateway"] = NativeText.T("设备网关地址（HTTPS）");
            Resources["CertificateFingerprint"] = NativeText.T("服务器证书指纹（SHA-256）");
            Resources["DeviceAlias"] = NativeText.T("本机别名");
            Resources["PairingHint"] = NativeText.T("在服务器的设备登记页输入配对码，再核对下方设备指纹。");
            Resources["StartPairing"] = NativeText.T("开始配对");
            Resources["StopSession"] = NativeText.T("停止并断开");
            Resources["RemoveCredentials"] = NativeText.T("移除本机凭据");
            Resources["ReviewQueue"] = NativeText.T("待核对的操作");
            Resources["ActionID"] = NativeText.T("动作 ID");
            Resources["CheckedAction"] = NativeText.T("我已核对应用，确认这个动作已生效，并同意继续。");
            Resources["ConfirmResult"] = NativeText.T("确认此项结果");
            Resources["StopSharing"] = NativeText.T("如何停止共享");
            Resources["PermissionsNotice"] = NativeText.T("连接后，每次任务都要在本机选择一个窗口。只批准可信的低风险应用。不要授权含密码、个人信息或机密资料的窗口。最小化可收起到系统托盘。");
            appIcon = Environment.ProcessPath is string exe ? System.Drawing.Icon.ExtractAssociatedIcon(exe) : null;
            tray = new Forms.NotifyIcon { Icon = appIcon ?? SystemIcons.Application, Text = "AwesomeDive" };
            tray.ContextMenuStrip = new Forms.ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add(NativeText.T("打开 AwesomeDive"), null, (_, _) => ShowPanel());
            tray.ContextMenuStrip.Items.Add(NativeText.T("立即停止并断开"), null, (_, _) => Stop());
            tray.ContextMenuStrip.Items.Add(NativeText.T("退出"), null, (_, _) => Close());
            tray.DoubleClick += (_, _) => ShowPanel();
            tray.Visible = true;
        }
        guard = new DispatcherTimer(TimeSpan.FromMilliseconds(75), DispatcherPriority.Input,
            (_, _) => desktop.CheckLocal(), Dispatcher);
        guard.Start();
        if (Environment.UserInteractive)
        {
            SystemEvents.SessionSwitch += OnSession;
            SystemEvents.PowerModeChanged += OnPower;
        }
        try { if (!worker || Environment.UserInteractive) identity = NodeIdentity.Load(); }
        catch { failedLoad = true; }
        SetIdle();
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(OnMessage);
        hotkey = Native.RegisterHotKey(hwnd, KeyId, 0x4003, 0x79); // Ctrl+Alt+F10, no repeat
        Safety.Text = (hotkey ? NativeText.T("按 Ctrl + Alt + F10 立即停止并断开。") : NativeText.T("快捷键被占用，请右键托盘图标选择“立即停止并断开”。"))
            + NativeText.T("本机键鼠可与 Agent 同时使用。锁屏会停止当前控制。");
    }

    private nint OnMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0312 && wParam == KeyId) { Stop(); handled = true; }
        if (msg == 0x007e || msg == 0x02e0) desktop.Stop("TARGET_CHANGED");
        return 0;
    }

    private void OnSession(object sender, SessionSwitchEventArgs e)
    {
        Interlocked.Increment(ref operatorEpoch);
        if (e.Reason == SessionSwitchReason.SessionLock) consoleLocked = true;
        if (e.Reason == SessionSwitchReason.SessionUnlock) consoleLocked = false;
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteConnect or SessionSwitchReason.RemoteDisconnect)
        {
            Dispatcher.InvokeAsync(CloseOverlay, DispatcherPriority.Send);
            desktop.Stop("LOCKED");
            // A lock only revokes the task. A change of operator/session
            // must also terminate the consent that started this connection.
            if (e.Reason != SessionSwitchReason.SessionLock) Dispatcher.InvokeAsync(Stop);
        }
    }

    private void OnPower(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) suspended = false;
        if (e.Mode == PowerModes.Suspend)
        {
            suspended = true;
            Interlocked.Increment(ref operatorEpoch);
            Dispatcher.InvokeAsync(CloseOverlay, DispatcherPriority.Send);
            desktop.Stop("LOCKED");
        }
    }

    private void ShowPanel()
    {
        if (worker) return;
        RefreshReview();
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    // The hidden worker renders its canonical status at snapshot time.
    private void SetStatus(string value) => Status.Text = worker ? value : NativeText.Status(value);

    internal void Notify(string text)
    {
        Volatile.Write(ref notice, text);
        Dispatcher.InvokeAsync(() =>
        {
            if (closing) return;
            SetStatus(text);
            Record("security", text);
            if (!IsVisible) tray?.ShowBalloonTip(4000, "AwesomeDive", NativeText.T(text), Forms.ToolTipIcon.Warning);
        });
    }

    private void SetIdle()
    {
        phase = failedLoad ? "error" : "idle";
        request = null;
        granted = [];
        bool enrolled = identity != null || failedLoad;
        Heading.Text = enrolled ? NativeText.T("已登记的电脑") : NativeText.T("连接到服务器");
        SetStatus(identity != null ? $"未连接 · {identity.Server}\n设备 {identity.Device}" :
            failedLoad ? "无法使用已保存的设备凭据。请先在服务端解绑，再移除本机凭据。" :
            "请向管理员核对网关地址和证书指纹。配对后，私钥由 Windows 保管。");
        Inputs.Visibility = enrolled ? Visibility.Collapsed : Visibility.Visible;
        Inputs.IsEnabled = true;
        CodePanel.Visibility = Visibility.Collapsed;
        Code.Text = Fingerprint.Text = "";
        StartButton.Content = enrolled ? NativeText.T("连接") : NativeText.T("开始配对");
        StartButton.IsEnabled = !failedLoad;
        StopButton.IsEnabled = false;
        ForgetButton.Visibility = enrolled ? Visibility.Visible : Visibility.Collapsed;
        ForgetButton.IsEnabled = true;
        RefreshReview();
    }

    private void RefreshReview()
    {
        if (worker) return;
        var pending = identity?.Pending() ?? [];
        ReviewList.ItemsSource = pending;
        ReviewPanel.Visibility = pending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReviewList.IsEnabled = running == null;
        ReviewHint.Text = running != null
            ? NativeText.T("本机已暂停后续写操作。请先点击“停止并断开”，再在原应用中核对结果。")
            : NativeText.T("请在原应用中核对结果。无法确认时保留待核对状态，切勿重复提交。");
    }

    private void ConfirmReceipt(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { IsEnabled: true, DataContext: PendingReceipt item })
            ConfirmPending(item, CancellationToken.None);
    }

    private void ConfirmPending(PendingReceipt item, CancellationToken token)
    {
        if (identity is not { SelfTest: false } device || running != null || closing || !Native.Interactive()) return;
        if (!desktop.IsIdle)
        {
            SetStatus("上一个窗口操作仍在结束，请稍后核对。");
            return;
        }
        int epoch = Volatile.Read(ref operatorEpoch);
        var decision = Dialogs.ConfirmLocal(this, NativeText.T("确认已人工核对"),
            (NativeText.English ? $"Action ID: {item.ActionId}\nStatus: {NativeText.T(item.Label)}\n\n"
                : $"动作 ID：{item.ActionId}\n状态：{item.Label}\n\n") +
            NativeText.T("请仅在本机确认这个动作已生效后选择“确认已生效”。配对服务器会在下次查询时收到核对结果。此操作不会重发指令，也不会自动恢复授权。"),
            NativeText.T("确认已生效"), token);
        if (!decision || epoch != Volatile.Read(ref operatorEpoch) ||
            identity != device || closing || running != null || !desktop.IsIdle || !Native.Interactive())
        {
            RefreshReview();
            return;
        }
        try
        {
            device.ConfirmLocally(item);
            Record("security", "已核对操作", "用户已在本机确认操作生效");
            SetStatus("已记录人工核对结果。连接后可直接发起新任务。");
        }
        catch
        {
            phase = "error";
            SetStatus("未能保存核对结果。请重新打开客户端检查，切勿重复提交。");
            Record("error", Status.Text);
            StartButton.IsEnabled = false;
        }
        RefreshReview();
    }

    private Task<bool> ConfirmPair(PairingApproval p, CancellationToken token) =>
        Dispatcher.InvokeAsync(() =>
        {
            int epoch = Volatile.Read(ref operatorEpoch);
            return !closing && Native.Interactive() && Dialogs.ConfirmPair(this, p, token) &&
                epoch == Volatile.Read(ref operatorEpoch) && Native.Interactive() && !closing;
        }).Task;

    private void Start(object sender, RoutedEventArgs e) => Connect(false);

    private async void Connect(bool foregroundAccess, bool desktopFusion = false, bool desktopOverview = false)
    {
        if (running != null || !CanAccessConsole()) { SetStatus("请先解锁本机控制台。"); return; }
        using var source = new CancellationTokenSource();
        notice = null;
        running = source;
        RefreshReview();
        var token = source.Token;
        StartButton.IsEnabled = ForgetButton.IsEnabled = Inputs.IsEnabled = false;
        StopButton.IsEnabled = true;
        string? failure = null;
        try
        {
            if (foregroundAccess)
            {
                if (identity == null || !worker) throw new InvalidOperationException();
                desktop.Foreground = new ForegroundConnection(identity.Principal, desktopFusion, desktopOverview);
                if (desktopOverview) Record("security", "本次连接允许桌面概览", "配对账号可在网页预览所有显示器。实时任务可向所选模型发送桌面画面，可能包含其他应用和通知。");
                else if (desktopFusion) Record("security", "本次连接允许桌面感知", "仅网页明确选择后在本机分析桌面，只发送已核验的目标窗口。");
                Record("security", desktop.Control ? "允许查询、切换应用，启动记事本及操作前台窗口" : "允许查询应用和只读共享前台窗口", string.Join("、", desktop.Capabilities.Select(Dialogs.Verb)));
            }
            if (identity == null)
            {
                phase = "pairing";
                Record("connection", "开始配对");
                SetStatus("正在核验服务器证书…");
                string server = Server.Text.Trim(), pin = Pin.Text.Trim(), name = DeviceName.Text.Trim();
                if (name.Length == 0) throw new ArgumentException();
                identity = await Task.Run(() => Pairing.EnrollAsync(server, pin, name, code => Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    Inputs.Visibility = Visibility.Collapsed;
                    CodePanel.Visibility = Visibility.Visible;
                    SetStatus("等待两端确认，有效期最多 5 分钟。");
                    Code.Text = code.Code;
                    Fingerprint.Text = code.Fingerprint;
                }), ConfirmPair, false, token));
                Record("connection", "配对完成");
                // Pairing is not a desktop connection. Wait for the same
                // explicit connection button as every subsequent session.
                if (worker) return;
            }
            token.ThrowIfCancellationRequested();
            CodePanel.Visibility = Visibility.Collapsed;
            Code.Text = Fingerprint.Text = "";
            Heading.Text = NativeText.T("连接此电脑");
            phase = managementState = "connecting";
            SetStatus("正在连接…");
            ManagementClient? client = null;
            client = new ManagementClient(identity, desktop, state =>
            {
                int delay = client?.RetrySeconds ?? 0;
                Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || running != source) return;
                    managementState = state;
                    if (state != "online" || request == null) phase = state;
                    if (state == "online" && request != null) return;
                    notice = null;
                    SetStatus(state switch
                    {
                        "reconnecting" => $"管理连接中断，{delay} 秒后重试。原任务不会恢复。",
                        "locked" => "管理已连接，桌面锁定期间不能操作。",
                        _ => foregroundAccess ? "管理已连接，等待新任务。" : "已连接，将逐次确认窗口。"
                    });
                    if (state == "online" && foregroundAccess) ShowStandby();
                    else
                    {
                        CloseOverlay();
                        banner?.Close();
                        banner = null;
                        indicator?.Close();
                        indicator = null;
                    }
                    Record("connection", Status.Text);
                });
            }, (kind, title, detail) => Dispatcher.InvokeAsync(() =>
            {
                if (running == source) Record(kind, title, detail);
            }), CanAccessConsole, frame =>
            {
                int epoch = Volatile.Read(ref operatorEpoch);
                var received = Environment.TickCount64;
                Dispatcher.InvokeAsync(() =>
                {
                    if (closing || running != source || token.IsCancellationRequested ||
                        epoch != Volatile.Read(ref operatorEpoch) || managementState != "online" ||
                        !desktop.ConnectedAccess || !CanAccessConsole() || request is { FullDesktop: false }) return;
                    overlay?.Display(frame, received);
                });
            });
            await client.RunAsync(token);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { failure = "配对或连接已取消，可能已超时。"; }
        catch (ArgumentException) { failure = "请检查 HTTPS 网关地址、本机别名和 64 位服务器证书指纹。"; }
        catch (System.Security.Cryptography.CryptographicException) { failure = "无法使用设备密钥或证书，请检查 Windows 用户、证书期限和网关配置。"; }
        catch { failure = identity == null ? "配对未完成。请检查地址、指纹、配对码和有效期。" : "连接已结束。已撤销本次授权，请确认网关和证书后重新连接。"; }
        finally
        {
            managementState = "idle";
            desktop.Release();
            desktop.Foreground = null;
            Released();
            running = null;
            SetIdle();
            if (notice != null)
            {
                SetStatus(notice + "  当前未连接。");
                Record("connection", "已断开连接");
            }
            else if (failure != null)
            {
                phase = "error";
                SetStatus(failure);
                Record("error", failure);
                if (!IsVisible) tray?.ShowBalloonTip(4000, "AwesomeDive", NativeText.T(failure), Forms.ToolTipIcon.Warning);
            }
            else Record("connection", "已断开连接");
            if (closing) Close();
        }
    }

    private void Disconnect(object sender, RoutedEventArgs e) => Stop();

    private DiveOverlay EnsureOverlay()
    {
        if (overlay == null)
        {
            overlay = new DiveOverlay(hotkey, Dialogs.Appearance(this) == "dark");
            overlay.Show();
        }
        return overlay;
    }

    // Only the fixed local status and emergency hint may coexist with DXGI.
    // Keep the protected window hidden, with its transcript in memory.
    private void ShowCaptureIndicator(bool writable)
    {
        var privateView = EnsureOverlay();
        privateView.SetTask(true, writable);
        privateView.Hide();
        activityIndicator ??= new DiveOverlay(hotkey, Dialogs.Appearance(this) == "dark", activityOnly: true);
        activityIndicator.SetTask(true, writable);
        activityIndicator.Show();
    }

    internal bool SharingPreview(object owner)=>ReferenceEquals(previewOwner,owner);

    // Show the fixed, content-free indicator before opening DXGI. No
    // conversation content may be captured by the independent stream.
    internal void BeginPreview(object owner,CancellationToken token)
    {
        int epoch=Volatile.Read(ref operatorEpoch);
        Dispatcher.Invoke(()=>
        {
            if (closing || token.IsCancellationRequested || running?.IsCancellationRequested!=false ||
                !desktop.ConnectedAccess || epoch!=Volatile.Read(ref operatorEpoch) ||
                managementState!="online" || !CanAccessConsole()) throw new InvalidOperationException();
            previewOwner=owner;
            ShowPreviewIndicator(phase=="paused");
            if (activityIndicator?.IsVisible!=true) throw new InvalidOperationException();
            Record("security","网页正在预览屏幕","共享所有显示器，可在托盘立即断开。");
        },DispatcherPriority.Normal,token,TimeSpan.FromSeconds(2));
    }

    private void ShowPreviewIndicator(bool paused)
    {
        overlay?.Hide();
        activityIndicator??=new DiveOverlay(hotkey,Dialogs.Appearance(this)=="dark",activityOnly:true);
        activityIndicator.SetSharing(true);
        activityIndicator.SetTask(request!=null,ApprovalScope.Writes(granted),paused);
        if (!activityIndicator.IsVisible) activityIndicator.Show();
    }

    internal void EndPreview(object owner)=>Dispatcher.InvokeAsync(()=>
    {
        if (!SharingPreview(owner)) return;
        previewOwner=null;
        activityIndicator?.SetSharing(false);
        if (closing || running?.IsCancellationRequested!=false || managementState!="online" || !CanAccessConsole())
            CloseOverlay();
        else if (request==null || request.FullDesktop && phase=="paused")
            RestoreConversation(phase=="paused");
        else if (!request.FullDesktop) CloseOverlay();
        Record("security","网页屏幕预览已结束");
    });

    private void RestoreConversation(bool paused)
    {
        if (previewOwner!=null) { ShowPreviewIndicator(paused); return; }
        activityIndicator?.Close();
        activityIndicator = null;
        var privateView = EnsureOverlay();
        privateView.SetTask(paused, paused && ApprovalScope.Writes(granted), paused);
        if (!privateView.IsVisible) privateView.Show();
    }

    private void CloseOverlay()
    {
        previewOwner=null;
        activityIndicator?.Close();
        activityIndicator = null;
        overlay?.Close();
        overlay = null;
    }

    private void ShowStandby()
    {
        banner?.Close();
        banner = null;
        if (CanAccessConsole()) RestoreConversation(false);
        else CloseOverlay();
    }

    private void Stop()
    {
        dialog?.Cancel();
        if (running == null) return;
        phase = managementState = "stopping";
        CloseOverlay();
        desktop.Stop("USER_STOP");
        running?.Cancel();
        SetStatus("已停止本机控制，正在断开。");
    }

    private void Forget(object sender, RoutedEventArgs e) => ForgetIdentity(CancellationToken.None);

    private void ForgetIdentity(CancellationToken token)
    {
        if (identity?.Pending().Length > 0)
        {
            SetStatus("请先在本机核对未决操作。");
            return;
        }
        int epoch = Volatile.Read(ref operatorEpoch);
        if (running != null || !Native.Interactive() ||
            !Dialogs.ConfirmLocal(this, NativeText.T("移除本机凭据"), NativeText.T("移除本机私钥后需要重新配对。请同时在服务器上撤销这台设备。继续吗？"),
                NativeText.T("移除凭据"), token) || epoch != Volatile.Read(ref operatorEpoch) || !Native.Interactive() || closing || running != null) return;
        try
        {
            identity?.Dispose();
            identity = null;
            NodeIdentity.Forget();
            Record("security", "已移除本机凭据");
            failedLoad = false;
            SetIdle();
        }
        catch { failedLoad = true; SetIdle(); }
    }

    internal Permit? Confirm(LeaseRequest request, CancellationToken token, GrantTrace trace)
    {
        token.ThrowIfCancellationRequested();
        this.request = request;
        phase = "authorizing";
        Record("task", "收到窗口访问请求", $"Agent {request.Agent}");
        SetStatus("请在本机确认目标窗口和权限。");
        ShowPanel();
        var permit = Dialogs.Approve(this, request, token);
        if (permit == null || token.IsCancellationRequested)
        {
            Record("security", "本次请求未获授权");
            return null;
        }
        notice = null;
        trace.At(GrantTrace.Step.Focusing);
        if (!worker) Hide();
        if (!Native.SetForegroundWindow(permit.Target.Handle) && Native.GetForegroundWindow() != permit.Target.Handle)
        { ShowPanel(); Notify("未能切到获准的前台窗口，本次请求已拒绝。"); return null; }
        indicator = Dialogs.Outline(permit.Target);
        SetStatus("正在核对目标窗口和位置。");
        return permit;
    }

    internal void ActivateDesktop(LeaseRequest task)
    {
        if (!task.FullDesktop || running?.IsCancellationRequested != false ||
            !desktop.ConnectedAccess || !CanAccessConsole()) throw new InvalidOperationException();
        notice = null;
        request = task;
        indicator?.Close();
        indicator = null;
        banner?.Close();
        granted = task.Capabilities;
        banner = null;
        ShowCaptureIndicator(ApprovalScope.Writes(granted));
        phase = "active";
        if (task.WindowBatch) Record("task","正在逐个请求"+(task.MinimizeWindows?"最小化":"关闭")+
            (task.FolderWindows?"可见文件夹窗口":"本次选定的可见窗口"),"遇到确认提示将停止，不会代为确认。");
        Record("task", "正在共享所有显示器", $"Agent {task.Agent} · {task.ModelRoute}");
        SetStatus("正在共享整个桌面，本机键鼠不会中断任务。");
    }

    internal void ActivateApplications(LeaseRequest task)
    {
        if (running?.IsCancellationRequested != false || !desktop.Control ||
            desktop.Foreground == null || !CanAccessConsole()) throw new InvalidOperationException();
        notice = null;
        request = task;
        indicator?.Close();
        indicator = null;
        banner?.Close();
        if (previewOwner==null) CloseOverlay(); else ShowPreviewIndicator(false);
        banner = new GrantBanner(true, hotkey, Dialogs.Appearance(this) == "dark", applications: true);
        banner.Show();
        phase = "active";
        granted = ["tree", "invoke"];
        Record("task", "允许一次应用切换或启动记事本", $"Agent {task.Agent} · {task.ModelRoute}");
        SetStatus("应用操作中，可从托盘停止并断开。");
    }

    internal void ActivatedGrant(Permit permit)
    {
        if (previewOwner==null) CloseOverlay(); else ShowPreviewIndicator(false);
        banner?.Close();
        bool fusion = permit.Realtime && request?.DesktopFusion == true;
        bool overview = fusion && request?.DesktopOverview == true;
        banner = new GrantBanner(permit, hotkey, Dialogs.Appearance(this) == "dark", fusion, overview);
        banner.Show();
        phase = "active";
        granted = permit.Capabilities;
        Record("task", overview ? "共享桌面概览与当前目标窗口" : fusion ? "本机分析全桌面，仅发送目标窗口" : permit.Realtime ? "正在采集已授权窗口的实时画面" : "已授权本次任务", string.Join("、", granted.Select(Dialogs.Verb)));
        if (tray != null)
        {
            tray.Text = NativeText.T("AwesomeDive · 正在共享一个窗口");
            tray.Icon = SystemIcons.Warning;
        }
        SetStatus(overview ? "正在共享所有显示器的概览。" : fusion ? "桌面感知中，仅发送前台目标窗口。" : permit.Realtime ? "正在实时采集当前窗口。" :
            "正在共享一个窗口。");
    }

    internal void PrepareForeground(LeaseRequest task, Target target)
    {
        if (running?.IsCancellationRequested != false || desktop.Foreground == null || !CanAccessConsole())
            throw new InvalidOperationException();
        notice = null;
        banner?.Close();
        banner = null;
        indicator?.Close();
        if (previewOwner==null) CloseOverlay(); else ShowPreviewIndicator(false);
        indicator = Dialogs.Outline(target);
        request = task;
        Record("task", "核对前台应用窗口", $"Agent {task.Agent} · {task.ModelRoute}");
    }

    internal void GrantPaused(bool paused)
    {
        if (closing || phase != (paused ? "active" : "paused"))
            throw new InvalidOperationException();
        if (request?.FullDesktop == true && overlay != null)
        {
            if (paused) RestoreConversation(true);
            else ShowCaptureIndicator(ApprovalScope.Writes(granted));
        }
        else if (banner != null) banner.SetPaused(paused);
        else throw new InvalidOperationException();
        phase = paused ? "paused" : "active";
        SetStatus(paused ? "已暂停，可在任务页面改口、继续或停止任务。" :
            "已继续，下一步需要重新读取窗口。");
        if (tray != null) tray.Text = paused ? NativeText.T("AwesomeDive · 操作已暂停") : NativeText.T("AwesomeDive · 正在共享一个窗口");
        Record("task", paused ? "已暂停操作" : "已继续操作");
    }

    internal void Released()
    {
        if (request != null)
        {
            if (phase == "active" || granted.Length > 0)
                Record("task", "窗口授权已结束", $"Agent {request.Agent}");
            request = null;
            granted = [];
            if (phase is "active" or "paused" or "authorizing") phase = managementState;
        }
        banner?.Close();
        banner = null;
        indicator?.Close();
        indicator = null;
        if (managementState == "online" && desktop.Foreground != null && running?.IsCancellationRequested == false && !closing)
        {
            ShowStandby();
            SetStatus(notice ?? "本次控制已结束，管理连接保持在线。");
            return;
        }
        CloseOverlay();
        if (managementState is "locked" or "reconnecting") return;
        if (!closing)
        {
            RefreshReview();
            if (tray != null)
            {
                tray.Text = "AwesomeDive";
                tray.Icon = appIcon ?? SystemIcons.Application;
            }
            if (running != null) SetStatus(notice ?? "本次授权已结束。");
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (running != null)
        {
            closing = true;
            e.Cancel = true;
            Stop();
            return;
        }
        closing = true;
        guard.Stop();
        dialog?.Cancel();
        if (Environment.UserInteractive)
        {
            SystemEvents.SessionSwitch -= OnSession;
            SystemEvents.PowerModeChanged -= OnPower;
        }
        identity?.Dispose();
        if (hotkey) Native.UnregisterHotKey(new WindowInteropHelper(this).Handle, KeyId);
        Released();
        tray?.Dispose();
        appIcon?.Dispose();
        base.OnClosing(e);
    }
}

internal sealed class ReceiptLabelConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type type, object parameter, System.Globalization.CultureInfo culture)
        => value is string label ? NativeText.T(label) : "";
    public object ConvertBack(object value, Type type, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
