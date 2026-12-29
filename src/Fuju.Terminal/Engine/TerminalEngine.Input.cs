namespace Fuju.Terminal;

internal sealed unsafe partial class TerminalEngine
{
    private byte[] _paste = [];

    // Encoded bytes live until the next encoding or text query. Copy them
    // before scheduling an asynchronous write.
    internal ReadOnlySpan<byte> EncodeKey(EngineKey key, EngineMods mods = default,
        ReadOnlySpan<byte> text = default, EngineKeyAction action = EngineKeyAction.Press,
        uint unshifted = 0, EngineMods consumed = default, bool composing = false, bool optionAsAlt = false)
    {
        using var call = new Call(this);
        byte[] buffer = _buffer;
        fixed (byte* input = text)
        {
            while (true)
            {
                fixed (byte* output = buffer)
                {
                    int result = EngineNative.Key(_handle, key, action, mods, consumed, unshifted,
                        composing ? 1 : 0, optionAsAlt ? 1 : 0, input, (nuint)text.Length, output, (nuint)buffer.Length, out var len);
                    if (!Retry(result, len, ref buffer))
                        return buffer.AsSpan(0, checked((int)len));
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
        byte[] paste = _paste;
        if (paste.Length < text.Length)
        {
            paste = new byte[text.Length];
            if (paste.Length <= MaxRetainedBytes)
                _paste = paste;
        }
        text.CopyTo(paste);
        byte[] buffer = _buffer;
        fixed (byte* input = paste)
        {
            while (true)
            {
                fixed (byte* output = buffer)
                {
                    int result = EngineNative.Paste(_handle, input, (nuint)text.Length,
                        output, (nuint)buffer.Length, out var len);
                    if (!Retry(result, len, ref buffer))
                        return buffer.AsSpan(0, checked((int)len));
                }
            }
        }
    }
}
