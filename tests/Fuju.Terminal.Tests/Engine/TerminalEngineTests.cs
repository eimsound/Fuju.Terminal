using System.Runtime.InteropServices;
using System.Text;
using Fuju.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fuju.Terminal.Tests;

[TestClass]
public sealed class TerminalEngineTests
{
    [TestMethod]
    public void DirtyRowsRetainGraphemesStylesAndLinksAcrossPartialUpdates()
    {
        using var engine = new TerminalEngine(20, 4);
        engine.SetColors(0xffabcdef, 0xff123456, 0xff00ff00, true);
        engine.Write("\e[1;4:3;38;2;1;2;3;48;2;4;5;6;58;2;7;8;9mA\u0301界\r\n\e]8;;https://example.org\aB\u0302\e]8;;\a"u8);
        var frame = new EngineFrame();
        Assert.IsTrue(engine.Capture(frame, 0, 0));
        Assert.AreEqual(0xff123456u, frame.Background);
        Assert.AreEqual(0xff00ff00u, frame.Cursor.Color);
        var first = frame.Rows[0];
        Assert.IsTrue(first.Grapheme(0).SequenceEqual([65u, 0x301u]));
        Assert.AreEqual(EngineWidth.Wide, first.Cells[1].Width);
        Assert.AreEqual(EngineWidth.SpacerTail, first.Cells[2].Width);
        Assert.AreEqual(EngineStyle.Bold, first.Cells[0].Style);
        Assert.AreEqual(EngineUnderline.Curly, first.Cells[0].Underline);
        Assert.AreEqual(0xff010203u, first.Cells[0].Foreground);
        Assert.AreEqual(0xff040506u, first.Cells[0].Background);
        Assert.AreEqual(0xff070809u, first.Cells[0].UnderlineColor);
        Assert.IsTrue(frame.Rows[1].Cells[0].HasHyperlink);
        Assert.AreEqual("https://example.org", engine.Hyperlink(0, 1));
        engine.Write("\e[4;1H!"u8);
        engine.Capture(frame, 0, 1);
        Assert.IsFalse(frame.DirtyRows.Contains(0));
        Assert.IsTrue(frame.Rows[1].Grapheme(0).SequenceEqual([66u, 0x302u]));
        Assert.AreEqual(3, frame.Cursor.Y);
        Assert.AreEqual(1, frame.Cursor.X);
    }

    [TestMethod]
    public void PaletteIndicesDistinguishMatchingTruecolorAndInheritedColors()
    {
        using var engine = new TerminalEngine(12, 2);
        var palette = new uint[256];
        palette[0] = 0xff010203;
        palette[255] = 0xff040506;
        palette[7] = 0xff070809;
        engine.SetColors(palette[0], palette[255], 0, true, palette);
        engine.Write("\e[4;30;48;5;255;58;5;7mA\e[38;2;1;2;3;48;2;4;5;6;58;2;7;8;9mB\e[0mC\e[40m\e[K"u8);
        var frame = new EngineFrame();
        engine.Capture(frame, 0, 0);
        var cells = frame.Rows[0].Cells;
        Assert.AreEqual(0, cells[0].ForegroundIndex);
        Assert.AreEqual(255, cells[0].BackgroundIndex);
        Assert.AreEqual(7, cells[0].UnderlineIndex);
        Assert.IsFalse(cells[0].HasHyperlink);
        Assert.AreEqual(cells[1].Foreground, cells[0].Foreground);
        Assert.AreEqual(cells[1].Background, cells[0].Background);
        Assert.AreEqual(cells[1].UnderlineColor, cells[0].UnderlineColor);
        foreach (ref readonly var cell in cells[1..3])
        {
            Assert.AreEqual(-1, cell.ForegroundIndex);
            Assert.AreEqual(-1, cell.BackgroundIndex);
            Assert.AreEqual(-1, cell.UnderlineIndex);
        }
        Assert.AreEqual(0, cells[3].BackgroundIndex);
        Assert.AreEqual(palette[0], cells[3].Background);
    }

    [TestMethod]
    public void HyperlinksExpireWithTheGridAndColumnsMustFitTheNativeCoordinate()
    {
        using var engine = new TerminalEngine(12, 2);
        engine.Write("\r\n\e[10G\e]8;;https://example.org\aX\e]8;;\a"u8);
        Assert.AreEqual("https://example.org", engine.Hyperlink(9, 1));
        engine.Resize(8, 2, 8, 16);
        Assert.IsNull(engine.Hyperlink(9, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.Hyperlink(-1, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.SelectText(65536, 0, 0, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => engine.SelectText(0, 0, -1, 0));
    }

    [TestMethod]
    public void ViewsKeepSeparateHistoryAndRespectSynchronizedOutput()
    {
        using var engine = new TerminalEngine(12, 2);
        engine.Write("one\r\ntwo\r\nthree\r\nfour"u8);
        var live = new EngineFrame();
        var history = new EngineFrame();
        engine.Capture(live, 0, 0);
        engine.Capture(history, 2, 0);
        Assert.AreEqual(2, live.Top);
        Assert.AreEqual(0, history.Top);
        Assert.AreEqual((uint)'t', live.Rows[0].Cells[0].Scalar);
        Assert.AreEqual((uint)'o', history.Rows[0].Cells[0].Scalar);
        Assert.AreEqual("one", engine.SelectText(0, 0, 2, 0));
        Assert.IsFalse(engine.ScreenText().Contains("one", StringComparison.Ordinal));
        Assert.IsTrue(engine.ScreenText(true).StartsWith("one", StringComparison.Ordinal));
        engine.Write("\e[?2026h!"u8);
        Assert.IsTrue(engine.Held);
        Assert.IsFalse(engine.Capture(live, 0, 1));
        Assert.AreEqual(0u, live.Rows[1].Cells[4].Scalar);
        engine.Write("\e[?2026l"u8);
        Assert.IsTrue(engine.Capture(live, 0, 2));
        Assert.AreEqual((uint)'!', live.Rows[1].Cells[4].Scalar);
        Assert.AreEqual((uint)'o', history.Rows[0].Cells[0].Scalar);
    }

    [TestMethod]
    public void WarmDirtyFramesReuseManagedStorage()
    {
        using var engine = new TerminalEngine(40, 5);
        var frame = new EngineFrame();
        for (int i = 0; i < 4; i++)
        {
            engine.Write("\rX\u0301"u8);
            engine.Capture(frame, 0, 0);
        }
        Allocations.AssertNone(64, i =>
        {
            engine.Write(i % 2 == 0 ? "\rY\u0301"u8 : "\rX\u0301"u8);
            engine.Capture(frame, 0, 0);
        });
        Assert.IsTrue(frame.DirtyRows.Contains(0));
    }

    [TestMethod]
    public void ProtocolCallbacksPreserveSplitPayloadsAndSynchronousReplies()
    {
        var events = new List<(EngineEvent Kind, int A, string Text)>();
        using var engine = new TerminalEngine(32, 4, callback: (kind, a, b, data, extra) =>
        {
            events.Add(((EngineEvent)kind, a, Encoding.UTF8.GetString(data)));
            return new EngineReply(true, "Hi"u8.ToArray());
        });
        engine.Write("\a\e]2;ti"u8);
        engine.Write("tle\a\e]7;file:///tmp\a\e]133;A\a\e]133;B\a\e]133;C\a\e]133;D;42\a"u8);
        engine.Write("\e]7400;custom\a\e_opaque\e\\\e]52;c;SGk=\a\e]52;c;?\a"u8);
        Assert.IsTrue(events.Contains((EngineEvent.Bell, 0, "")));
        Assert.IsTrue(events.Contains((EngineEvent.Title, 0, "title")));
        Assert.IsTrue(events.Exists(e => e.Kind == EngineEvent.WorkingDirectory && e.Text.EndsWith("/tmp", StringComparison.Ordinal)));
        Assert.IsTrue(events.Contains((EngineEvent.CommandEnd, 42, "")));
        Assert.IsTrue(events.Contains((EngineEvent.UnknownOsc, 0, "7400;custom")));
        Assert.IsTrue(events.Contains((EngineEvent.UnknownApc, 0, "opaque")));
        Assert.IsTrue(events.Contains((EngineEvent.ClipboardWrite, 0, "Hi")));
        Assert.IsTrue(events.Exists(e => e.Kind == EngineEvent.Writeback && e.Text.Contains("SGk=", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ClipboardReplyUsesTheApprovedMimeType()
    {
        var output = new StringBuilder();
        using var engine = new TerminalEngine(12, 2, callback: (kind, a, b, data, extra) =>
        {
            if ((EngineEvent)kind == EngineEvent.Writeback)
                output.Append(Encoding.UTF8.GetString(data));
            if ((EngineEvent)kind == EngineEvent.ClipboardRead && data.SequenceEqual("text/plain;charset=utf-8"u8))
                return new EngineReply(true, "Hi"u8.ToArray());
            return default;
        });
        engine.Write("\e]5522;type=read;dGV4dC9wbGFpbjtjaGFyc2V0PXV0Zi04\a"u8);
        StringAssert.Contains(output.ToString(), "status=DATA:mime=dGV4dC9wbGFpbjtjaGFyc2V0PXV0Zi04;SGk=");
    }

    [TestMethod]
    public void MouseMotionTracksCellsUntilResizeExceptInPixelMode()
    {
        using var engine = new TerminalEngine(20, 5, 8, 16);
        engine.Write("\e[?1002h\e[?1006h"u8);
        Assert.IsFalse(engine.EncodeMouse(EngineMouseAction.Press, EngineButton.Left, 1, 1).IsEmpty);
        Assert.IsTrue(engine.EncodeMouse(EngineMouseAction.Motion, EngineButton.Left, 2, 2, pressed: true).IsEmpty);
        engine.Write("\e[?1003h"u8);
        Assert.IsFalse(engine.EncodeMouse(EngineMouseAction.Motion, EngineButton.None, 9, 1).IsEmpty);
        Assert.IsTrue(engine.EncodeMouse(EngineMouseAction.Motion, EngineButton.None, 10, 2).IsEmpty);
        engine.Resize(21, 5, 8, 16);
        Assert.IsFalse(engine.EncodeMouse(EngineMouseAction.Motion, EngineButton.None, 10, 2).IsEmpty);
        engine.Write("\e[?1016h"u8);
        Assert.IsFalse(engine.EncodeMouse(EngineMouseAction.Motion, EngineButton.None, 10, 2).IsEmpty);
        Assert.IsFalse(engine.EncodeMouse(EngineMouseAction.Motion, EngineButton.None, 11, 3).IsEmpty);
    }

    [TestMethod]
    public void ColumnModeChangesReachFramesTextAndMouseEncoding()
    {
        using var engine = new TerminalEngine(80, 3, 8, 16);
        engine.Write("\e[?40h\e[?3h\e[?1000h\e[?1006h\e[121G!"u8);
        Assert.AreEqual(132, engine.Columns);
        var frame = new EngineFrame();
        engine.Capture(frame, 0, 0);
        Assert.AreEqual(132, frame.Rows[0].Cells.Length);
        Assert.AreEqual((uint)'!', frame.Rows[0].Cells[120].Scalar);
        Assert.AreEqual(new string(' ', 120) + "!", engine.ScreenText().TrimEnd());
        Assert.IsTrue(engine.EncodeMouse(EngineMouseAction.Press, EngineButton.Left, 120 * 8 + 1, 1)
            .SequenceEqual("\e[<0;121;1M"u8));
        engine.Write("\e[?3l"u8);
        Assert.AreEqual(80, engine.Columns);
        engine.Capture(frame, 0, 1);
        Assert.AreEqual(80, frame.Rows[0].Cells.Length);
    }

    [TestMethod]
    public unsafe void TheBridgeRejectsPalettesThatDoNotFit()
    {
        Assert.AreEqual(EngineNative.Success, EngineNative.New(out nint handle, EngineNative.Callback(&Ignore), 0,
            12, 2, 8, 16, 100, 1 << 20, 0));
        try
        {
            var palette = new uint[EngineNative.PaletteSize + 1];
            fixed (uint* p = palette)
            {
                Assert.AreEqual(EngineNative.InvalidValue, EngineNative.Colors(handle, 0, 0, 0, 1, p, palette.Length));
                Assert.AreEqual(EngineNative.InvalidValue, EngineNative.Colors(handle, 0, 0, 0, 1, p, -1));
                Assert.AreEqual(EngineNative.Success, EngineNative.Colors(handle, 0, 0, 0, 1, p, EngineNative.PaletteSize));
            }
            Assert.AreEqual(EngineNative.InvalidValue, EngineNative.Colors(handle, 0, 0, 0, 1, null, 16));
            Assert.AreEqual(EngineNative.Success, EngineNative.Colors(handle, 0, 0, 0, 1, null, 0));
        }
        finally
        {
            EngineNative.Free(handle);
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe int Ignore(nint context, EngineEvent kind, int a, int b, byte* data, nuint size,
        byte* extra, nuint extraSize, nint request) => 0;

    [TestMethod]
    public unsafe void TheBridgeRejectsNegativeOffsetsAndUnknownTextAreas()
    {
        Assert.AreEqual(EngineNative.Success, EngineNative.New(out nint handle, EngineNative.Callback(&Ignore), 0,
            12, 2, 8, 16, 100, 1 << 20, 0));
        try
        {
            Assert.AreEqual(EngineNative.InvalidValue, EngineNative.Capture(handle, -1, 0, 1, 0, out var frame));
            Assert.IsTrue(frame == null);
            Assert.AreEqual(EngineNative.InvalidValue,
                EngineNative.Text(handle, -1, 0, 0, 0, 0, 0, 0, null, 0, out _));
        }
        finally
        {
            EngineNative.Free(handle);
        }
    }

    [TestMethod]
    public void LocateRejectsForeignPinsAndCopiesOfClearedPins()
    {
        using var owner = new TerminalEngine(12, 2);
        using var other = new TerminalEngine(12, 2);
        var pin = new TerminalEngine.Pin();
        owner.Track(ref pin, 1, 0);
        var copy = pin;
        Assert.IsTrue(owner.Locate(copy, out _, out _));
        Assert.IsFalse(other.Locate(copy, out _, out _));
        owner.Clear(ref pin);
        Assert.IsFalse(owner.Locate(copy, out _, out _));
    }

    [TestMethod]
    public void CallbacksCannotClearPinsButDisposedEnginesIgnoreThem()
    {
        var pin = new TerminalEngine.Pin();
        TerminalEngine engine = null!;
        engine = new TerminalEngine(12, 2, callback: (kind, a, b, data, extra) =>
        {
            engine.Clear(ref pin);
            return default;
        });
        engine.Track(ref pin, 1, 0);
        Assert.ThrowsExactly<InvalidOperationException>(() => engine.Write("\a"u8));
        Assert.IsTrue(engine.Locate(pin, out int column, out _));
        Assert.AreEqual(1, column);
        engine.Dispose();
        engine.Clear(ref pin);
        Assert.IsFalse(pin.IsSet);
    }

    [TestMethod]
    public void EncodersFollowTerminalModesWithoutChangingCallerBytes()
    {
        using var engine = new TerminalEngine(20, 5, 8, 16);
        Assert.IsTrue(engine.EncodeFocus(true).IsEmpty);
        engine.Write("\e[?1h\e[?1004h\e[?2004h\e[?1000h\e[?1006h"u8);
        Assert.IsTrue(engine.EncodeKey(EngineKey.ArrowUp).SequenceEqual("\eOA"u8));
        Assert.IsTrue(engine.EncodeFocus(true).SequenceEqual("\e[I"u8));
        Assert.IsTrue(engine.EncodeMouse(EngineMouseAction.Press, EngineButton.Left, 9, 33).SequenceEqual("\e[<0;2;3M"u8));
        byte[] input = "a\eb"u8.ToArray();
        Assert.IsTrue(engine.EncodePaste(input).SequenceEqual("\e[200~a b\e[201~"u8));
        Assert.IsTrue(input.AsSpan().SequenceEqual("a\eb"u8));
    }

    [TestMethod]
    public void OversizedPastesAndTextQueriesPreserveTheWarmBuffer()
    {
        using var engine = new TerminalEngine(256, 4);
        const int limit = 64 * 1024;
        var input = new byte[limit + 1];
        input.AsSpan().Fill((byte)'x');
        var warm = engine.EncodePaste(input.AsSpan(0, limit));
        Assert.IsTrue(engine.EncodePaste(input).SequenceEqual(input));
        Assert.IsTrue(warm.Overlaps(engine.EncodePaste("small"u8)));

        engine.Write(input);
        Assert.AreEqual(input.Length, engine.ScreenText(includeHistory: true).Length);
        Assert.IsTrue(warm.Overlaps(engine.EncodePaste("small"u8)));
        Allocations.AssertNone(64, _ => engine.EncodePaste(input.AsSpan(0, 512)));
    }

    [TestMethod]
    public void ImageCopiesTrackAnimationGenerationAndVirtualPlacements()
    {
        using var engine = new TerminalEngine(16, 6);
        engine.Write("\e_Ga=T,f=32,i=2,s=1,v=1,q=2;/wAA/w==\e\\\e_Ga=f,f=32,i=2,s=1,v=1,z=40,q=2;AAD//w==\e\\"u8);
        engine.Write("\e_Ga=a,i=2,r=1,z=30,q=2\e\\\e_Ga=a,i=2,s=3,q=2\e\\"u8);
        engine.Write("\e_Ga=T,U=1,f=32,i=3,s=1,v=1,c=2,r=1,q=2;AP8A/w==\e\\\r\n\e[38;5;3m\U0010eeee\u0305\u0305\U0010eeee\u0305\u030d"u8);
        var frame = new EngineFrame();
        engine.Capture(frame, 0, 100);
        Assert.IsTrue(frame.Rows[1].Cells[0].IsImagePlaceholder);
        var placements = frame.Images.ToArray();
        var image = placements.Single(p => p.ImageId == 2);
        Assert.AreEqual(EngineImageKind.Virtual, placements.First(p => p.ImageId == 3).Kind);
        Assert.AreEqual(EngineLayer.AboveText, image.Layer);
        Assert.IsFalse(engine.CopyPixels(image, [], out var info));
        Assert.AreEqual(4, info.ByteCount);
        Span<byte> bytes = stackalloc byte[4];
        Assert.IsTrue(engine.CopyPixels(image, bytes, out _));
        Assert.AreEqual((byte)255, bytes[0]);
        Assert.IsNotNull(frame.NextAnimationMs);
        engine.Capture(frame, 0, frame.NextAnimationMs.Value);
        Assert.IsFalse(engine.CopyPixels(image, bytes, out _));
        var next = frame.Images.ToArray().Single(p => p.ImageId == 2);
        Assert.IsTrue(engine.CopyPixels(next, bytes, out _));
        Assert.AreEqual((byte)255, bytes[2]);
    }

    [TestMethod]
    public void CallbackFailureIsRethrownAfterTheNativeWrite()
    {
        using var engine = new TerminalEngine(12, 2, callback: (kind, a, b, data, extra) =>
            throw new ApplicationException("bell"));
        Assert.ThrowsExactly<ApplicationException>(() => engine.Write("\abefore"u8));
        engine.Write(" after"u8);
        Assert.IsTrue(engine.ScreenText().Contains("before after", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ResizeRebuildsRowsAndRetainsLongClustersThroughAnAlternateScreen()
    {
        using var engine = new TerminalEngine(12, 3);
        var frame = new EngineFrame();
        engine.Write(Encoding.UTF8.GetBytes("a" + new string('\u0301', 24)));
        engine.Capture(frame, 0, 1);
        engine.Write("\e[?1049h"u8);
        engine.Capture(frame, 0, 2);
        Assert.IsTrue(frame.Alternate);
        engine.Write("\e[?1049l"u8);
        engine.Resize(16, 4, 10, 20);
        engine.Capture(frame, 0, 3);
        Assert.AreEqual(4, frame.Rows.Length);
        Assert.AreEqual(16, frame.Rows[0].Cells.Length);
        Assert.IsFalse(frame.Alternate);
        Assert.AreEqual(25, frame.Rows[0].Grapheme(0).Length);
    }

    [TestMethod]
    public void KittyPngHasDecodedPixelsWithoutAnApplicationDecoder()
    {
        using var engine = new TerminalEngine(12, 3);
        var frame = new EngineFrame();
        engine.Write("\e_Ga=T,f=100,i=8,q=2;iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=\e\\"u8);
        engine.Capture(frame, 0, 0);
        Assert.AreEqual(1, frame.Images.Length);
        Assert.IsTrue(engine.CopyPixels(frame.Images[0], stackalloc byte[4], out var image));
        Assert.AreEqual(EnginePixelFormat.Rgba, image.Format);
        Assert.AreEqual(4, image.ByteCount);
    }
}
