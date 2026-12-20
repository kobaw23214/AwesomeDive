using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace Pogo.WindowsClient;

// INPUT is DWORD + alignment + union. Pogo Dive ships only Windows x64.
internal static class FullDesktopInput
{
    [StructLayout(LayoutKind.Explicit, Size=40)]
    internal struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint Flags;
        [FieldOffset(32)] public nuint MouseTag;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint KeyboardFlags;
        [FieldOffset(24)] public nuint KeyTag;
    }

    [DllImport("user32.dll", SetLastError=true)]
    private static extern uint SendInput(uint count, [In] Input[] events, int size);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    private static readonly Regex UnsafeText = new(
        @"^\s*(?!https?://)[a-z][a-z0-9+.-]*:|^[a-z]:[\\/]|^\\\\|[\u202a-\u202e\u2066-\u2069]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ShellText = new(@"^[\p{L}\p{N} .-]{1,60}$", RegexOptions.CultureInvariant);
    internal static readonly uint Marker = (uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);

    private static Input Mouse(uint flag, int x=0, int y=0, int data=0) =>
        new() { X=x, Y=y, Flags=flag, Data=data, MouseTag=Marker };
    private static Input Key(ushort key, bool up=false, ushort scan=0) =>
        new() { Type=1, Key=key, Scan=scan, KeyboardFlags=(up?2u:0) | (key==0?4u:
            key is 0x5b or >=0x21 and <=0x28 or 0x2e ? 1u : 0), KeyTag=Marker };

    // No arbitrary virtual key, system launcher path, clipboard, command,
    // script URI or device handle is accepted.
    internal static Input[] Build(DesktopAction a, ScreenLayout layout, bool shell)
    {
        var events = new List<Input>();
        void Stroke(ushort key,ushort modifier=0,ushort second=0)
        {
            if (modifier!=0) events.Add(Key(modifier));
            if (second!=0) events.Add(Key(second));
            events.Add(Key(key)); events.Add(Key(key,true));
            if (second!=0) events.Add(Key(second,true));
            if (modifier!=0) events.Add(Key(modifier,true));
        }
        void Position(int x,int y)
        {
            var p = layout.Absolute(x,y);
            events.Add(Mouse(0xc001,p.X,p.Y)); // MOVE | ABSOLUTE | VIRTUALDESK
        }
        if (a.Edit || a.Kind=="set_value")
        {
            if (a.Ref!="keyboard") throw new InvalidOperationException();
            if (a.Kind is "press" or "hotkey")
            {
                if (!DesktopAction.KeyAllowed(a.Kind,a.Key,true)) throw new InvalidOperationException();
                var parts=a.Key!.Split('+');
                ushort code=parts[^1] switch {
                    "home"=>0x24, "end"=>0x23, "left"=>0x25, "right"=>0x27, "up"=>0x26, "down"=>0x28,
                    "backspace"=>8, "delete"=>0x2e, "enter"=>13, "tab"=>9, "space"=>32, "escape"=>27, "win"=>0x5b,
                    "pageup"=>0x21, "pagedown"=>0x22,
                    "f1"=>0x70, "f2"=>0x71, "f3"=>0x72, "f4"=>0x73, "f5"=>0x74, "f6"=>0x75,
                    "f7"=>0x76, "f8"=>0x77, "f9"=>0x78, "f10"=>0x79, "f11"=>0x7a, "f12"=>0x7b,
                    "a"=>0x41, "d"=>0x44, "e"=>0x45, "f"=>0x46, "i"=>0x49, "l"=>0x4c, "r"=>0x52, "s"=>0x53, "t"=>0x54,
                    "0"=>0x30, "plus"=>0xbb, "minus"=>0xbd,
                    _=> throw new InvalidOperationException()
                };
                ushort modifier=parts.Length==1 ? (ushort)0 : parts[0] switch {
                    "alt"=>(ushort)0x12, "ctrl"=>(ushort)0x11, "shift"=>(ushort)0x10, "win"=>(ushort)0x5b,
                    _=>throw new InvalidOperationException()
                };
                // Don't turn an Explorer address bar or Start search into
                // an arbitrary command dispatcher.
                if (shell && a.Key is "ctrl+l" or "delete" or "ctrl+t" or "f4" or "f6") throw new InvalidOperationException();
                ushort second=parts.Length switch {
                    1 or 2 => 0,
                    3 when parts[1]=="shift" => 0x10,
                    _ => throw new InvalidOperationException()
                };
                Stroke(code,modifier,second);
            }
            else
            {
                var text=a.Text;
                if (string.IsNullOrEmpty(text) || text.Length>2048 || text.Any(char.IsControl) ||
                    UnsafeText.IsMatch(text) || (shell && (!ShellText.IsMatch(text) || !ScreenWindow.Allowed(text))))
                    throw new InvalidOperationException();
                if (a.Kind is "type" or "set_value") Stroke(0x41,0x11);
                // A surrogate pair is intentionally two UTF-16 packets.
                foreach (char c in text) { events.Add(Key(0,false,c)); events.Add(Key(0,true,c)); }
            }
        }
        else
        {
            Position(a.X,a.Y);
            switch (a.Kind)
            {
                case "move": break;
                case "click": case "double_click":
                    events.Add(Mouse(2)); events.Add(Mouse(4));
                    if (a.Kind=="double_click") { events.Add(Mouse(2)); events.Add(Mouse(4)); }
                    break;
                case "right_click": events.Add(Mouse(8)); events.Add(Mouse(16)); break;
                case "drag" when a.ToX is int endX && a.ToY is int endY:
                    events.Add(Mouse(2));
                    for (int i=1;i<=12;i++) Position(a.X+(endX-a.X)*i/12,a.Y+(endY-a.Y)*i/12);
                    events.Add(Mouse(4));
                    break;
                case "wheel" when a.Steps is >=1 and <=5 && a.Direction is "up" or "down":
                    events.Add(Mouse(0x800,data:a.Steps*(a.Direction=="down"?-120:120))); break;
                default: throw new InvalidOperationException();
            }
        }
        return events.ToArray();
    }

    // Check only conflicting modifiers and mouse buttons, never pointer
    // position, typed characters, or system-wide "last input" timestamps.
    private static readonly int[] ChordKeys = [1,2,4,0x10,0x11,0x12,0x5b,0x5c];
    private static bool ChordFree() => ChordKeys.All(key => GetAsyncKeyState(key) >= 0);

    internal static bool WaitForRelease(CancellationToken ct) =>
        WaitForRelease(ct, ChordFree, () => ct.WaitHandle.WaitOne(15));

    internal static bool WaitForRelease(CancellationToken ct, Func<bool> free, Func<bool> wait)
    {
        for (int i=0; i<=40 && !ct.IsCancellationRequested; i++)
        {
            if (free()) return true;
            if (i==40 || wait()) break;
        }
        return false;
    }

    // The native return count refers to this exact batch. An unrelated
    // local input cannot be used as its receipt. Application effects must
    // still be checked against a new observation.
    internal static ActionOutcome Inject(Input[] events, Action preflight, CancellationToken ct) =>
        Dispatch(events, preflight, ct, ChordFree, batch => SendInput((uint)batch.Length,batch,Marshal.SizeOf<Input>()));

    internal static ActionOutcome Dispatch(Input[] events, Action preflight, CancellationToken ct,
        Func<bool> free, Func<Input[],uint> submit)
    {
        try
        {
            if (IntPtr.Size!=8 || events.Length==0 || ct.IsCancellationRequested || !free()) return new("not_executed");
            preflight();
            if (!free() || ct.IsCancellationRequested) return new("not_executed");
            uint sent=submit(events);
            if (sent==0) return new("not_executed");
            if (sent!=events.Length || ct.IsCancellationRequested) return new("unknown");
            return new("verified","ui_state");
        }
        finally { Array.Clear(events); }
    }
}
