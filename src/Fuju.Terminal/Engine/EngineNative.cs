using System.Runtime.InteropServices;

namespace Fuju.Terminal;

internal static unsafe partial class EngineNative
{
    private const string Module = "fuju_terminal";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        internal ulong Id, Serial;
        internal int Y, Wrap, Continuation, Prompt;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        internal Row* Rows;
        internal EngineCell* Cells;
        internal uint* Scalars;
        internal EnginePlacement* Images;
        internal ulong NextMs, Generation;
        internal int Dirty, Count, History, Top, Alternate, Mouse;
        internal uint Foreground, Background, CursorColor;
        internal int X, Y, Visible, Blink;
        internal EngineCursorShape Shape;
        internal int Tail, Password;
    }

    [LibraryImport(Module, EntryPoint = "fuju_vt_new")]
    internal static partial int New(out nint engine,
        delegate* unmanaged<nint, EngineEvent, int, int, byte*, nuint, byte*, nuint, nint, int> callback,
        nint context, ushort cols, ushort rows, uint width, uint height, nuint lines, nuint bytes, ulong images);

    [LibraryImport(Module, EntryPoint = "fuju_vt_free")]
    internal static partial void Free(nint engine);

    [LibraryImport(Module, EntryPoint = "fuju_vt_write")]
    internal static partial void Write(nint engine, byte* data, nuint length);

    [LibraryImport(Module, EntryPoint = "fuju_vt_reset")]
    internal static partial void Reset(nint engine);

    [LibraryImport(Module, EntryPoint = "fuju_vt_resize")]
    internal static partial int Resize(nint engine, ushort cols, ushort rows, uint width, uint height);

    [LibraryImport(Module, EntryPoint = "fuju_vt_mode")]
    internal static partial int Mode(nint engine, ushort number, int ansi);

    [LibraryImport(Module, EntryPoint = "fuju_vt_colors")]
    internal static partial int Colors(nint engine, uint fg, uint bg, uint cursor, int dark, uint* palette);

    [LibraryImport(Module, EntryPoint = "fuju_vt_clipboard_reply")]
    internal static partial void Reply(nint request, byte* data, nuint length);

    [LibraryImport(Module, EntryPoint = "fuju_vt_capture")]
    internal static partial int Capture(nint engine, int offset, ulong now, int full, int force, out Frame* frame);

    [LibraryImport(Module, EntryPoint = "fuju_vt_pixels")]
    internal static partial int Pixels(nint engine, uint id, ulong generation, out EngineImage image, byte* data, nuint cap);

    [LibraryImport(Module, EntryPoint = "fuju_vt_text")]
    internal static partial int Text(nint engine, int area, ushort x, int y, ushort x2, int y2, int rect, int unwrap,
        byte* data, nuint cap, out nuint written);

    [LibraryImport(Module, EntryPoint = "fuju_vt_hyperlink")]
    internal static partial int Hyperlink(nint engine, ushort x, int y, byte* data, nuint cap, out nuint written);

    [LibraryImport(Module, EntryPoint = "fuju_vt_key")]
    internal static partial int Key(nint engine, EngineKey key, EngineKeyAction action, EngineMods mods, EngineMods consumed,
        uint unshifted, int composing, byte* text, nuint size, byte* data, nuint cap, out nuint written);

    [LibraryImport(Module, EntryPoint = "fuju_vt_mouse")]
    internal static partial int Mouse(nint engine, EngineMouseAction action, EngineButton button, EngineMods mods,
        float x, float y, int pressed, byte* data, nuint cap, out nuint written);

    [LibraryImport(Module, EntryPoint = "fuju_vt_focus")]
    internal static partial int Focus(nint engine, int focus, byte* data, nuint cap, out nuint written);

    [LibraryImport(Module, EntryPoint = "fuju_vt_paste")]
    internal static partial int Paste(nint engine, byte* text, nuint size, byte* data, nuint cap, out nuint written);

    [LibraryImport(Module, EntryPoint = "fuju_vt_safe")]
    internal static partial int IsSafe(byte* text, nuint length);
}
