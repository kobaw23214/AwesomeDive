using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Pogo.WindowsClient;

// Runs in its own local process. No device identity, gateway, or command loop.
internal partial class DesktopLab : Window
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private volatile LabSession? session;
    private bool stopping;
    private WriteableBitmap? diagram;
    private int[] colors = [];
    private static readonly int[] Palette =
    [
        0x293344, 0x509BFF, 0x9994D6, 0xE99330, 0x23B397,
        0x4AD9BC, 0xD976AD, 0xF5B764, 0x706AAB, 0x177D72
    ];

    internal static int Run()
    {
        if (!Native.Interactive()) return 1;
        using var single = new Mutex(true, @"Local\Pogo.Dive.DesktopLab.v1", out bool created);
        if (!created) return 1;
        return new Application().Run(new DesktopLab());
    }

    private DesktopLab()
    {
        InitializeComponent();
        timer.Tick += Refresh;
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Stop(); };
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e) => session?.Stop();
    private void DisplayChanged(object? sender, EventArgs e) => session?.Stop();
    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) session?.Stop();
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.SessionSwitch -= SessionChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        timer.Stop();
        session?.Stop();
        ClearDiagram();
        base.OnClosed(e);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Stop();
        e.Handled = true;
    }

    private void Toggle(object sender, RoutedEventArgs e)
    {
        if (session != null) { Stop(); return; }
        if (!IsActive || !Native.Interactive()) { Status.Text = "请在本机解锁后开始。"; return; }
        // WDA_EXCLUDEFROMCAPTURE prevents the changing counters/heatmap
        // from becoming a self-perpetuating source of visual changes.
        if (!SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, 0x11))
        {
            Status.Text = "无法从采集中排除实验窗口，采样未开始。";
            return;
        }
        Total.Text = Kept.Text = Events.Text = "0";
        Skipped.Text = "—";
        Info.Text = Details.Text = "";
        Rate.IsEnabled = false;
        RunButton.Content = "停止采样";
        Status.Text = "正在启动本机采集…";
        stopping = false;
        session = new LabSession(Rate.SelectedIndex switch { 0 => 6, 2 => 24, _ => 12 }, Native.Interactive);
        timer.Start();
    }

    private void ClearDiagram()
    {
        Array.Clear(colors);
        colors = [];
        GridView.Source = null;
        diagram = null;
        Placeholder.Visibility = Visibility.Visible;
    }

    private void Stop()
    {
        if (session == null || stopping) return;
        stopping = true;
        RunButton.IsEnabled = false;
        session.Stop();
        ClearDiagram();
        Status.Text = "正在停止…";
    }

    private static string Describe(uint reason)
    {
        var labels = new List<string>();
        if ((reason & 1) != 0) labels.Add("首帧");
        if ((reason & 2) != 0) labels.Add("画面变化");
        if ((reason & 4) != 0) labels.Add("关注区域变化");
        if ((reason & 8) != 0) labels.Add("控件事件");
        if ((reason & 16) != 0) labels.Add("局部出现新变化");
        if ((reason & 32) != 0) labels.Add("局部稳定");
        if ((reason & 64) != 0) labels.Add("持续运动采样");
        if ((reason & 128) != 0) labels.Add("弹窗或事件积压");
        if ((reason & 256) != 0) labels.Add("补回上帧局部");
        return string.Join("、", labels);
    }

    private void Refresh(object? sender, EventArgs e)
    {
        var active = session;
        if (active == null) return;
        if (active.Finished)
        {
            timer.Stop();
            RunButton.Content = "重新采样";
            Rate.IsEnabled = RunButton.IsEnabled = true;
            Status.Text = active.Result;
            session = null;
            ClearDiagram();
            SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, 0);
            return;
        }
        if (stopping || active.Read() is not { } s) return;
        var r = s.Frame;
        Total.Text = s.Samples.ToString("N0");
        Kept.Text = s.Selected.ToString("N0");
        Events.Text = s.Events.ToString("N0");
        Skipped.Text = $"{1.0 - (double)s.Selected / s.Samples:P1}";
        SizeInfo.Text = $"{r.Width} × {r.Height} 像素 · {r.Columns} × {r.Rows} 块";
        Info.Text = $"{s.Rate:F1} 帧/秒  ·  采集与分析均值 {s.AverageMs:F1} ms  ·  当前 {r.Regions} 个变化区域  ·  周期重复 {r.Repeating} 块";
        Details.Text = $"{(s.Uia ? "UIA 已启用" : "UIA 尚不可用，仅像素检测")}  ·  画面变化 {s.VisualChanges} 帧  ·  仅控件事件触发 {s.UiaOnly} 帧  ·  补回 {s.Prior} 个历史块";
        Status.Text = "正在采样 · 最近一次选帧依据为" + Describe(s.LastReason);
        if (diagram == null)
        {
            diagram = new WriteableBitmap((int)r.Columns, (int)r.Rows, 96, 96, PixelFormats.Bgr32, null);
            colors = new int[s.Map.Length];
            GridView.Source = diagram;
            Placeholder.Visibility = Visibility.Collapsed;
        }
        if (s.Map.Length != colors.Length || r.Columns != diagram.PixelWidth || r.Rows != diagram.PixelHeight)
        {
            Stop();
            return;
        }
        for (int i = 0; i < s.Map.Length; i++)
            colors[i] = Palette[s.Map[i] < Palette.Length ? s.Map[i] : 0];
        diagram.WritePixels(new Int32Rect(0, 0, diagram.PixelWidth, diagram.PixelHeight), colors, diagram.PixelWidth * 4, 0);
    }
}
