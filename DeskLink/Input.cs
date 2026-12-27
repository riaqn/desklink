using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DeskLink.Api;
using Mouse = DeskLink.Api.Mouse;

namespace DeskLink;

internal static class Input
{
    internal static readonly nuint Tag = CreateTag();

    // Count only real button, wheel and keyboard events. Windows can
    // coalesce or omit mouse moves, including moves to the current pixel.
    private static int pending;
    // Only the guard thread starts a hold, waits and processes hook callbacks.
    // The worker can return before the last submitted event reaches the hook.
    private static TaskCompletionSource? drained;
    internal static void StartHold()
    {
        Interlocked.Exchange(ref pending, 0);
        drained?.TrySetCanceled();
        drained = null;
    }

    internal static void Observed()
    {
        if (Interlocked.Decrement(ref pending) == 0) drained?.TrySetResult();
    }

    internal static Task WaitForDrainAsync(CancellationToken cancel)
    {
        if (Volatile.Read(ref pending) == 0) return Task.CompletedTask;
        drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return drained.Task.WaitAsync(cancel);
    }

    // Windows narrows MOUSEINPUT.dwExtraInfo to 32-bit ULONG inside win32k's MOUSE_INPUT_DATA
    // and zero-extends it back to ULONG_PTR in MSLLHOOKSTRUCT. Keep the tag within 32 bits
    // (outside the 0xFF5157xx pen/touch MI_WP_SIGNATURE prefix) so WH_MOUSE_LL matches.
    private static nuint CreateTag()
    {
        Span<byte> bytes = stackalloc byte[4];
        uint value;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            value = BitConverter.ToUInt32(bytes);
        } while (value == 0 || (value & 0xFFFFFF00u) == 0xFF515700u);
        return value;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X, Y, Data; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public nuint Extra; }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, NativeInput[] input, int size);

    private static uint Submit(NativeInput[] input, int size)
    {
        static bool Counted(NativeInput item) => item.Type == 1 || (item.Data.Mouse.Flags & 1) == 0;
        Interlocked.Add(ref pending, input.Count(Counted));
        uint sent = SendInput((uint)input.Length, input, size);
        if (sent < input.Length) Interlocked.Add(ref pending, -input.Skip((int)sent).Count(Counted));
        return sent;
    }

    private static void Send(CancellationToken cancel, params NativeInput[] input)
    {
        var size = Marshal.SizeOf<NativeInput>();
        cancel.ThrowIfCancellationRequested();
        var sent = Submit(input, size);
        if (sent == input.Length) return;
        // A short write can leave keys or mouse buttons down. Release only those
        // pressed by the accepted prefix. Do not replay clicks or typed text.
        var releases = new Stack<NativeInput>();
        for (var i = 0; i < sent; i++)
        {
            var item = input[i];
            if (item.Type == 1)
            {
                if ((item.Data.Key.Flags & 2) == 0)
                {
                    item.Data.Key.Flags |= 2;
                    releases.Push(item);
                }
                else releases.TryPop(out _);
            }
            else if (item.Data.Mouse.Flags is 2 or 8 or 32)
                releases.Push(Pointer(item.Data.Mouse.Flags << 1));
            else if (item.Data.Mouse.Flags is 4 or 16 or 64)
                releases.TryPop(out _);
        }
        if (releases.Count != 0) Submit(releases.ToArray(), size);
        throw ApiError.Conflict("Windows did not accept all input events. Check focus and application privileges.");
    }

    private static NativeInput Key(ushort vk, ushort scan, uint flags) =>
        new() { Type = 1, Data = new() { Key = new() { Vk = vk, Scan = scan, Flags = flags, Extra = Tag } } };

    internal static object Text(TypeText request, CancellationToken cancel)
    {
        if (request.Text.Length is < 1 or > 4096) throw ApiError.Bad("Supply 1–4096 UTF-16 characters.");
        var input = new List<NativeInput>();
        foreach (var c in request.Text)
        {
            input.Add(Key(0, c, 4)); // KEYEVENTF_UNICODE
            input.Add(Key(0, c, 6)); // KEYEVENTF_UNICODE | KEYEVENTF_KEYUP
        }
        Send(cancel, input.ToArray());
        return new { ok = true };
    }

    private static ushort VirtualKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw ApiError.Bad("A key name is required.");
        var key = name.ToUpperInvariant();
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key[0];
        if (key.StartsWith('F') && int.TryParse(key[1..], out var n) && n is >= 1 and <= 24)
            return (ushort)(111 + n);
        return key switch
        {
            "CTRL" or "CONTROL" => 17, "SHIFT" => 16, "ALT" => 18, "WIN" => 91,
            "ENTER" => 13, "TAB" => 9, "BACKSPACE" => 8, "ESC" or "ESCAPE" => 27,
            "SPACE" => 32, "PAGEUP" => 33, "PAGEDOWN" => 34, "END" => 35, "HOME" => 36,
            "LEFT" => 37, "UP" => 38, "RIGHT" => 39, "DOWN" => 40, "INSERT" => 45,
            "DELETE" => 46, "PLUS" => 187, "MINUS" => 189, "COMMA" => 188, "PERIOD" => 190,
            _ => throw ApiError.Bad("Unknown key name.")
        };
    }

    internal static object Chord(KeyChord request, CancellationToken cancel)
    {
        if (request.Keys.Length is < 1 or > 8) throw ApiError.Bad("Supply 1–8 keys.");
        var keys = request.Keys.Select(VirtualKey).ToArray();
        if (keys.Distinct().Count() != keys.Length) throw ApiError.Bad("Duplicate key.");
        static uint Flags(ushort vk) => vk is >= 33 and <= 40 or 45 or 46 or 91 ? 1u : 0u;
        Send(cancel, keys.Select(k => Key(k, 0, Flags(k)))
            .Concat(keys.Reverse().Select(k => Key(k, 0, Flags(k) | 2))).ToArray());
        return new { ok = true };
    }

    private static NativeInput Pointer(uint flags, int data = 0, int x = 0, int y = 0) =>
        new() { Data = new() { Mouse = new() { Flags = flags, Data = data, X = x, Y = y, Extra = Tag } } };

    private static NativeInput Move(Rectangle desktop, int x, int y)
    {
        // Map the pixel centre into SendInput's absolute virtual desktop space.
        static int Normalize(int pixel, int origin, int span) =>
            Math.Clamp((int)((((long)pixel - origin) * 65536 + 32768) / span), 0, 65535);
        return Pointer(0xC001, 0, Normalize(x, desktop.Left, desktop.Width), Normalize(y, desktop.Top, desktop.Height));
    }

    internal static object MouseAction(Mouse request, CancellationToken cancel)
    {
        var desktop = SystemInformation.VirtualScreen;
        static void Validate(int x, int y)
        {
            if (WindowManager.MonitorFromPoint(new Point(x, y), 0) == 0)
                throw ApiError.Bad("Coordinates must be on a display.");
        }
        Validate(request.X, request.Y);
        var move = Move(desktop, request.X, request.Y);
        var (down, up) = request.Button switch
        {
            "left" or null => (Pointer(2), Pointer(4)),
            "right" => (Pointer(8), Pointer(16)),
            "middle" => (Pointer(32), Pointer(64)),
            _ => throw ApiError.Bad("Use left, right or middle.")
        };
        switch (request.Action)
        {
            case "move": Send(cancel, move); break;
            case "click": Send(cancel, move, down, up); break;
            case "doubleClick": Send(cancel, move, down, up, down, up); break;
            case "scroll":
                if (request.Delta is not int delta || delta is 0 or < -12000 or > 12000)
                    throw ApiError.Bad("Use a nonzero wheel delta between -12000 and 12000.");
                Send(cancel, move, Pointer(0x800, delta));
                break;
            case "drag":
                if (request.ToX is not int x || request.ToY is not int y ||
                    request.DurationMs is < 16 or > 3000)
                    throw ApiError.Bad("Supply toX, toY and optionally durationMs (16–3000).");
                Validate(x, y);
                var ms = request.DurationMs ?? 320;
                var steps = ms / 16;
                Send(cancel, move, down);
                try
                {
                    for (var i = 1; i <= steps; i++)
                    {
                        if (cancel.WaitHandle.WaitOne(ms / steps)) cancel.ThrowIfCancellationRequested();
                        Send(cancel, Move(desktop, request.X + (x - request.X) * i / steps,
                            request.Y + (y - request.Y) * i / steps));
                    }
                }
                finally
                {
                    try { Send(CancellationToken.None, up); }
                    catch { if (!cancel.IsCancellationRequested) throw; }
                }
                break;
            default: throw ApiError.Bad("Use move, click, doubleClick, scroll or drag.");
        }
        return new { ok = true };
    }
}
