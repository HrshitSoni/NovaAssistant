using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nova.MacAgent.Computer;

public class MacInputController
{
    private const uint MouseDown = 1;
    private const uint MouseUp = 2;

    private const uint LeftMouseDown = 1;
    private const uint LeftMouseUp = 2;

    private const uint KeyDown = 10;
    private const uint KeyUp = 11;

    private const uint ScrollWheel = 22;

    private const uint HIDEventTap = 0;

    private const uint KeyboardType = 0;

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

    public void Click(int x, int y)
    {
        // The screenshot is captured in Retina pixels.
        // CoreGraphics mouse events use macOS logical points.
        //
        // MacBook Air M3 Retina:
        // Screenshot: 2560 x 1664
        // Mouse space: 1280 x 832
        //
        // Therefore convert screenshot coordinates to logical coordinates.

        const double retinaScale = 2.0;
        //const double yOffset = 3.0;


        var logicalX = x / retinaScale;
        var logicalY = y / retinaScale;

        var point = new CGPoint(
            logicalX,
            logicalY);

        var down = CGEventCreateMouseEvent(
            IntPtr.Zero,
            MouseDown,
            point,
            LeftMouseDown);

        var up = CGEventCreateMouseEvent(
            IntPtr.Zero,
            MouseUp,
            point,
            LeftMouseUp);

        if (down == IntPtr.Zero || up == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "Failed to create mouse event.");
        }

        try
        {
            CGEventPost(HIDEventTap, down);
            CGEventPost(HIDEventTap, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }

        Console.WriteLine(
            $"Clicked screenshot coordinate ({x}, {y}) " +
            $"-> macOS coordinate ({logicalX}, {logicalY})");
    }

    public void DoubleClick(int x, int y)
    {
        const double retinaScale = 2.0;

        var logicalX = x / retinaScale;
        var logicalY = y / retinaScale;

        var point = new CGPoint(
            logicalX,
            logicalY);

        var down1 = CGEventCreateMouseEvent(
            IntPtr.Zero,
            MouseDown,
            point,
            LeftMouseDown);

        var up1 = CGEventCreateMouseEvent(
            IntPtr.Zero,
            MouseUp,
            point,
            LeftMouseUp);

        var down2 = CGEventCreateMouseEvent(
            IntPtr.Zero,
            MouseDown,
            point,
            LeftMouseDown);

        var up2 = CGEventCreateMouseEvent(
            IntPtr.Zero,
            MouseUp,
            point,
            LeftMouseUp);

        if (down1 == IntPtr.Zero ||
            up1 == IntPtr.Zero ||
            down2 == IntPtr.Zero ||
            up2 == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "Failed to create double-click mouse events.");
        }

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

        Console.WriteLine(
            $"Double-clicked screenshot coordinate ({x}, {y}) " +
            $"-> macOS coordinate ({logicalX}, {logicalY})");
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
        var keyCode = GetKeyCode(key);

        PressVirtualKey(keyCode);

        Console.WriteLine(
            $"Pressed key: {key}");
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

    private static void PressVirtualKey(ushort keyCode)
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
            CGEventPost(HIDEventTap, down);
            CGEventPost(HIDEventTap, up);
        }
        finally
        {
            CFRelease(down);
            CFRelease(up);
        }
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