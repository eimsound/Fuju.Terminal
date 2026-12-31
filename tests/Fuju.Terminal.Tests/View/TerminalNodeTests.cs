using System.Text;
using Fuju.Accessibility;
using Fuju.Input;
using Fuju.Platform;
using Fuju.Testing;
using Fuju.Theming;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fuju.Terminal.Tests;

[TestClass]
[DoNotParallelize]
public sealed class TerminalNodeTests
{
    private static TerminalSessionOptions FixedGrid(int rows = 3) =>
        new() { ResizePolicy = TerminalResizePolicy.Manual, Columns = 16, Rows = rows };

    [TestMethod]
    public async Task ModifiersPreserveSelectionAndHistoryUntilCompositionBegins()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid(2));
        await session.FeedAsync("old\r\nmiddle\r\nlast");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).FontSize(16).LineHeight(20).TestId("term"));
        ui.Focus("term");
        var node = ui.Find<TerminalNode>();
        node.ScrollBy(1);
        node.Selection = new(new(0, 0), new(2, 0));
        Assert.IsFalse(ui.Window.Press(NamedKey.Control, KeyModifiers.Control));
        Assert.IsFalse(ui.Window.Press(NamedKey.Shift, KeyModifiers.Shift));
        Assert.IsFalse(ui.Window.Press(NamedKey.Meta, KeyModifiers.Meta));
        Assert.IsFalse(ui.Window.Press('f', KeyModifiers.Meta));
        Assert.AreEqual("old", node.SelectedText);
        Assert.AreEqual(1, node.ScrollOffset);

        ui.Window.CompositionStart();
        Assert.AreEqual(0, node.ScrollOffset);
        Assert.IsNull(node.Selection);
        ui.Window.CompositionUpdate("ni", 2, 0);
        node.ScrollBy(1);
        node.Selection = new(new(0, 0), new(2, 0));
        Assert.AreEqual(1, node.ScrollOffset);
        ui.Window.CompositionUpdate("ni", 2, 0);
        Assert.AreEqual(0, node.ScrollOffset);
        Assert.IsNull(node.Selection);
        Assert.AreEqual(new Rect(48, 20, 8, 20), ((ITextInputTarget)node).CaretBounds);
        ui.Window.CompositionEnd();
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("!", connection.Input);
    }

    [TestMethod]
    public async Task MacCommandChordsReachTheHostAndUncommittedOptionFallsBack()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).TestId("term"),
            new TestOptions { PrimaryModifier = KeyModifiers.Meta });
        ui.Focus("term");
        Assert.IsFalse(ui.Window.Press('w', KeyModifiers.Meta));
        ui.Window.Press('x', KeyModifiers.Alt);
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("\ex!", connection.Input);
    }

    [TestMethod]
    public async Task HighContrastOverridesProgramColorsAndPreservesInverse()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("\e]10;#ff0000\a\e]11;#ffffff\a\e]12;#ff0000\aA" +
            "\e[38;2;255;255;255;48;5;231;4;58;2;255;0;0mB\e[7mC");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session), new TestOptions { PaintsIntoSink = true });
        ui.SetThemeMode(ThemeMode.HighContrast);
        var node = ui.Find<TerminalNode>();
        string text = ui.Sink.Describe(node.Children[4]);
        StringAssert.Contains(text, "color=rgba(1,1,1,1)");
        StringAssert.Contains(text, "color=rgba(0.125,0.125,0.125,1)");
        StringAssert.Contains(ui.Sink.Describe(node.Children[1]), "bg=rgba(0.125,0.125,0.125,1)");
        StringAssert.Contains(ui.Sink.Describe(node.Children[6]), "border=rgba(1,1,1,1)");
        Assert.IsFalse(ui.Sink.Describe(node).Contains("rgba(1,0,0,1)", StringComparison.Ordinal));
        ui.Audit();
    }

    [TestMethod]
    public async Task DottedUnderlineClipsToTheViewportAndBoundsQuadsOnWideManualGrids()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions
            { ResizePolicy = TerminalResizePolicy.Manual, Columns = 4096, Rows = 2 });
        await session.FeedAsync("\e[4:4m" + new string(' ', 4096));
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session), new Size(300, 60),
            new TestOptions { PaintsIntoSink = true });
        var row = ui.Find<TerminalNode>().Children[4].Children[0];
        int Quads() => ui.Sink.Describe(row).AsSpan().Count("FillQuad".AsSpan());

        Assert.AreEqual(100, Quads());
        ui.Window.Resize(new Size(3072, 60), 1);
        ui.RunUntilIdle();
        Assert.IsTrue(Quads() is > 100 and <= 512);
    }

    [TestMethod]
    public async Task CombiningSpaceAndAdjacentRtlInksShapeSeparately()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync(" \u0301\r\n\e[38;2;255;0;0mאב\e[38;2;0;255;0mגד");
        var fonts = new TestTextSystem { Runs = [] };
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).Direction(LayoutDirection.RightToLeft),
            new TestOptions { TextSystem = fonts, PaintsIntoSink = true });
        var plane = ui.Find<TerminalNode>().Children[4];
        StringAssert.Contains(ui.Sink.Describe(plane.Children[0]), "glyphs=2");
        string row = ui.Sink.Describe(plane.Children[1]);
        StringAssert.Contains(row, "glyphs=2 color=rgba(1,0,0,1)");
        StringAssert.Contains(row, "glyphs=2 color=rgba(0,1,0,1)");
        Assert.AreEqual(2, fonts.Runs[^1].Length);
        Assert.AreEqual(2, fonts.Runs[^2].Length);
        ui.Audit();
    }

    [TestMethod]
    public async Task ImagesOverTheRendererAxisLimitNeverReachTheAtlas()
    {
        await using var session = new TerminalSession(FixedGrid());
        // Keep the image within the engine's limits but over this renderer's limit.
        string data = Convert.ToBase64String(new byte[513 * 4]);
        await session.FeedAsync($"\e_Ga=T,f=32,i=1,s=513,v=1,c=1,r=1,q=2;{data}\e\\");
        using var probe = session.Attach(() => { });
        Assert.IsTrue(probe.Capture());
        Assert.AreEqual(1, probe.Frame.Images.Length);
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session), new TestOptions { MaxTextureSize = 512 });
        ui.Audit();
    }

    [TestMethod]
    public async Task KittyAnimationUsesTheWindowClock()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("\e_Ga=T,f=32,i=2,s=1,v=1,q=2;/wAA/w==\e\\" +
            "\e_Ga=f,f=32,i=2,s=1,v=1,z=40,q=2;AAD//w==\e\\" +
            "\e_Ga=a,i=2,r=1,z=30,q=2\e\\\e_Ga=a,i=2,s=3,q=2\e\\");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session), new TestOptions { PaintsIntoSink = true });
        var images = ui.Find<TerminalNode>().Children[5];
        string initial = ui.Sink.Describe(images);
        StringAssert.Contains(initial, "DrawImage");
        ui.AdvanceTime(TimeSpan.FromMilliseconds(20));
        Assert.AreEqual(initial, ui.Sink.Describe(images));
        ui.AdvanceTime(TimeSpan.FromMilliseconds(15));
        Assert.AreNotEqual(initial, ui.Sink.Describe(images));
    }

    [TestMethod]
    public async Task AccessibleScrollAndSelectionUseTheVisibleRows()
    {
        await using var session = new TerminalSession(FixedGrid(2));
        await session.FeedAsync("older\r\nmiddle\r\nlast");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).LineHeight(20));
        AccessibleElement Read() => ui.FindAccessible(SemanticRole.Terminal, "Terminal");
        var live = Read();
        Assert.IsTrue(double.IsNaN(live.ScrollX) && double.IsNaN(live.ScrollXMax));
        Assert.AreEqual(20d, live.ScrollY);
        Assert.AreEqual(20d, live.ScrollYMax);
        Assert.IsTrue(ui.PerformAccessibilityAction(live, SemanticAction.ScrollUp));
        var past = Read();
        Assert.AreEqual(0d, past.ScrollY);
        Assert.AreEqual(-1, past.SelectionAnchor);
        Assert.IsTrue(ui.PerformAccessibilityAction(past, new SemanticActionRequest(SemanticAction.SetTextSelection)
            { SelectionAnchor = 1, SelectionFocus = 4 }));
        Assert.AreEqual("lde", ui.Find<TerminalNode>().SelectedText);
        Assert.IsTrue(ui.PerformAccessibilityAction(Read(), SemanticAction.ScrollDown));
        Assert.AreEqual(20d, Read().ScrollY);
    }

    [TestMethod]
    public async Task PointerGesturesKeepWordAndLineSelectionsAndRouteWheelByScreen()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid(2));
        await session.FeedAsync("old\r\none two\r\n\e]8;;https://example.com\a界\e]8;;\a");
        string? link = null;
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).FontSize(16).LineHeight(20)
            .CopyOnSelect().OnHyperlinkRequested(target => link = target));
        var node = ui.Find<TerminalNode>();
        var point = new Point(12, 5);
        var neighbor = new Point(20, 5);
        bool handled = true;
        node.OnScroll(args => handled = args.Handled);
        ui.Window.Scroll(point, 16, 0);
        Assert.IsFalse(handled);
        ui.Window.Down(point, clickCount: 2);
        ui.Window.Move(neighbor);
        ui.Window.Up(neighbor, clickCount: 2);
        Assert.AreEqual("one", node.SelectedText);
        Assert.AreEqual("one", ui.Platform.TestClipboard.Text);
        ui.Window.Down(point, clickCount: 3);
        ui.Window.Move(neighbor);
        ui.Window.Up(neighbor, clickCount: 3);
        Assert.AreEqual("one two", node.SelectedText);
        Assert.AreEqual("one two", ui.Platform.TestClipboard.Text);
        ui.Window.Down(point);
        ui.Window.Move(neighbor);
        Assert.AreEqual("ne", node.SelectedText);
        ui.Window.Move(point);
        ui.Window.Up(point);
        Assert.AreEqual("n", node.SelectedText);
        ui.Window.Down(point);
        ui.Window.Up(point);
        Assert.IsNull(node.Selection);
        ui.Window.Down(point);
        ui.Window.Pointer(new PointerEvent(PointerEventKind.Cancel, point, PointerButton.Primary));
        ui.Window.Move(new(40, 5));
        Assert.IsNull(node.Selection);
        ui.Window.Down(new(12, 25), modifiers: KeyModifiers.Control);
        ui.Window.Up(new(12, 25), modifiers: KeyModifiers.Control);
        Assert.AreEqual("https://example.com", link);
        ui.Window.Scroll(point, 0, -10);
        Assert.IsTrue(handled);
        Assert.AreEqual(0, node.ScrollOffset);
        ui.Window.Scroll(point, 0, -10);
        Assert.AreEqual(1, node.ScrollOffset);
        ui.Window.Scroll(point, 0, 20);
        Assert.AreEqual(0, node.ScrollOffset);
        ui.Await(session.FeedAsync("\e[?1049h\e[?1007h"));
        node.ScrollToBottom();
        ui.Window.Scroll(point, 0, -20);
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("\e[A!", connection.Input);
    }

    [TestMethod]
    public async Task ApplicationColorsOverrideThePaintedThemeUntilReset()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, new() { AllowQueries = true });
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).Theme(TerminalPalette.CatppuccinLatte.Apply),
            new TestOptions { PaintsIntoSink = true });
        ui.Await(session.FeedAsync("\e]11;?\a\e[?996n"));
        ui.Await(session.SendTextAsync("!"));
        StringAssert.Contains(connection.Input, "rgb:efef/f1f1/f5f5");
        StringAssert.Contains(connection.Input, "\e[?997;2n");

        using var view = session.Attach(() => { });
        ui.Await(session.FeedAsync("\e]10;#ffffff\a\e]11;#000000\a\e]4;1;#cc6666\a"));
        Assert.IsTrue(view.Capture());
        Assert.IsTrue(view.Frame.ForegroundOverride && view.Frame.BackgroundOverride);
        Assert.AreEqual(2u, view.Frame.PaletteOverrides);
        ui.Await(session.FeedAsync("\e]110\a\e]111\a\e]104;1\a"));
        Assert.IsTrue(view.Capture());
        Assert.IsFalse(view.Frame.ForegroundOverride || view.Frame.BackgroundOverride);
        Assert.AreEqual(0u, view.Frame.PaletteOverrides);
    }

    [TestMethod]
    public async Task OnlyUncommittedControlAltChordsFallBackToPhysicalInput()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).TestId("terminal"));
        ui.Focus("terminal");
        const KeyModifiers mods = KeyModifiers.Control | KeyModifiers.Alt;
        ui.Press('f', mods);
        ui.Window.KeyDown('q', mods);
        ui.Window.Type("@");
        ui.Window.KeyUp('q', mods);
        var terminal = ui.Find<TerminalNode>();
        terminal.Selection = new(new(0, 0), new(1, 0));
        ui.Press(Key.Escape);
        ui.Await(session.SendTextAsync("!"));
        Assert.IsNull(terminal.Selection);
        Assert.AreEqual("\e\u0006@\e!", connection.Input);
    }

    [TestMethod]
    public async Task AlternateScreenTemporarilyHidesThePrimarySelection()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("abc");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session));
        var node = ui.Find<TerminalNode>();
        node.Selection = new(new(0, 0), new(1, 0));
        ui.Await(session.FeedAsync("\e[?1049h"));
        ui.RunUntil(() => node.Selection == null);
        Assert.AreEqual("", node.SelectedText);
        ui.Await(session.FeedAsync("\e[?1049l"));
        ui.RunUntil(() => node.Selection != null);
        Assert.AreEqual("ab", node.SelectedText);
    }

    [TestMethod]
    public async Task KittyLayersSurroundCellPaintAndPlaceholdersNeverReachTheShaper()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync(
            "\e_Ga=T,f=32,i=2,s=1,v=1,z=0,q=2;/wAA/w==\e\\" +
            "\e_Ga=T,f=32,i=1,s=1,v=1,z=-1073741825,q=2;/wAA/w==\e\\" +
            "\e_Ga=T,U=1,f=32,i=3,s=1,v=1,c=2,r=1,q=2;AP8A/w==\e\\\r\n" +
            "\e[38;5;3m\U0010eeee\u0305\u0305\U0010eeee\u0305\u030d\r\n" +
            "\e[41mhello\e[m ⠔─\ue0b0");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).TestId("terminal"),
            new TestOptions { PaintsIntoSink = true });
        ui.Click("terminal");
        ui.Expect("terminal").IsFocused().HasName("Terminal");
        ui.Audit();

        var planes = ui.Find<TerminalNode>().Children.ToArray();
        Assert.HasCount(7, planes);
        foreach (int i in new[] { 0, 2, 5 })
            StringAssert.Contains(ui.Sink.Describe(planes[i]), "DrawImage");
        Assert.AreEqual(1, Count(ui.Sink.Describe(planes[1]), "FillQuad"));
        string text = ui.Sink.Describe(planes[4]);
        Assert.AreEqual(1, Count(text, "DrawGlyphs"));
        StringAssert.Contains(text, "glyphs=5");
        StringAssert.Contains(ui.Sink.Describe(planes[3]), "DrawPath");

        static int Count(string source, string command) => source.AsSpan().Count(command.AsSpan());
    }

    [TestMethod]
    public async Task APictureInPlaceholderCellsIsDrawnWhole()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync($"\e_Ga=T,U=1,f=32,i=3,s=16,v=48,c=2,r=3,q=2;{Convert.ToBase64String(new byte[16 * 48 * 4])}\e\\\e[38;5;3m" +
            "\U0010eeee\u0305\u0305\U0010eeee\u0305\u030d\r\n\U0010eeee\u030d\u0305\U0010eeee\u030d\u030d\r\n" +
            "\U0010eeee\u030e\u0305\U0010eeee\u030e\u030d");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).FontSize(13.3f).LineHeight(17.3f),
            new TestOptions { PaintsIntoSink = true });
        string images = ui.Sink.Describe(ui.Find<TerminalNode>().Children[2]) + ui.Sink.Describe(ui.Find<TerminalNode>().Children[5]);
        Assert.AreEqual(1, images.AsSpan().Count("DrawImage"), images);
        StringAssert.Contains(images, "51.9");
    }

    [TestMethod]
    public async Task OnlyDirtyRowsReshapeAcrossSynchronizedOutputAndCursorBlinks()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("first\r\nsecond");
        var fonts = new TestTextSystem();
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).CursorShape(TerminalCursorShape.Bar, true)
            .TestId("terminal"), new TestOptions { TextSystem = fonts });
        ui.Focus("terminal");
        int before = fonts.ShapeCalls;
        ui.AdvanceTime(TimeSpan.FromMilliseconds(600));
        ui.Await(session.FeedAsync("\e[?2026hX"));
        ui.Find<TerminalNode>().ScrollToBottom();
        ui.AdvanceTime(TimeSpan.FromMilliseconds(120));
        Assert.AreEqual(before, fonts.ShapeCalls);
        ui.Await(session.FeedAsync("\e[?2026l"));
        ui.RunUntil(() => fonts.ShapeCalls > before);
        Assert.AreEqual(before + 1, fonts.ShapeCalls);
        ui.AdvanceTime(TimeSpan.FromMilliseconds(120));
        var terminal = ui.FindAccessible(SemanticRole.Terminal, "Terminal");
        Assert.IsTrue(terminal.Children.Any(line => line.Value?.Contains("secondX", StringComparison.Ordinal) == true));
    }

    [TestMethod]
    public async Task SharedSessionKeepsSelectionsAndSearchLocalAndSurvivesReattachment()
    {
        await using var session = new TerminalSession(FixedGrid(2));
        await session.FeedAsync("oldest\r\nsecond\r\nthird\r\nnewest");
        var live = TerminalUI.Terminal(session);
        using (var ui = UITest.Mount(() => live))
        {
            var history = TerminalUI.Terminal(session).CopyOnSelect().FontSize(16).Padding(4);
            var other = ui.Host.OpenWindow(new Window("History", new Size(200, 100), () => history));
            var window = ui.Platform.Windows[^1];
            window.Frame();
            Assert.IsTrue(history.Search("OLDEST"));
            Assert.AreEqual(2, history.ScrollOffset);
            Assert.AreEqual(0, live.ScrollOffset);
            window.Down(new(6, 10));
            window.Move(new(46, 10));
            window.Up(new(46, 10));
            Assert.AreEqual("oldest", history.SelectedText);
            Assert.AreEqual("oldest", ui.Platform.TestClipboard.Text);
            Assert.IsNull(live.Selection);
            other.Close();
            ui.Await(session.FeedAsync("\r\nmore"));
        }
        using var next = UITest.Mount(() => live);
        Assert.IsTrue(next.Find<TerminalNode>().Search("more"));
    }

    [TestMethod]
    public async Task OnlyTheLatestSearchRevealsAWrappedMatchAcrossPages()
    {
        await using var session = new TerminalSession(FixedGrid(2));
        await session.FeedAsync("first\r\n0123456789abcdefghi\r\nnext\r\nlast");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session));
        var view = ui.Find<TerminalNode>();

        using var stop = new CancellationTokenSource();
        var canceled = view.SearchAsync("first", cancellationToken: stop.Token);
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => ui.Await(canceled));
        Assert.AreEqual(0, view.ScrollOffset);

        var obsolete = view.SearchAsync("first");
        var current = view.SearchAsync("EFGH", backwards: true);
        Assert.IsFalse(ui.Await(obsolete));
        Assert.IsTrue(ui.Await(current));
        Assert.AreEqual(2, view.ScrollOffset);
    }

    [TestMethod]
    public async Task ScrollAndRevealUseHistoryAheadOfTheQueuedRefresh()
    {
        await using var session = new TerminalSession(FixedGrid(2));
        await session.FeedAsync("first\r\nsecond\r\nthird\r\nfourth");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session));
        var view = ui.Find<TerminalNode>();
        view.ScrollBy(1);
        // Hold the UI thread until output is in the buffer, leaving its wake queued.
        session.FeedAsync("\r\nfifth").GetAwaiter().GetResult();
        view.ScrollBy(1);
        Assert.AreEqual(3, view.ScrollOffset);
        session.FeedAsync("\r\nsixth").GetAwaiter().GetResult();
        Assert.IsTrue(view.Search("third", backwards: true));
        Assert.AreEqual(2, view.ScrollOffset);
        view.ScrollToBottom();
        session.FeedAsync("\r\nseventh").GetAwaiter().GetResult();
        Assert.IsTrue(view.Search("fifth"));
        Assert.AreEqual(1, view.ScrollOffset);
    }

    [TestMethod]
    public async Task MeasuredGridUsesPaddedDevicePixelsAndFollowsResizes()
    {
        await using var session = new TerminalSession();
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).FontSize(16).LineHeight(20).Padding(4),
            new Size(168, 88), new TestOptions { Scale = 2 });
        ui.Await(session.FeedAsync(""));
        Assert.AreEqual((20, 4), (session.Columns, session.Rows));
        ui.Window.Resize(new Size(248, 128), 1);
        ui.RunUntil(() => session.Columns == 30 && session.Rows == 6);
        ui.SetThemeMode(ThemeMode.Dark);
        ui.SetThemeMode(ThemeMode.HighContrast);
        ui.Audit();
    }

    [TestMethod]
    public async Task ProgramsLearnTheCellSizeOfTheScreenTheWindowMovesTo()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, new() { AllowQueries = true });
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).FontSize(13).LineHeight(17.7f), new Size(168, 88));
        ui.Await(session.FeedAsync("\e[16t"));
        ui.Window.Resize(new Size(168, 88), 2);
        ui.RunUntilIdle();
        ui.Await(session.FeedAsync("\e[16t"));
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("\e[6;18;6t\e[6;35;13t!", connection.Input);
    }

    [TestMethod]
    public async Task HostReservationsPrecedeShortcutsAndOnlyCommittedInputReachesTheProgram()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        await session.FeedAsync("\e[?2004h\e[?1h");
        bool reserved = true;
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session)
            .ReserveKey(key => reserved && key.Key.EqualsIgnoringCase('v')).TestId("terminal"));
        ui.Focus("terminal");
        ui.Platform.TestClipboard.Text = "paste";
        var mods = KeyModifiers.Control | KeyModifiers.Shift;
        ui.Press('v', mods);
        reserved = false;
        ui.Press('v', mods);
        ui.Press(Key.ArrowUp);
        ui.Window.CompositionStart();
        ui.Window.CompositionUpdate("ni", 2, 0);
        ui.Window.Type("你");
        ui.Window.CompositionEnd();
        var terminal = ui.Find<TerminalNode>();
        ui.Window.CompositionStart();
        ui.Window.CompositionUpdate("ma", 2, 0);
        terminal.ReadOnly();
        ui.Press(Key.Enter);
        terminal.ReadOnly(false);
        ui.Window.Type("吗");
        ui.Window.CompositionEnd();
        ui.Type("ok");
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("\e[200~paste\e[201~\eOA你ok!", connection.Input);
    }

    [TestMethod]
    public async Task AHostThatConfirmsAPasteFirstGivesItBackToTheTerminal()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        PasteEventArgs? asked = null;
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).OnPaste(e =>
        {
            asked = e;
            e.Handled = true;
        }).TestId("terminal"));
        ui.Focus("terminal");
        ui.Platform.TestClipboard.Text = "paste";
        ui.Press('v', KeyModifiers.Control | KeyModifiers.Shift);
        ui.Await(session.SendTextAsync("1"));
        Assert.AreEqual("1", connection.Input);
        Assert.IsTrue(asked!.Continue());
        ui.RunUntilIdle();
        ui.Await(session.SendTextAsync("2"));
        Assert.AreEqual("1paste2", connection.Input);
    }

    [TestMethod]
    public async Task MouseReportingUsesSessionPixelsAndModifiedLinksRequireHostConfirmation()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        await session.FeedAsync("\e[?1000h\e[?1006h\e]8;;https://example.com/\e\\open\e]8;;\e\\");
        string? requested = null;
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).FontSize(20).Padding(4)
            .OnHyperlinkRequested(target => requested = target));
        var point = new Point(32, 8);
        ui.Window.Down(point);
        ui.Window.Up(point);
        Assert.IsNull(requested);
        ui.Window.Down(point, modifiers: KeyModifiers.Control);
        ui.Window.Up(point, modifiers: KeyModifiers.Control);
        Assert.AreEqual("https://example.com/", requested);
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("\e[<0;3;1M\e[<0;3;1m!", connection.Input);
    }

    [TestMethod]
    public async Task PalettesStayLocalToEachViewAndYieldToHighContrast()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("\e[97mbright");
        using var ui = UITest.Mount(() => UI.Column(
            TerminalUI.Terminal(session).Theme(TerminalPalette.Dracula.Apply).Grow().TestId("dark"),
            TerminalUI.Terminal(session).Theme(TerminalPalette.CatppuccinLatte.Apply).Grow().TestId("light")),
            new TestOptions { PaintsIntoSink = true });
        var dark = ui.FindByTestId<TerminalNode>("dark");
        var light = ui.FindByTestId<TerminalNode>("light");
        ui.SetThemeMode(ThemeMode.Light);
        Assert.AreEqual(Color.Hex(0x282A36), dark.EffectiveTheme.Get(TerminalTheme.Background));
        StringAssert.Contains(ui.Sink.Describe(dark.Children[4]), "color=rgba(1,1,1,1)");
        StringAssert.Contains(ui.Sink.Describe(light.Children[4]), "color=rgba(0.424,0.435,0.522,1)");

        ui.SetThemeMode(ThemeMode.HighContrast);
        Assert.AreSame(ui.Theme, dark.EffectiveTheme);
        Assert.AreSame(ui.Theme, light.EffectiveTheme);
        ui.SetThemeMode(ThemeMode.Dark);
        Assert.AreEqual(Color.Hex(0xEFF1F5), light.EffectiveTheme.Get(TerminalTheme.Background));
        Assert.AreEqual(Color.White, dark.EffectiveTheme.Get(TerminalTheme.Ansi(15)));
        ui.Audit();
    }

    [TestMethod]
    public async Task TrueColorBypassesTheAnsiTokenEvenAtTheSameDefaultRgb()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("\e[31mA\e[38;2;204;102;102mB");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session)
            .Theme(t => t.With(b => b.Set(TerminalTheme.Ansi(1), Color.White))),
            new TestOptions { PaintsIntoSink = true });
        var text = ui.Sink.Describe(ui.Find<TerminalNode>().Children[4]);
        StringAssert.Contains(text, "color=rgba(1,1,1,1)");
        StringAssert.Contains(text, "color=rgba(0.8,0.4,0.4,1)");
    }

    [TestMethod]
    public async Task CursorAndHoverFramesReusePaintAndAllocateNothing()
    {
        await using var session = new TerminalSession(FixedGrid());
        await session.FeedAsync("text ─⠂\ue0b0");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session)
            .CursorShape(TerminalCursorShape.Block, true).TestId("terminal"));
        ui.Focus("terminal");

        // The session answers the mount and the focus from its own thread, a few times in all, and an answer can arrive
        // during a measurement. A frame that allocates does so in every one.
        AllocationMeasurement measured;
        int attempts = 0;
        do
        {
            ui.Await(session.FeedAsync(""));
            measured = Allocations.Measure(12, i =>
            {
                ui.Window.Move(new(5 + i, 10));
                ui.AdvanceTime(TimeSpan.FromMilliseconds(550));
            });
        }
        while (measured.Bytes != 0 && ++attempts < 8);
        Assert.AreEqual(0, measured.Bytes, measured.ToString());
    }

    [TestMethod]
    public async Task KittyReportsPrintablePressAndReleaseWithWindowFocusChanges()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        await session.FeedAsync("\e[?1004h\e[>11u");
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session).TestId("terminal"));
        ui.Focus("terminal");
        ui.Window.KeyDown('a');
        ui.Window.Type("a");
        ui.Window.KeyUp('a');
        var terminal = ui.Find<TerminalNode>();
        terminal.ReadOnly();
        ui.Type("blocked");
        terminal.ReadOnly(false);
        ui.WindowFocused = false;
        ui.Await(session.SendTextAsync("!"));
        Assert.AreEqual("\e[I\e[97u\e[97;1:3u\e[O!", connection.Input);
    }

    [TestMethod]
    public async Task DetachedTargetCannotSendTextOrHandleClipboardCommands()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, FixedGrid());
        ITextInputTarget detached;
        using (var ui = UITest.Mount(() => TerminalUI.Terminal(session)))
            detached = ui.Find<TerminalNode>();
        detached.OnTextInput("stale");
        Assert.IsFalse(detached.OnTextCommand(TextCommand.SelectAll, false));
        await session.SendTextAsync("!");
        Assert.AreEqual("!", connection.Input);
    }

    [TestMethod]
    public async Task DisposedSessionMountsAndHandlesLateDisposalWithoutThrowing()
    {
        await using var disposed = new TerminalSession(FixedGrid());
        await disposed.FeedAsync("done");
        await disposed.DisposeAsync();
        using (var ui = UITest.Mount(() => TerminalUI.Terminal(disposed).TestId("dead"),
            new TestOptions { PaintsIntoSink = true }))
        {
            var node = ui.FindByTestId<TerminalNode>("dead");
            ui.Focus("dead");
            ui.Press(Key.PageUp, KeyModifiers.Shift);
            ui.Press('a', KeyModifiers.Control | KeyModifiers.Shift);
            ui.Window.Down(new(4, 4));
            ui.Window.Move(new(20, 4));
            ui.Window.Up(new(20, 4));
            ui.Window.Scroll(new(4, 4), 0, 16);
            Assert.IsFalse(node.Search("done"));
            Assert.IsFalse(ui.Await(node.SearchAsync("done")));
        }

        await using var live = new TerminalSession(FixedGrid());
        await live.FeedAsync("active");
        Exception? reported = null;
        using (var ui = UITest.Mount(() => TerminalUI.Terminal(live).OnError(e => reported = e).TestId("live"),
            new TestOptions { PaintsIntoSink = true }))
        {
            var node = ui.FindByTestId<TerminalNode>("live");
            ui.Focus("live");
            ui.Await(live.DisposeAsync().AsTask());
            ui.Window.Resize(new Size(320, 200), 1);
            ui.WindowFocused = false;
            Assert.IsFalse(node.Search("active"));
            Assert.IsNull(reported);
        }
    }

    [TestMethod]
    public async Task ShortcutReportsTransportFailureToTheViewHost()
    {
        var failure = new IOException("Disconnected");
        await using var session = new TerminalSession(new Connection(failure), FixedGrid());
        Exception? reported = null;
        using var ui = UITest.Mount(() => TerminalUI.Terminal(session)
            .OnError(error => reported = error).TestId("terminal"));
        ui.Focus("terminal");
        ui.Platform.TestClipboard.Text = "paste";
        ui.Press('v', KeyModifiers.Control | KeyModifiers.Shift);
        ui.RunUntil(() => reported != null);
        Assert.AreSame(failure, reported);
    }

    private sealed class Connection(Exception? failure = null) : ITerminalTransport
    {
        private readonly StringBuilder _input = new();
        internal string Input => _input.ToString();
        public Task<int> ExitCode => Task.FromResult(0);

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            if (failure != null)
                return ValueTask.FromException(failure);
            _input.Append(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int cols, int rows, int cellWidth, int cellHeight, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
