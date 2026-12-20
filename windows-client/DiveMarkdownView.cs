using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Pogo.WindowsClient;

// Binding the whole line updates recycled history rows, including a switch
// between a styled assistant reply and a literal user utterance.
internal static class DiveMarkdownView
{
    public static readonly DependencyProperty LineProperty = DependencyProperty.RegisterAttached(
        "Line", typeof(DiveLine), typeof(DiveMarkdownView), new PropertyMetadata(null, OnLineChanged));
    public static void SetLine(DependencyObject target, DiveLine? value) => target.SetValue(LineProperty, value);
    public static DiveLine? GetLine(DependencyObject target) => (DiveLine?)target.GetValue(LineProperty);

    private static void OnLineChanged(DependencyObject target, DependencyPropertyChangedEventArgs change)
    {
        if (target is not TextBlock block) return;
        if (change.NewValue is DiveLine { Mine: false } reply) SetAssistant(block, reply.Text);
        else
        {
            block.Inlines.Clear();
            block.Text = (change.NewValue as DiveLine)?.Text ?? "";
        }
    }

    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    internal static void SetAssistant(TextBlock block, string text)
    {
        // Keep the stable prefix attached while tokens stream in. A closing
        // Markdown delimiter may also restyle a run, or remove the tail.
        var lines = block.Inlines;
        if (text.Length == 0) { lines.Clear(); return; }
        var cursor = lines.FirstInline;
        foreach (var (part, style) in DiveMarkdown.Parse(text))
        {
            if (cursor is Run existing && existing.Tag is DiveStyle prior && prior == style)
            {
                if (existing.Text != part) existing.Text = part;
                cursor = existing.NextInline;
                continue;
            }
            var run = new Run(part) { Tag = style };
            if (style.HasFlag(DiveStyle.Strong)) run.FontWeight = FontWeights.Bold;
            if (style.HasFlag(DiveStyle.Emphasis)) run.FontStyle = FontStyles.Italic;
            if (style.HasFlag(DiveStyle.Heading)) run.FontSize = block.FontSize + 1;
            if (style.HasFlag(DiveStyle.Quote)) run.SetResourceReference(TextElement.ForegroundProperty, "DiveMuted");
            if (style.HasFlag(DiveStyle.Code))
            {
                run.FontFamily = Mono;
                run.SetResourceReference(TextElement.BackgroundProperty, "DiveCode");
                run.Foreground = Brushes.White;
            }
            if (style.HasFlag(DiveStyle.Link)) run.SetResourceReference(TextElement.ForegroundProperty, "DiveAccent");
            if (style.HasFlag(DiveStyle.Deleted)) run.TextDecorations = TextDecorations.Strikethrough;
            if (cursor == null) lines.Add(run);
            else
            {
                var old = cursor;
                cursor = old.NextInline;
                lines.InsertBefore(old, run);
                lines.Remove(old);
            }
        }
        while (cursor != null)
        {
            var old = cursor;
            cursor = old.NextInline;
            lines.Remove(old);
        }
    }
}
