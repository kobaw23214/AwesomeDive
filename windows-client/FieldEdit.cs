using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Pogo.WindowsClient;

// Selection offsets are UTF-16, as in Win32 EDIT. Keep every edit on a
// grapheme boundary. No UIA text or selection is returned to the gateway.
internal readonly record struct Selection(int Start, int End)
{
    internal static Selection Caret(int at) => new(at, at);
}

internal readonly record struct FieldEdit(string Value, Selection Selection)
{
    private static bool Plain(string text) => text.Length <= 2048 && text.EnumerateRunes().Count() <= 1024 &&
        !text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    // A provider can report a split surrogate or an offset in a combining
    // sequence. Never guess which adjacent text the user meant to remove.
    internal static FieldEdit? Plan(string text, Selection current, DesktopAction action, int? point = null, int? end = null)
    {
        if (!Plain(text)) return null;
        int[] positions = [.. StringInfo.ParseCombiningCharacters(text), text.Length];
        int Index(int offset) => Array.BinarySearch(positions, offset);
        int lo = Index(current.Start), hi = Index(current.End), last = positions.Length - 1;
        if (lo < 0 || hi < lo) return null;
        FieldEdit Select(int a, int b) => new(text, new(positions[a], positions[b]));
        FieldEdit Caret(int i) => Select(i, i);
        int Group(int i)
        {
            var rune = Rune.GetRuneAt(text, positions[i]);
            if (Rune.IsWhiteSpace(rune)) return 0;
            return Rune.IsLetterOrDigit(rune) || rune.Value == '_' ? 1 : 2;
        }
        int WordStart(int pos)
        {
            int kind = Group(pos);
            while (pos > 0 && Group(pos - 1) == kind) pos--;
            return pos;
        }
        int WordEnd(int pos)
        {
            int kind = Group(pos);
            while (pos < last && Group(pos) == kind) pos++;
            return pos;
        }

        string replacement = "";
        switch (action.Kind, action.Key)
        {
            case ("click", null) when point is int x && Index(x) >= 0: return Caret(Index(x));
            case ("drag", null) when point is int a && end is int b && a != b && Index(a) >= 0 && Index(b) >= 0:
                return Select(Index(Math.Min(a, b)), Index(Math.Max(a, b)));
            case ("double_click", null) when point is int word && Index(word) >= 0 && word < text.Length:
                return Select(WordStart(Index(word)), WordEnd(Index(word)));
            case ("press", "home"): return Caret(0);
            case ("press", "end"): return Caret(last);
            case ("press", "left"): return Caret(lo == hi ? Math.Max(0, lo - 1) : lo);
            case ("press", "right"): return Caret(lo == hi ? Math.Min(last, hi + 1) : hi);
            case ("hotkey", "ctrl+a"): return Select(0, last);
            case ("hotkey", "shift+home"): return Select(0, hi);
            case ("hotkey", "shift+end"): return Select(lo, last);
            case ("hotkey", "shift+left"): return Select(Math.Max(0, lo - 1), hi);
            case ("hotkey", "shift+right"): return Select(lo, Math.Min(last, hi + 1));
            case ("hotkey", "ctrl+left"):
                while (lo > 0 && Group(lo - 1) == 0) lo--;
                return Caret(lo == 0 ? 0 : WordStart(lo - 1));
            case ("hotkey", "ctrl+right"):
                if (hi < last) hi = WordEnd(hi);
                while (hi < last && Group(hi) == 0) hi++;
                return Caret(hi);
            case ("press", "backspace"):
                if (lo == hi) lo--;
                if (lo < 0) return null;
                break;
            case ("press", "delete"):
                if (lo == hi) hi++;
                if (hi > last) return null;
                break;
            case ("insert", null) when !string.IsNullOrEmpty(action.Text):
                replacement = action.Text;
                break;
            default: return null;
        }
        string value = text[..positions[lo]] + replacement + text[positions[hi]..];
        int caret = positions[lo] + replacement.Length;
        if (!Plain(value) || caret != value.Length &&
            Array.BinarySearch(StringInfo.ParseCombiningCharacters(value), caret) < 0) return null;
        return new(value, Selection.Caret(caret));
    }
}
