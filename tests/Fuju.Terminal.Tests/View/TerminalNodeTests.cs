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
        Assert.HasCount(6, planes);
        foreach (int i in new[] { 0, 2, 4 })
            StringAssert.Contains(ui.Sink.Describe(planes[i]), "DrawImage");
        Assert.AreEqual(1, Count(ui.Sink.Describe(planes[1]), "FillQuad"));
        string text = ui.Sink.Describe(planes[3]);
        Assert.AreEqual(1, Count(text, "DrawGlyphs"));
        StringAssert.Contains(text, "glyphs=5");
        StringAssert.Contains(text, "DrawPath");

        static int Count(string source, string command) => source.AsSpan().Count(command.AsSpan());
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
        using (var ui = UITest.Mount(() => TerminalUI.Terminal(session)))
        {
            var live = ui.Find<TerminalNode>();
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
        using var next = UITest.Mount(() => TerminalUI.Terminal(session));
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
        StringAssert.Contains(ui.Sink.Describe(dark.Children[3]), "color=rgba(1,1,1,1)");
        StringAssert.Contains(ui.Sink.Describe(light.Children[3]), "color=rgba(0.424,0.435,0.522,1)");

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
        var text = ui.Sink.Describe(ui.Find<TerminalNode>().Children[3]);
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
        Allocations.AssertNone(12, i =>
        {
            ui.Window.Move(new(5 + i, 10));
            ui.AdvanceTime(TimeSpan.FromMilliseconds(550));
        });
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
