using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TodosFromAnywhere;

internal static class Native
{
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    internal static extern bool UnregisterHotKey(IntPtr window, int id);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        internal int X, Y;
    }

    internal static bool TryGetPointer(out System.Windows.Point location)
    {
        bool success = GetCursorPos(out var point);
        location = new System.Windows.Point(point.X, point.Y);
        return success;
    }

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetWindowText(IntPtr window, StringBuilder title, int maxCharacters);

    [DllImport("user32.dll")]
    internal static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")]
    internal static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    internal static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    internal static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll")]
    internal static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    internal static extern IntPtr SetClipboardData(uint format, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint RegisterClipboardFormat(string name);

    [DllImport("kernel32.dll")]
    internal static extern UIntPtr GlobalSize(IntPtr handle);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll")]
    internal static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GlobalFree(IntPtr handle);

    [DllImport("ole32.dll")]
    internal static extern IntPtr OleDuplicateData(IntPtr source, ushort format, uint flags);

    [DllImport("gdi32.dll")]
    internal static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll")]
    internal static extern bool DeleteEnhMetaFile(IntPtr handle);

    internal static uint ProcessIdForWindow(IntPtr handle)
    {
        GetWindowThreadProcessId(handle, out uint pid);
        return pid;
    }

    internal static bool CopyKeysHeld() =>
        KeyDown(0x10) || KeyDown(0x11) || KeyDown(0x12) || KeyDown(0x5B) || KeyDown(0x5C) || KeyDown(0x43);

    private static bool KeyDown(int key) => GetAsyncKeyState(key) < 0;

    internal static bool SendCopy() => SendControlKey(0x43);
    internal static bool SelectBrowserAddress() => SendControlKey(0x4C);

    internal static void DismissPopup()
    {
        Input[] inputs = [Key(0x1B, false), Key(0x1B, true)];
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == 1)
            SendInput(1, [Key(0x1B, true)], Marshal.SizeOf<Input>());
    }

    private static bool SendControlKey(ushort letter)
    {
        Input[] inputs = [Key(0x11, false), Key(letter, false), Key(letter, true), Key(0x11, true)];
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        // Release the injected keys if Windows only accepted part of the chord.
        if (sent is > 0 and < 4)
        {
            Input[] release = [Key(letter, true), Key(0x11, true)];
            SendInput((uint)release.Length, release, Marshal.SizeOf<Input>());
        }

        return sent >= 2;
    }

    private static Input Key(ushort key, bool up) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = up ? 2u : 0u } }
    };

    // INPUT contains a union. The mouse arm supplies its native size and alignment on x64 and ARM64.
    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] internal MouseInput Mouse;
        [FieldOffset(0)] internal KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort Key, Scan;
        internal uint Flags, Time;
        internal UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y;
        internal uint MouseData, Flags, Time;
        internal UIntPtr Extra;
    }
}
