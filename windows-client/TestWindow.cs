using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Pogo.WindowsClient;

// An isolated synthetic application. The parent receives only the child
// HWND and can request a rendering of this exact WPF visual tree. Neither
// side has an API for choosing an arbitrary target in test mode.
internal sealed class TestWindow : IDisposable
{
    internal static string Checkpoint = "start";
    internal void Mark(string operation) => Checkpoint = operation;
    // Only synthetic controls have this diagnostic. Never persist UI text.
    internal Action<string>? VerifiedTitle { get; set; }
    private readonly NamedPipeServerStream pipe;
    internal Process Child { get; }
    internal nint Handle { get; private set; }

    private TestWindow()
    {
        string name = "pogo-fixture-" + UiProbe.Id();
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--fixture");
        start.ArgumentList.Add(name);
        Child = Process.Start(start) ?? throw new InvalidOperationException();
    }

    public static async Task<TestWindow> Open(CancellationToken token)
    {
        var fixture = new TestWindow();
        try
        {
            using var init = CancellationTokenSource.CreateLinkedTokenSource(token);
            init.CancelAfter(TimeSpan.FromSeconds(15));
            await fixture.pipe.WaitForConnectionAsync(init.Token);
            var bytes = new byte[8];
            await fixture.pipe.ReadExactlyAsync(bytes, init.Token);
            fixture.Handle = (nint)BitConverter.ToInt64(bytes);
            if (fixture.Handle == 0 || Native.GetWindowThreadProcessId(fixture.Handle, out var pid) == 0 || pid != fixture.Child.Id)
                throw new InvalidOperationException();
            return fixture;
        }
        catch { fixture.Dispose(); throw; }
    }

    internal Screenshot Render(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        pipe.WriteByte(1);
        var header = new byte[12];
        pipe.ReadExactlyAsync(header, token).AsTask().GetAwaiter().GetResult();
        int width = BitConverter.ToInt32(header, 0), height = BitConverter.ToInt32(header, 4), size = BitConverter.ToInt32(header, 8);
        if (width != 560 || height != 360 || size is < 64 or > 2097152) throw new InvalidDataException();
        var pixels = new byte[size];
        pipe.ReadExactlyAsync(pixels, token).AsTask().GetAwaiter().GetResult();
        return new(pixels, width, height, UiProbe.Id());
    }

    public void Dispose()
    {
        pipe.Dispose();
        if (!Child.WaitForExit(2000)) { Child.Kill(); Child.WaitForExit(2000); }
        Child.Dispose();
    }

    internal static int RunFixture(string pipeName)
    {
        if (!pipeName.StartsWith("pogo-fixture-", StringComparison.Ordinal) || pipeName.Length != 45) return 2;
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        client.Connect(5000);
        var app = new Application();
        var content = new StackPanel { Background = Brushes.White, Width = 560, Height = 360 };
        var margin = new Thickness(24, 8, 24, 6);
        var label = new TextBlock { Text = "AwesomeDive  ·  合成测试表单", Margin = margin, FontSize = 20 };
        var edit = new TextBox { Text = "草稿标题", Margin = margin, Padding = new Thickness(8), FontSize = 16 };
        AutomationProperties.SetAutomationId(edit, "title");
        var save = new Button { Content = "保存（0）", Margin = margin, Padding = new Thickness(8), FontSize = 16 };
        AutomationProperties.SetAutomationId(save, "save");
        int count = 0;
        save.Click += (_, _) => { save.Content = $"保存（{++count}）"; AutomationProperties.SetName(save, (string)save.Content); };
        var list = new ListBox { Margin = margin, Height = 128 };
        AutomationProperties.SetAutomationId(list, "list");
        AutomationProperties.SetName(list, "清单");
        for (int i = 0; i < 40; i++) list.Items.Add($"示例项目 {i + 1}");
        content.Children.Add(label);
        content.Children.Add(edit);
        content.Children.Add(save);
        content.Children.Add(list);
        var window = new Window
        {
            Title = "AwesomeDive · UIA 自测",
            Content = content,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        window.Loaded += async (_, _) =>
        {
            try
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                await client.WriteAsync(BitConverter.GetBytes((long)new WindowInteropHelper(window).Handle));
                byte[] command = new byte[1];
                while (await client.ReadAsync(command) == 1 && command[0] == 1)
                {
                    content.UpdateLayout();
                    var bmp = new RenderTargetBitmap(560, 360, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(content);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    using var bytes = new MemoryStream();
                    encoder.Save(bytes);
                    await client.WriteAsync(BitConverter.GetBytes(bmp.PixelWidth));
                    await client.WriteAsync(BitConverter.GetBytes(bmp.PixelHeight));
                    await client.WriteAsync(BitConverter.GetBytes((int)bytes.Length));
                    await client.WriteAsync(bytes.ToArray());
                }
            }
            catch (IOException) { }
            finally { app.Shutdown(); }
        };
        return app.Run(window);
    }
}
