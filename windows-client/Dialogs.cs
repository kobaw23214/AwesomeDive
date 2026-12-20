using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Pogo.WindowsClient;

internal static class Dialogs
{
    // .NET 10 exposes the Fluent theme in XAML, but still marks access
    // from C# experimental. Scope the opt-in to this window-only adapter.
#pragma warning disable WPF0001
    internal static string Appearance(Window window) =>
        window.ThemeMode == ThemeMode.Dark ? "dark" :
        window.ThemeMode == ThemeMode.Light ? "light" : "system";

    internal static void SetAppearance(bool dark)
    {
        var mode = dark ? ThemeMode.Dark : ThemeMode.Light;
        // A dialog can be open when the system theme changes. Keep the
        // transparent, frameless sharing outline outside Fluent styling.
        foreach (Window window in Application.Current.Windows)
            if (window.WindowStyle != WindowStyle.None && window.ThemeMode != mode)
                window.ThemeMode = mode;
    }

    private static void ApplyAppearance(Window window, Window owner) =>
        window.ThemeMode = owner.ThemeMode;
#pragma warning restore WPF0001

    private static TextBlock Text(string text, int size = 14) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = size,
        LineHeight = size + 7,
        Margin = new Thickness(0, 0, 0, 10)
    };

    private static (Window Window, StackPanel Body, Button Allow) Build(Window owner, string title, string accept, bool handover = false)
    {
        var root = new DockPanel { Margin = new Thickness(22) };
        var body = new StackPanel();
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var deny = new Button { Content = NativeText.T("拒绝"), IsCancel = true, Padding = new Thickness(18, 8, 18, 8) };
        var allow = new Button
        {
            Content = accept,
            Padding = new Thickness(18, 8, 18, 8),
            Margin = new Thickness(12, 0, 0, 0)
        };
        allow.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        footer.Children.Add(deny);
        footer.Children.Add(allow);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var window = new Window
        {
            Title = "AwesomeDive · " + title,
            Owner = owner.IsVisible ? owner : null,
            WindowStartupLocation = owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Topmost = !owner.IsVisible,
            Width = 560,
            MaxHeight = Math.Max(350, SystemParameters.WorkArea.Height - 50),
            SizeToContent = SizeToContent.Height,
            Content = root,
            ShowInTaskbar = !owner.IsVisible,
            FontFamily = owner.FontFamily,
            FontSize = 14
        };
        // The worker's main window stays hidden, so its modal windows may
        // have no WPF Owner. Inherit appearance explicitly in either case.
        ApplyAppearance(window, owner);
        body.Children.Add(Text(title, 20));
        if (!handover)
        {
            allow.Click += (_, _) => window.DialogResult = true;
        }
        else
        {
            // This is a visible preparation period, before the dialog closes
            // and before a grant or observation exists. Keep Reject/Esc live.
            // Freeze every permission control and refuse a loss of focus.
            allow.Click += async (_, _) =>
            {
                body.IsEnabled = false;
                allow.IsEnabled = false;
                deny.Content = NativeText.T("取消");
                bool interrupted = false;
                window.Deactivated += (_, _) => interrupted = true;
                for (int remaining = 2; remaining > 0; remaining--)
                {
                    allow.Content = NativeText.English
                        ? $"Starts in {remaining} s. Keep the target window in front."
                        : $"{remaining} 秒后开始，请保持目标窗口在前台";
                    await Task.Delay(1000);
                    if (!window.IsVisible) return;
                    if (interrupted || !window.IsActive || !Native.Interactive())
                    {
                        window.DialogResult = false;
                        return;
                    }
                }
                allow.IsEnabled = true;
                window.DialogResult = true;
            };
        }
        return (window, body, allow);
    }

    private static bool Show(Window window, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => window.Dispatcher.InvokeAsync(() =>
        {
            if (window.IsVisible) window.Close();
        }));
        return window.ShowDialog() == true && !token.IsCancellationRequested;
    }

    internal static bool ConfirmPair(Window owner, PairingApproval p, CancellationToken token)
    {
        var (window, body, _) = Build(owner, NativeText.T("确认配对的账号与设备"), NativeText.T("确认配对"));
        // Only legacy discovery uses a built-in display name.
        var server = p.Subprotocol == Wire.Version ? "Compatible gateway" : p.ServerName;
        body.Children.Add(Text(NativeText.English
            ? $"Server  {server} · {p.Subprotocol}\nGateway  {p.Origin}\nCertificate fingerprint  {p.ServerPin}"
            : $"服务端  {p.ServerName} · {p.Subprotocol}\n设备网关  {p.Origin}\n服务器证书指纹  {p.ServerPin}"));
        body.Children.Add(Text(NativeText.English
            ? $"Account  {p.Account}\nAccount ID  {p.Principal}\nDevice  {p.Alias}"
            : $"账号  {p.Account}\n账号实例  {p.Principal}\n设备  {p.Alias}"));
        body.Children.Add(Text(NativeText.English
            ? $"Device public key fingerprint\n{p.Fingerprint}"
            : $"设备公钥指纹\n{p.Fingerprint}"));
        body.Children.Add(Text(NativeText.T("请独立核对网关地址和服务器指纹，并确认账号、别名和设备指纹一致。配对仅登记设备。请在配对完成后连接电脑。")));
        return Show(window, token);
    }

    internal static bool Review(Window owner, PendingReceipt item, CancellationToken token)
    {
        var (window, body, allow) = Build(owner, NativeText.T("核对待确认的操作"), NativeText.T("下一步"));
        body.Children.Add(Text(NativeText.English
            ? $"Action ID  {item.ActionId}\nStatus  {NativeText.T(item.Label)}"
            : $"动作 ID  {item.ActionId}\n状态  {item.Label}"));
        body.Children.Add(Text(NativeText.T("先检查原应用中的实际记录。若操作未生效或结果仍然不明，请拒绝确认并保留当前状态。")));
        var check = new CheckBox { Content = Text(NativeText.T("我已核对应用，确认这个动作已生效，并同意继续。")) };
        allow.IsEnabled = false;
        check.Checked += (_, _) => allow.IsEnabled = true;
        check.Unchecked += (_, _) => allow.IsEnabled = false;
        body.Children.Add(check);
        return Show(window, token) && check.IsChecked == true;
    }

    internal static bool ConfirmLocal(Window owner, string title, string bodyText, string accept, CancellationToken token)
    {
        var (window, body, _) = Build(owner, title, accept);
        body.Children.Add(Text(bodyText));
        return Show(window, token);
    }

    internal static string Verb(string action) => action switch
    {
        "tree" => "读取可见控件",
        "image" => "获取窗口图像",
        "invoke" => "触发控件",
        "check" => "勾选复选框",
        "uncheck" => "取消勾选",
        "select" => "选择单项",
        "focus" => "聚焦编辑框",
        "point" => "按图定位控件",
        "set_value" => "填写文本",
        "scroll" => "滚动列表",
        "click" => "点击控件",
        "double_click" => "双击控件",
        "right_click" => "控件内右击",
        "move" => "指向控件",
        "drag" => "控件内拖动",
        "type" => "填写文本框",
        "insert" => "在插入点或选区输入",
        "wheel" => "滚动指定控件",
        "press" => "编辑框内按键",
        "hotkey" => "编辑框内组合键",
        _ => "未知权限"
    };

    private static string Permissions(IEnumerable<string> caps) =>
        string.Join(NativeText.English ? ", " : "、", caps.Select(action => NativeText.T(Verb(action))));

    internal static Permit? Approve(Window owner, LeaseRequest request, CancellationToken token)
    {
        var (window, body, allow) = Build(owner, NativeText.T("允许这次窗口访问吗？"), NativeText.T("仅允许本次任务"), handover: true);
        var caps = request.Capabilities;
        body.Children.Add(Text(NativeText.English
            ? $"Account  {request.Principal}\nAgent  {request.Agent} · {request.Revision}\nModel route  {request.ModelRoute}\nSession  {request.Session}\nTask  {request.Run}"
            : $"账号  {request.Principal}\nAgent  {request.Agent} · {request.Revision}\n模型路由  {request.ModelRoute}\n会话  {request.Session}\n任务  {request.Run}", 13));
        body.Children.Add(Text(NativeText.English
            ? $"Confirm within 120 s · Control limit {request.TtlMs / 1000} s · {Permissions(caps)}"
            : $"最多 120 秒内确认 · 控制上限 {request.TtlMs / 1000} 秒 · {Permissions(caps)}"));
        body.Children.Add(Text(NativeText.T("窗口内容会发给配对服务器和指定模型。无法识别模型接收方时请拒绝。只勾选已核实的低风险控件。"), 13));
        var choices = new ComboBox { Padding = new Thickness(8), MaxDropDownHeight = 280, Visibility = Visibility.Collapsed };
        var choose = new Button { Content = NativeText.T("在本机选择窗口…"), Padding = new Thickness(10, 6, 10, 6), HorizontalAlignment = HorizontalAlignment.Left };
        choose.Click += (_, _) =>
        {
            var available = Target.Choices();
            choices.ItemsSource = available;
            choices.Visibility = Visibility.Visible;
            choose.Visibility = Visibility.Collapsed;
            choices.IsDropDownOpen = true;
        };
        body.Children.Add(choose);
        body.Children.Add(choices);
        var state = Text(NativeText.T("点击后在本机列出可用窗口。批准前不会向网关发送控件信息或图像。"), 13);
        state.Margin = new Thickness(0, 9, 0, 6);
        body.Children.Add(state);
        var actions = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = actions, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var image = new CheckBox
        {
            Content = Text(NativeText.T("我已检查该窗口，允许按需上传客户区图像")),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = caps.Contains("image") ? Visibility.Visible : Visibility.Collapsed
        };
        body.Children.Add(image);
        var summary = Text("", 13);
        summary.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(summary);
        var allowed = new Dictionary<string, string>();
        Tree? tree = null;
        int generation = 0;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        allow.IsEnabled = false;
        string[] Approved() => tree == null ? [] : ApprovalScope.Select(caps,
            tree.Elements.Where(item => item.Op != null && allowed.ContainsKey(item.Key)).Select(item => item.Op!),
            tree.ImageSafe && image.IsChecked == true);
        void Update()
        {
            var granted = Approved();
            bool needsEdit = tree?.Elements.Any(item => item.Document != null) == true &&
                granted.Contains("invoke") && !granted.Contains("set_value");
            allow.IsEnabled = tree != null && !needsEdit && ApprovalScope.Valid(caps, granted);
            if (needsEdit) { summary.Text = NativeText.T("请同时勾选需要填写的正文或单元格。"); return; }
            summary.Text = tree == null ? "" : NativeText.T("本次将允许 ") + Permissions(granted);
        }
        image.Checked += (_, _) => Update();
        image.Unchecked += (_, _) => Update();
        choices.SelectionChanged += async (_, _) =>
        {
            int id = ++generation;
            tree = null;
            actions.Children.Clear();
            allowed.Clear();
            image.IsChecked = false;
            Update();
            if (choices.SelectedItem is not Target target) return;
            state.Text = NativeText.T("正在核对本机控件，只在此处显示…");
            try
            {
                if (target.IsNotepad)
                {
                    target.NotepadPath = null;
                    state.Text = NativeText.T("请选择当前标签对应的本机 UTF-8 文本文件，用于核对原文和保存结果。");
                    var picker = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = NativeText.T("核对记事本当前标签 · 选择同一份本机 UTF-8 文件"),
                        Filter = NativeText.T("文本文档 (*.txt)|*.txt"),
                        CheckFileExists = true,
                        AddToRecent = false,
                        DereferenceLinks = false,
                        InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                    };
                    if (picker.ShowDialog(window) != true || waiting.IsCancellationRequested)
                    {
                        choices.SelectedItem = null;
                        state.Text = NativeText.T("未选择核验文件，请重新选择窗口。");
                        return;
                    }
                    target.NotepadPath = picker.FileName;
                }
                var probe = await Task.Run(() => UiProbe.Read(target, waiting.Token, true), waiting.Token);
                if (generation != id || waiting.IsCancellationRequested) return;
                tree = probe;
                foreach (var item in tree.Elements)
                {
                    if (item.Op == null || !(caps.Contains(item.Op) || (item.Op == "invoke" && caps.Contains("point")))) continue;
                    var label = string.IsNullOrEmpty(item.Label) ? item.AutomationId : item.Label;
                    // Only synthetic document controls have client-generated labels.
                    string description = item.Document != null ? NativeText.DocumentLabel(label) :
                        $"{NativeText.T(Verb(item.Op))} · {label} [{item.Role}]  ({item.Bounds.X:0}, {item.Bounds.Y:0})";
                    var choice = new CheckBox { Content = Text(description, 13), Margin = new Thickness(2, 4, 0, 4) };
                    choice.Checked += (_, _) => { allowed[item.Key] = ControlledDesktop.Permission(item); Update(); };
                    choice.Unchecked += (_, _) => { allowed.Remove(item.Key); Update(); };
                    actions.Children.Add(choice);
                }
                image.IsEnabled = tree.ImageSafe;
                state.Text = !ApprovalScope.Writes(caps) ? NativeText.T("本次只读。") :
                    actions.Children.Count == 0 ? NativeText.T("此窗口没有可授权的操作控件，请更换窗口或拒绝。") :
                    target.IsNotepad ? NativeText.T("填写会替换当前标签的全部正文。勾选保存将写回原文件。请核对当前标签和文件路径。\n") + target.NotepadPath :
                    target.IsExcel ? NativeText.T("在当前工作表中逐格替换内容。仅列出 A1:D8 中可编辑的可见单元格。勾选保存将写回整个工作簿。") :
                    NativeText.T("至少勾选一个需要操作的控件。未勾选的控件不能操作。");
                if (caps.Contains("image") && !tree.ImageSafe) state.Text += NativeText.T(" 检测到敏感或无法确认的区域，此窗口禁止截图。");
                else if (caps.Contains("point")) state.Text += NativeText.T(" 按图定位仅限勾选的按钮，需另行允许图像。");
                Update();
            }
            catch
            {
                if (generation != id) return;
                state.Text = target.IsNotepad ? NativeText.T("无法核对已保存的本地 UTF-8 文档，请检查当前标签和所选文件是否一致。") :
                    target.IsExcel ? NativeText.T("请选择已保存、可写、单独打开的本机 .xlsx 工作簿。暂不支持保护、宏或多窗格。") :
                    NativeText.T("无法确认窗口状态，请更换窗口或拒绝。");
            }
        };
        body.Children.Add(Text(NativeText.T("点击允许后有 2 秒准备时间。请保持目标窗口在前台。本机键鼠不会停止控制，需要停止时请从托盘断开。"), 13));
        bool approved = Show(window, token);
        waiting.Cancel();
        if (!approved || tree == null || choices.SelectedItem is not Target current || !allow.IsEnabled) return null;
        var granted = Approved();
        if (!ApprovalScope.Valid(caps, granted)) return null;
        return new(current, tree.WindowKey, new(allowed), granted);
    }

    internal static Window Outline(Target target)
    {
        var area = Area.Read(target.Handle);
        var border = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Content = new Border { BorderBrush = Brushes.DarkOrange, BorderThickness = new Thickness(3) }
        };
        border.SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(border).Handle;
            var flags = Native.GetWindowLong(hwnd, -20);
            Native.SetWindowLong(hwnd, -20, flags | 0x08000000 | 0x80 | 0x20);
            Native.SetWindowPos(hwnd, -1, area.X - 3, area.Y - 3, area.Width + 6, area.Height + 6, 0x10);
        };
        border.Show();
        return border;
    }
}
