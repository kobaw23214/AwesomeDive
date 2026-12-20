using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Pogo.WindowsClient;

[Flags]
internal enum DiveStyle
{
    Normal = 0, Strong = 1, Emphasis = 2, Code = 4, Heading = 8,
    Quote = 16, Link = 32, Deleted = 64
}

// Display-only Markdown subset for the small native overlay. No XAML, HTML,
// URI resolution, images or other resources are constructed from a reply.
internal static class DiveMarkdown
{
    private static readonly Regex Inline = new("""
        \\(?<escape>[*`_~\[\]]) | `(?<code>[^`]+)`
        | !?\[(?<label>[^\]]+)\]\((?:[^()]|\([^()]*\))*\)
        | \*\*(?<strong>[^*]+)\*\* | __(?<strong>[^_]+)__
        | \*(?<em>[^*]+)\* | _(?<em>[^_]+)_
        | ~~(?<del>[^~]+)~~
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);

    // agent_text is a single-line, byte-limited preview. Recover line breaks
    // only from the matching completed reply, never from a stale/draft entry.
    internal static string Preview(string preview, DiveLine? latest)
    {
        if (preview.Length == 0 || latest is not { Mine: false }) return preview;
        // The server trims up to three bytes to avoid splitting a UTF-8
        // rune and one trailing space when fitting the 400-byte limit.
        bool clipped = preview.EndsWith('…') && Encoding.UTF8.GetByteCount(preview) >= 396;
        var expected = clipped ? preview[..^1] : preview;
        string source = latest.Text;
        int matched = 0;
        bool space = false;
        for (int i = 0; i < Math.Min(source.Length, 2048); i++)
        {
            char c = source[i];
            if (char.IsWhiteSpace(c)) { space = matched != 0; continue; }
            if (space && expected[matched++] != ' ') return preview;
            space = false;
            if (matched == expected.Length || c != expected[matched++]) return preview;
            if (matched == expected.Length)
            {
                if (clipped) return source[..(i+1)] + "…";
                return i+1 == source.Length ? source : preview;
            }
        }
        return preview;
    }

    internal static string Summary(DiveLine line, string you = "你")
    {
        string text = line.Text;
        if (!line.Mine)
        {
            var plain = new StringBuilder();
            foreach (var run in Parse(text[..Math.Min(text.Length, 2048)]))
                plain.Append(run.Text);
            text = plain.ToString();
        }
        if (text.Length > 100)
            text = text[..(char.IsHighSurrogate(text[99]) ? 99 : 100)] + "…";
        return (line.Mine ? you + " · " : "Agent · ") + text.Replace('\n',' ');
    }

    // Bound the number of WPF inlines for pathological replies. The fallback
    // preserves every character of a long history entry and its scroll range.
    internal static IReadOnlyList<(string Text, DiveStyle Style)> Parse(string source)
    {
        const int maxRuns = 1024;
        if (source.Length > 65536) return [(source, DiveStyle.Normal)];
        var runs = new List<(string, DiveStyle)>();
        var pending = new StringBuilder();
        var current = DiveStyle.Normal;

        void Add(string text, DiveStyle style)
        {
            if (text.Length == 0) return;
            if (current != style && pending.Length != 0)
            {
                runs.Add((pending.ToString(),current));
                pending.Clear();
            }
            current = style;
            pending.Append(text);
        }

        void Inlines(string body, DiveStyle style, int depth = 0)
        {
            if (depth >= 3) { Add(body, style); return; }
            int start = 0;
            foreach (Match match in Inline.Matches(body))
            {
                if (runs.Count >= maxRuns) return;
                if (body[match.Index] == '_' && match.Index > 0 &&
                    char.IsAsciiLetterOrDigit(body[match.Index-1])) continue; // file_name_v1
                Add(body[start..match.Index], style);
                var g = match.Groups;
                if (g["escape"].Success) Add(g["escape"].Value, style);
                else if (g["code"].Success) Add(g["code"].Value, style | DiveStyle.Code);
                else if (g["label"].Success) Inlines(g["label"].Value, style | DiveStyle.Link, depth+1);
                else if (g["strong"].Success) Inlines(g["strong"].Value, style | DiveStyle.Strong, depth+1);
                else if (g["em"].Success) Inlines(g["em"].Value, style | DiveStyle.Emphasis, depth+1);
                else Inlines(g["del"].Value, style | DiveStyle.Deleted, depth+1);
                start = match.Index + match.Length;
            }
            Add(body[start..], style);
        }

        string? fence = null;
        bool first = true;
        foreach (string line in source.Split('\n'))
        {
            string body = line.TrimStart();
            if (fence != null && body.StartsWith(fence, StringComparison.Ordinal) &&
                body.Trim(fence[0]).Trim().Length == 0)
            {
                fence = null;
                continue;
            }
            if (fence == null && (body.StartsWith("```", StringComparison.Ordinal) ||
                body.StartsWith("~~~", StringComparison.Ordinal)))
            {
                fence = body[..3];
                continue;
            }
            if (!first) Add("\n", DiveStyle.Normal);
            first = false;
            if (runs.Count >= maxRuns) return [(source, DiveStyle.Normal)];
            if (fence != null) { Add(line, DiveStyle.Code); continue; }

            var style = DiveStyle.Normal;
            Add(line[..(line.Length-body.Length)], style);
            if (body.StartsWith("> ", StringComparison.Ordinal))
            {
                style = DiveStyle.Quote;
                Add("▎ ",style);
                body = body[2..];
            }
            int hashes = body.Length - body.TrimStart('#').Length;
            if (hashes is >= 1 and <= 6 && hashes < body.Length && body[hashes] == ' ')
            {
                style |= DiveStyle.Heading | DiveStyle.Strong;
                body = body[(hashes+1)..];
            }
            else if (body.Length >= 2 && body[0] is '*' or '-' or '+' && body[1] == ' ')
            {
                Add("•  ",style);
                body = body[2..];
            }

            Inlines(body, style);
            if (runs.Count >= maxRuns) return [(source, DiveStyle.Normal)];
        }
        if (pending.Length != 0) runs.Add((pending.ToString(),current));
        return runs.Count == 0 && source.Length != 0 ? [(source, DiveStyle.Normal)] : runs;
    }
}
