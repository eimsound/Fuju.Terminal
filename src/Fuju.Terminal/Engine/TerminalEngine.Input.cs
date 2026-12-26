namespace Fuju.Terminal;

[Flags]
internal enum EngineMods : ushort
{
    None = 0, Shift = 1, Control = 2, Alt = 4, Super = 8, CapsLock = 16, NumLock = 32,
    RightShift = 64, RightControl = 128, RightAlt = 256, RightSuper = 512
}

internal enum EngineKeyAction { Release, Press, Repeat }
internal enum EngineMouseAction { Press, Release, Motion }
internal enum EngineButton { None, Left, Right, Middle, WheelUp, WheelDown, WheelLeft, WheelRight, Eight, Nine, Ten, Eleven }

// Physical keys in GhosttyKey order (libghostty-vt 1.1.0).
internal enum EngineKey
{
    Unidentified, Backquote, Backslash, BracketLeft, BracketRight, Comma, Digit0, Digit1, Digit2, Digit3,
    Digit4, Digit5, Digit6, Digit7, Digit8, Digit9, Equal, IntlBackslash, IntlRo, IntlYen, A, B, C, D, E, F,
    G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z, Minus, Period, Quote, Semicolon, Slash,
    AltLeft, AltRight, Backspace, CapsLock, ContextMenu, ControlLeft, ControlRight, Enter, MetaLeft,
    MetaRight, ShiftLeft, ShiftRight, Space, Tab, Convert, KanaMode, NonConvert, Delete, End, Help, Home,
    Insert, PageDown, PageUp, ArrowDown, ArrowLeft, ArrowRight, ArrowUp, NumLock, Numpad0, Numpad1, Numpad2,
    Numpad3, Numpad4, Numpad5, Numpad6, Numpad7, Numpad8, Numpad9, NumpadAdd, NumpadBackspace, NumpadClear,
    NumpadClearEntry, NumpadComma, NumpadDecimal, NumpadDivide, NumpadEnter, NumpadEqual, NumpadMemoryAdd,
    NumpadMemoryClear, NumpadMemoryRecall, NumpadMemoryStore, NumpadMemorySubtract, NumpadMultiply,
    NumpadParenLeft, NumpadParenRight, NumpadSubtract, NumpadSeparator, NumpadUp, NumpadDown, NumpadRight,
    NumpadLeft, NumpadBegin, NumpadHome, NumpadEnd, NumpadInsert, NumpadDelete, NumpadPageUp,
    NumpadPageDown, Escape, F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12, F13, F14, F15, F16, F17, F18,
    F19, F20, F21, F22, F23, F24, F25, Fn, FnLock, PrintScreen, ScrollLock, Pause, BrowserBack,
    BrowserFavorites, BrowserForward, BrowserHome, BrowserRefresh, BrowserSearch, BrowserStop, Eject,
    LaunchApp1, LaunchApp2, LaunchMail, MediaPlayPause, MediaSelect, MediaStop, MediaTrackNext,
    MediaTrackPrevious, Power, Sleep, AudioVolumeDown, AudioVolumeMute, AudioVolumeUp, WakeUp, Copy, Cut,
    Paste
}

internal sealed unsafe partial class TerminalEngine
{
    private byte[] _paste = [];

    // Encoded bytes live until the next encoding or text query. Copy them
    // before scheduling an asynchronous write.
    internal ReadOnlySpan<byte> EncodeKey(EngineKey key, EngineMods mods = default,
        ReadOnlySpan<byte> text = default, EngineKeyAction action = EngineKeyAction.Press,
        uint unshifted = 0, EngineMods consumed = default, bool composing = false)
    {
        using var call = new Call(this);
        fixed (byte* input = text)
        {
            while (true)
            {
                fixed (byte* output = _buffer)
                {
                    int result = EngineNative.Key(_handle, key, action, mods, consumed, unshifted,
                        composing ? 1 : 0, input, (nuint)text.Length, output, (nuint)_buffer.Length, out var len);
                    if (!Retry(result, len))
                        return _buffer.AsSpan(0, checked((int)len));
                }
            }
        }
    }

    internal ReadOnlySpan<byte> EncodeMouse(EngineMouseAction action, EngineButton button, float x, float y,
        EngineMods mods = default, bool pressed = false)
    {
        using var call = new Call(this);
        if (!float.IsFinite(x) || !float.IsFinite(y))
            throw new ArgumentException("Mouse coordinates must be finite.");
        fixed (byte* output = _buffer)
        {
            Check(EngineNative.Mouse(_handle, action, button, mods, x, y, pressed ? 1 : 0,
                output, (nuint)_buffer.Length, out var len));
            return _buffer.AsSpan(0, checked((int)len));
        }
    }

    internal ReadOnlySpan<byte> EncodeFocus(bool focused)
    {
        using var call = new Call(this);
        fixed (byte* output = _buffer)
        {
            Check(EngineNative.Focus(_handle, focused ? 1 : 0, output, (nuint)_buffer.Length, out var len));
            return _buffer.AsSpan(0, checked((int)len));
        }
    }

    internal static bool IsPasteSafe(ReadOnlySpan<byte> text)
    {
        fixed (byte* input = text)
            return EngineNative.IsSafe(input, (nuint)text.Length) != 0;
    }

    internal ReadOnlySpan<byte> EncodePaste(ReadOnlySpan<byte> text)
    {
        using var call = new Call(this);
        // ghostty_paste_encode sanitizes in place.
        if (_paste.Length < text.Length)
            _paste = new byte[text.Length];
        text.CopyTo(_paste);
        fixed (byte* input = _paste)
        {
            while (true)
            {
                fixed (byte* output = _buffer)
                {
                    int result = EngineNative.Paste(_handle, input, (nuint)text.Length,
                        output, (nuint)_buffer.Length, out var len);
                    if (!Retry(result, len))
                        return _buffer.AsSpan(0, checked((int)len));
                }
            }
        }
    }
}
