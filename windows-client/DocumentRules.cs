using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Pogo.WindowsClient;

// Pure checks, shared by preview, execution and the cross-platform tests.
internal static class DocumentRules
{
    internal static readonly Regex Secret = new(
        "password|passcode|passphrase|验证码|口令|密码|密钥|支付|银行卡|身份证|机密|保密|令牌|密码箱|登录|sign.?in|log.?in|secret|credential|private.?key|token|one.?time|credit.?card|cvv|\\b(pin|otp|mfa|2fa)\\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Chinese Office 2021 returns the localized code even for NumberFormat.
    internal static bool PlainFormat(object? format) => format is "General" or "G/通用格式" or "@";

    internal static object? PlainValue(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 256 || Secret.IsMatch(text)) return null;
        // Parse decimals ourselves. Text must start with a letter and cannot
        // contain control characters, formula delimiters or hidden prefixes.
        if (Regex.IsMatch(text, @"\A-?(0|[1-9][0-9]*)(\.[0-9]+)?\z") &&
            text.Count(char.IsAsciiDigit) <= 15)
            return double.Parse(text, CultureInfo.InvariantCulture);
        return Regex.IsMatch(text, @"\A\p{L}[\p{L}\p{Nd} _.,。，！、（）()\-]*\z") ? text : null;
    }

    // A foreground-only grant has no file picker and must see positive
    // evidence from both WinUI surfaces. Never infer a path from the title.
    internal static string? ForegroundName(string caption, string tabName)
    {
        int end = caption.LastIndexOf(" - ", StringComparison.Ordinal);
        if (end is < 5 or > 255) return null;
        var name = caption[..end];
        if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || name != name.Trim() ||
            name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|', '●', '•']) >= 0 ||
            name.Any(char.IsControl) || name.StartsWith("未保存", StringComparison.Ordinal) ||
            name.StartsWith("(未保存)", StringComparison.Ordinal) || name.StartsWith("（未保存）", StringComparison.Ordinal) ||
            name.StartsWith("(Unsaved)", StringComparison.OrdinalIgnoreCase) || Secret.IsMatch(name) ||
            !ForegroundTab(name, caption, tabName, clean: true)) return null;
        return name;
    }

    internal static bool ForegroundTab(string name, string caption, string tabName, bool clean)
    {
        if (!MatchesTitle(name, caption, tabName, requireClean: clean) ||
            !tabName.StartsWith(name + ". ", StringComparison.OrdinalIgnoreCase)) return false;
        var status = tabName[(name.Length + 2)..].TrimEnd('.', '。');
        return clean ? status is "未修改" or "Not modified" or "Unmodified" :
            status is "已修改" or "已更改" or "未保存" or "Modified" or "Unsaved" or "Unsaved changes";
    }

    // WinUI exposes a window caption and a separate localized accessibility
    // label. Only strip known modified indicators around the exact basename.
    internal static bool MatchesTitle(string fileName, string caption, string tabName, bool requireClean)
    {
        const StringComparison compare = StringComparison.OrdinalIgnoreCase;
        int end = caption.LastIndexOf(" - ", StringComparison.Ordinal);
        if (end < 1 || caption[(end + 3)..] is not ("Notepad" or "记事本")) return false;
        bool Matches(string name, bool tab)
        {
            if (name.Equals(fileName, compare)) return true;
            if (!tab || !name.StartsWith(fileName + ". ", compare)) return false;
            string status = name[(fileName.Length + 2)..].TrimEnd('.', '。');
            return !requireClean || status is "未修改" or "Not modified" or "Unmodified";
        }
        bool Check(string name, bool tab)
        {
            if (Matches(name, tab)) return true;
            if (requireClean) return false;
            foreach (string marker in new[] { "*", "●", "•", "未保存", "(未保存)", "（未保存）", "(Unsaved)" })
                if ((name.StartsWith(marker, compare) && Matches(name[marker.Length..].TrimStart(), tab)) ||
                    (name.EndsWith(marker, compare) && Matches(name[..^marker.Length].TrimEnd(), tab)))
                    return true;
            return false;
        }
        return Check(caption[..end], false) && Check(tabName, true);
    }

    internal static bool IsSaveLabel(string name)
    {
        const string shortcut = "Ctrl+S";
        if (name.EndsWith(shortcut, StringComparison.OrdinalIgnoreCase))
            name = name[..^shortcut.Length].TrimEnd();
        return name is "保存" or "保存(S)" or "Save";
    }
}
