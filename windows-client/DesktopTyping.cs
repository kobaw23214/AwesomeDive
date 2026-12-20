using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Pogo.WindowsClient;

// Lease-local, single-observation evidence. Only the three fixed labels can
// leave the worker. Never retain the UIA value, or expose a handle or digest.
internal sealed class DesktopTyping
{
    internal const string Keyboard = "Focused keyboard input";
    internal const string Field = "Focused text field";
    internal const string Confirmed = "Confirmed focused input";

    private readonly ScreenWindow window;
    private readonly string focus;
    private readonly byte[] digest;

    private DesktopTyping(ScreenWindow window, string focus, string text)
    {
        this.window = window;
        this.focus = focus;
        digest = SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()));
    }

    internal static DesktopTyping? After(ScreenWindow window, string? focus, bool editable,
        DesktopAction action, ActionOutcome result) =>
        !window.Shell && editable && !string.IsNullOrEmpty(focus) && result.Status == "verified" &&
        action is { Kind:"type", Ref:"keyboard", Text:{ Length:>0 } }
            ? new DesktopTyping(window, focus, action.Text) : null;

    // The caller checks the focused element's role, sensitivity and writable
    // status first. No value is read for unrelated windows or fields.
    internal bool Matches(ScreenWindow current, string id, Func<string?> value)
    {
        if (current.Shell || id != focus || !window.Same(current)) return false;
        if (value() is not { Length: > 0 and <= 2048 } actual) return false;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(actual.AsSpan()),hash);
        bool matched = CryptographicOperations.FixedTimeEquals(digest,hash);
        CryptographicOperations.ZeroMemory(hash);
        return matched;
    }
}
