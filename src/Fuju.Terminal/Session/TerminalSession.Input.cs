using System.Text;
using Fuju.Platform;

namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    /// <summary>Send literal UTF-8 input to a writable transport.</summary>
    public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        var bytes = Encode(text);
        return SendAsync(() => bytes, cancellationToken);
    }

    /// <summary>Send text using the program's current paste mode.</summary>
    public Task PasteAsync(string text, CancellationToken cancellationToken = default)
    {
        var bytes = Encode(text);
        return SendAsync(() => _engine.EncodePaste(bytes).ToArray(), cancellationToken);
    }

    /// <summary>Send a physical key press. Supply text for printable keys in the active layout.</summary>
    public Task SendKeyAsync(KeyCode key, KeyModifiers modifiers = default, string text = "",
        CancellationToken cancellationToken = default) =>
        KeyAsync(key, modifiers, text, EngineKeyAction.Press, 0, default, false, token: cancellationToken);

    internal Task KeyAsync(KeyCode key, KeyModifiers modifiers, string text, EngineKeyAction action,
        uint unshifted, KeyModifiers consumed, bool composing, bool optionAsAlt = false,
        CancellationToken token = default)
    {
        var bytes = Encode(text);
        return SendAsync(() => _engine.EncodeKey(PhysicalKey(key), Mods(modifiers), bytes, action,
            unshifted, Mods(consumed), composing, optionAsAlt).ToArray(), token);
    }

    internal Task MouseAsync(EngineMouseAction action, EngineButton button, float x, float y,
        KeyModifiers modifiers = default, bool pressed = false, CancellationToken token = default) =>
        SendAsync(() => _engine.EncodeMouse(action, button, x, y, Mods(modifiers), pressed).ToArray(), token);

    private static byte[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Encoding.UTF8.GetByteCount(text), 1 << 20, nameof(text));
        return Encoding.UTF8.GetBytes(text);
    }

    private static EngineMods Mods(KeyModifiers m) =>
        ((m & KeyModifiers.Control) != 0 ? EngineMods.Control : 0) |
        ((m & KeyModifiers.Shift) != 0 ? EngineMods.Shift : 0) |
        ((m & KeyModifiers.Alt) != 0 ? EngineMods.Alt : 0) |
        ((m & KeyModifiers.Meta) != 0 ? EngineMods.Super : 0) |
        ((m & KeyModifiers.CapsLock) != 0 ? EngineMods.CapsLock : 0) |
        ((m & KeyModifiers.NumLock) != 0 ? EngineMods.NumLock : 0);

    // Contiguous ranges shared by the two physical key tables.
    private static EngineKey PhysicalKey(KeyCode key) => key switch
    {
        <= KeyCode.KanaMode => (EngineKey)key,
        >= KeyCode.NonConvert and <= KeyCode.NumpadAdd => EngineKey.NonConvert + (key - KeyCode.NonConvert),
        >= KeyCode.NumpadComma and <= KeyCode.NumpadEqual => EngineKey.NumpadComma + (key - KeyCode.NumpadComma),
        KeyCode.NumpadMultiply => EngineKey.NumpadMultiply,
        KeyCode.NumpadSubtract => EngineKey.NumpadSubtract,
        >= KeyCode.Escape and <= KeyCode.F24 => EngineKey.Escape + (key - KeyCode.Escape),
        KeyCode.Fn => EngineKey.Fn,
        >= KeyCode.PrintScreen and <= KeyCode.WakeUp => EngineKey.PrintScreen + (key - KeyCode.PrintScreen),
        _ => EngineKey.Unidentified
    };
}
