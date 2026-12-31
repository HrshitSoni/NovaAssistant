using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nova.MacAgent.Computer;

public class MacInputController
{
    private const uint LeftMouseDown = 1;
    private const uint LeftMouseUp = 2;
    private const uint RightMouseDown = 3;
    private const uint RightMouseUp = 4;
    private const uint MouseMoved = 5;

    private const uint MouseButtonLeft = 0;
    private const uint MouseButtonRight = 1;

    private const uint KeyDown = 10;
    private const uint KeyUp = 11;

    private const uint ScrollWheel = 22;

    private const uint HIDEventTap = 0;

    private const ulong FlagShift = 0x00020000;
    private const ulong FlagControl = 0x00040000;
    private const ulong FlagOption = 0x00080000;
    private const ulong FlagCommand = 0x00100000;

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGMainDisplayID();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern CGRect CGDisplayBounds(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreateMouseEvent(
        IntPtr source,
        uint mouseType,
        CGPoint mouseCursorPosition,
        uint mouseButton);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreateKeyboardEvent(
        IntPtr source,
        ushort virtualKey,
        bool keyDown);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGEventSetFlags(
        IntPtr eventRef,
        ulong flags);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGEventCreateScrollWheelEvent(
        IntPtr source,
        uint units,
        uint wheelCount,
        int wheel1);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGEventPost(
        uint tap,
        IntPtr eventRef);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CFRelease(
        IntPtr cf);

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint
    {
        public double X;
        public double Y;

        public CGPoint(double x, double y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGSize
    {
        public double Width;
        public double Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public CGPoint Origin;
        public CGSize Size;
    }

    private static CGPoint ToLogicalPoint(int x, int y, string coordSpace)
    {
        var mode = (coordSpace ?? "screenshot").Trim().ToLowerInvariant();
        if (mode == "logical")
            return new CGPoint(x, y);

        if (mode == "normalized")
        {
            var bounds = CGDisplayBounds(CGMainDisplayID());
            var width = bounds.Size.Width > 0 ? bounds.Size.Width : 1440.0;
            var height = bounds.Size.Height > 0 ? bounds.Size.Height : 900.0;
            var clampedX = Math.Clamp(x, 0, 1000);
            var clampedY = Math.Clamp(y, 0, 1000);
            return new CGPoint(
                bounds.Origin.X + (clampedX / 1000.0) * width,
                bounds.Origin.Y + (clampedY / 1000.0) * height);
        }

        // Legacy screenshot space (2x Retina pixels).
        const double retinaScale = 2.0;
        return new CGPoint(x / retinaScale, y / retinaScale);
    }

    public void Hover(int x, int y, string coordSpace = "normalized")
    {
        var point = ToLogicalPoint(x, y, coordSpace);
        var move = CGEventCreateMouseEvent(IntPtr.Zero, MouseMoved, point, MouseButtonLeft);
        if (move == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create mouse move event.");
        try
        {
            CGEventPost(HIDEventTap, move);
        }
        finally
        {
            CFRelease(move);
        }
        Console.WriteLine($"Hovered ({coordSpace}) ({x}, {y}) -> macOS logical ({point.X:0.#}, {point.Y:0.#})");
    }

    public void Click(int x, int y, string coordSpace = "screenshot")
    {
        var point = ToLogicalPoint(x, y, coordSpace);

        // Move cursor first so hover-revealed controls and Electron/SwiftUI views register pointer entry cleanly.
        var move = CGEventCreateMouseEvent(IntPtr.Zero, MouseMoved, point, MouseButtonLeft);
        if (move != IntPtr.Zero)
        {
            try { CGEventPost(HIDEventTap, move); }
            finally { CFRelease(move); }
            Thread.Sleep(35);
        }

        var down = CGEventCreateMouseEvent(IntPtr.Zero, LeftMouseDown, point, MouseButtonLeft);
        var up = CGEventCreateMouseEvent(IntPtr.Zero, LeftMouseUp, point, MouseButtonLeft);

        if (down == IntPtr.Zero || up == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create mouse event.");

        try
        {
            CGEventPost(HIDEventTap, down);
            Thread.Sleep(25);
            CGEventPost(HIDEventTap, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }

        Console.WriteLine($"Clicked ({coordSpace}) ({x}, {y}) -> macOS logical ({point.X:0.#}, {point.Y:0.#})");
    }

    public void RightClick(int x, int y, string coordSpace = "normalized")
    {
        var point = ToLogicalPoint(x, y, coordSpace);
        var move = CGEventCreateMouseEvent(IntPtr.Zero, MouseMoved, point, MouseButtonLeft);
        if (move != IntPtr.Zero)
        {
            try { CGEventPost(HIDEventTap, move); }
            finally { CFRelease(move); }
            Thread.Sleep(35);
        }

        var down = CGEventCreateMouseEvent(IntPtr.Zero, RightMouseDown, point, MouseButtonRight);
        var up = CGEventCreateMouseEvent(IntPtr.Zero, RightMouseUp, point, MouseButtonRight);
        if (down == IntPtr.Zero || up == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create right-click mouse event.");

        try
        {
            CGEventPost(HIDEventTap, down);
            Thread.Sleep(25);
            CGEventPost(HIDEventTap, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }

        Console.WriteLine($"Right-clicked ({coordSpace}) ({x}, {y}) -> macOS logical ({point.X:0.#}, {point.Y:0.#})");
    }

    public void DoubleClick(int x, int y, string coordSpace = "screenshot")
    {
        var point = ToLogicalPoint(x, y, coordSpace);
        var move = CGEventCreateMouseEvent(IntPtr.Zero, MouseMoved, point, MouseButtonLeft);
        if (move != IntPtr.Zero)
        {
            try { CGEventPost(HIDEventTap, move); }
            finally { CFRelease(move); }
            Thread.Sleep(35);
        }

        var down1 = CGEventCreateMouseEvent(IntPtr.Zero, LeftMouseDown, point, MouseButtonLeft);
        var up1 = CGEventCreateMouseEvent(IntPtr.Zero, LeftMouseUp, point, MouseButtonLeft);
        var down2 = CGEventCreateMouseEvent(IntPtr.Zero, LeftMouseDown, point, MouseButtonLeft);
        var up2 = CGEventCreateMouseEvent(IntPtr.Zero, LeftMouseUp, point, MouseButtonLeft);

        if (down1 == IntPtr.Zero || up1 == IntPtr.Zero || down2 == IntPtr.Zero || up2 == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create double-click mouse events.");

        try
        {
            CGEventPost(HIDEventTap, down1);
            CGEventPost(HIDEventTap, up1);
            Thread.Sleep(80);
            CGEventPost(HIDEventTap, down2);
            CGEventPost(HIDEventTap, up2);
        }
        finally
        {
            CFRelease(down1);
            CFRelease(up1);
            CFRelease(down2);
            CFRelease(up2);
        }

        Console.WriteLine($"Double-clicked ({coordSpace}) ({x}, {y}) -> macOS logical ({point.X:0.#}, {point.Y:0.#})");
    }
    public void Type(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (var character in text)
        {
            TypeCharacter(character);
        }

        Console.WriteLine(
            $"Typed {text.Length} characters.");
    }

    public void PressKey(string key)
    {
        var parts = (key ?? string.Empty)
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new ArgumentException("Key cannot be empty.");

        ulong flags = 0;
        var baseKey = parts[^1];
        for (var i = 0; i < parts.Length - 1; i++)
        {
            flags |= parts[i].ToLowerInvariant() switch
            {
                "cmd" or "command" or "meta" => FlagCommand,
                "shift" => FlagShift,
                "opt" or "option" or "alt" => FlagOption,
                "ctrl" or "control" => FlagControl,
                _ => 0
            };
        }

        var keyCode = GetKeyCode(baseKey);
        PressVirtualKey(keyCode, flags);

        Console.WriteLine($"Pressed key: {key}");
    }

    public void Scroll(int amount)
    {
        var scrollEvent = CGEventCreateScrollWheelEvent(
            IntPtr.Zero,
            0,
            1,
            amount);

        if (scrollEvent == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "Failed to create scroll event.");
        }

        try
        {
            CGEventPost(HIDEventTap, scrollEvent);
        }
        finally
        {
            CFRelease(scrollEvent);
        }

        Console.WriteLine(
            $"Scrolled: {amount}");
    }

    private static void PressVirtualKey(ushort keyCode, ulong flags = 0)
    {
        var down = CGEventCreateKeyboardEvent(
            IntPtr.Zero,
            keyCode,
            true);

        var up = CGEventCreateKeyboardEvent(
            IntPtr.Zero,
            keyCode,
            false);

        if (down == IntPtr.Zero || up == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "Failed to create keyboard event.");
        }

        try
        {
            if (flags != 0)
            {
                CGEventSetFlags(down, flags);
                CGEventSetFlags(up, flags);
            }
            CGEventPost(HIDEventTap, down);
            CGEventPost(HIDEventTap, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }
    }

    public void ClearFocusedField()
    {
        RunAppleScript("""
            tell application "System Events"
                keystroke "a" using command down
            end tell
            """);
        Thread.Sleep(40);
        PressKey("backspace");
        Thread.Sleep(40);
    }

    private static void TypeCharacter(char character)
    {
        var text = character.ToString();

        var script = $"""
            tell application "System Events"
                keystroke "{EscapeAppleScript(text)}"
            end tell
            """;

        RunAppleScript(script);
    }

    private static string EscapeAppleScript(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");
    }

    private static ushort GetKeyCode(string key)
    {
        return key.ToLowerInvariant() switch
        {
            "return" => 36,
            "enter" => 36,
            "tab" => 48,
            "space" => 49,
            "delete" => 51,
            "backspace" => 51,
            "escape" => 53,
            "esc" => 53,

            "left" => 123,
            "right" => 124,
            "down" => 125,
            "up" => 126,

            "a" => 0,
            "s" => 1,
            "d" => 2,
            "f" => 3,
            "h" => 4,
            "g" => 5,
            "z" => 6,
            "x" => 7,
            "c" => 8,
            "v" => 9,

            "b" => 11,
            "q" => 12,
            "w" => 13,
            "e" => 14,
            "r" => 15,
            "y" => 16,
            "t" => 17,

            "1" => 18,
            "2" => 19,
            "3" => 20,
            "4" => 21,
            "6" => 22,
            "5" => 23,
            "=" => 24,
            "9" => 25,
            "7" => 26,
            "-" => 27,
            "8" => 28,
            "0" => 29,

            "o" => 31,
            "u" => 32,
            "i" => 34,
            "p" => 35,
            "l" => 37,
            "j" => 38,
            "k" => 40,
            "n" => 45,
            "m" => 46,

            _ => throw new ArgumentException(
                $"Unsupported key: {key}")
        };
    }

    private static void RunAppleScript(string script)
    {
        using var process = new Process();

        process.StartInfo = new ProcessStartInfo
        {
            FileName = "osascript",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        process.Start();

        process.StandardInput.Write(script);
        process.StandardInput.Close();

        var error = process.StandardError.ReadToEnd();

        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"macOS input operation failed: {error}");
        }
    }
}