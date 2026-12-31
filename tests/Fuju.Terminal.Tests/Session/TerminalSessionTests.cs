using System.Text;
using Fuju.Platform;
using Fuju.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fuju.Terminal.Tests;

[TestClass]
public sealed class TerminalSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task ColumnModeChangesUpdateExtractionAndEveryCapturedRow()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 160, Rows = 5 });
        using var view = session.Attach(() => { });
        await session.FeedAsync("\e[?40h\e[?3h\e[131G!");
        Assert.IsTrue(view.Capture());
        Assert.AreEqual(132, session.Columns);
        Assert.AreEqual(132, view.Frame.Rows[0].Cells.Length);
        Assert.AreEqual("!", await session.ReadAsync(new TerminalSelection(new(130, 0), new(130, 0))));
        await session.FeedAsync("\e[?3l");
        Assert.IsTrue(view.Capture());
        Assert.AreEqual(80, view.Frame.Columns);
    }

    [TestMethod]
    public async Task CommandAndSelectionQueriesPreserveIncrementalCaptures()
    {
        await using var session = new TerminalSession();
        using var view = session.Attach(() => { });
        await session.FeedAsync("abc\r\n\e]133;C\e");
        await session.FeedAsync("\\");
        Assert.IsTrue(view.Capture());
        view.Selection = new(new(0, 0), new(2, 0));
        await session.FeedAsync(@"c:\logs\path");
        Assert.AreEqual(@"c:\logs\path", session.ActiveCommand?.Output);
        Assert.AreEqual("abc", view.SelectedText());
        view.Selection = new(new(0, 0), new(session.Columns, 0), Rectangle: true);
        Assert.IsNull(view.Selection);
        Assert.AreEqual("", view.SelectedText());
        view.Selection = new(new(session.Columns, 0), new(2, 0), Rectangle: true);
        Assert.IsNull(view.Selection);
        Assert.IsTrue(view.Capture());
        Assert.AreEqual(1, view.Frame.DirtyRows.Length);
    }

    [TestMethod]
    public async Task ProcessStatusDoesNotWaitForAnInheritedOutputHandle()
    {
        var connection = new Connection { ReportsProcessExit = true };
        await using var session = new TerminalSession(connection);
        await session.Completion.WaitAsync(Timeout);
        Assert.IsFalse(session.IsRunning);
        Assert.AreEqual(0, session.ExitCode);
    }

    [TestMethod]
    public async Task SplitUtf8AndSgrReplayPreserveHistoryAndCursor()
    {
        var options = new TerminalSessionOptions { Columns = 8, Rows = 3 };
        await using var session = new TerminalSession(options);
        byte[] log = "\e[1;38;2;1;2;3m界A\u0301\e[38;5;14;48;5;52;4;58;5;23mZ\e[0m\r\nwrapped line\r\n\e[41mthree\e[0m\r\nfour"u8.ToArray();
        foreach (byte item in log)
            await session.FeedAsync(new byte[] { item });
        var snapshot = await session.SnapshotAsync(true);
        Assert.AreEqual(1, snapshot.Version);
        Assert.IsFalse((await session.ReadAsync()).Contains('界'));
        Assert.AreEqual("界A\u0301", await session.ReadAsync(new TerminalSelection(new(0, 0), new(2, 0))));
        int index = (await session.SearchAsync("WRAPPED LINE", ignoreCase: true)).Single();
        Assert.AreEqual(snapshot.Text.IndexOf("wrapped line", StringComparison.Ordinal), index);

        await using var replay = new TerminalSession(options);
        await replay.FeedAsync(snapshot.Vt);
        var restored = await replay.SnapshotAsync(true);
        Assert.AreEqual(snapshot.Text, restored.Text);
        Assert.AreEqual(snapshot.Cursor, restored.Cursor);
        using var view = replay.Attach(() => { });
        Assert.IsTrue(view.Capture(int.MaxValue));
        Assert.AreEqual(EngineStyle.Bold, view.Frame.Rows[0].Cells[0].Style);
        Assert.AreEqual(0xff010203u, view.Frame.Rows[0].Cells[0].Foreground);
        var indexed = view.Frame.Rows[0].Cells[3];
        Assert.AreEqual((14, 52, 23), (indexed.ForegroundIndex, indexed.BackgroundIndex, indexed.UnderlineIndex));
        Assert.IsTrue(view.Capture(0));
        Assert.AreEqual(1, view.Frame.Rows[^2].Cells[0].BackgroundIndex);
        Assert.AreEqual(0u, view.Frame.Rows[^1].Cells[^1].Background);
    }

    [TestMethod]
    public async Task ReplayAdvancesThroughAnEmptyRowAfterASoftWrap()
    {
        var options = new TerminalSessionOptions { Columns = 5, Rows = 3 };
        await using var original = new TerminalSession(options);
        await original.FeedAsync("12345x\r\e[K\r\nhi");
        var snapshot = await original.SnapshotAsync();
        await using var replay = new TerminalSession(options);
        await replay.FeedAsync(snapshot.Vt);
        Assert.AreEqual(snapshot.Text, await replay.ReadAsync());
        using var view = replay.Attach(() => { });
        Assert.IsTrue(view.Capture());
        Assert.IsTrue(view.Frame.Rows[0].Wrap);
        Assert.IsFalse(view.Frame.Rows[1].Wrap);
        Assert.AreEqual(0u, view.Frame.Rows[1].Cells[0].Scalar);
        Assert.AreEqual("hi", await replay.ReadAsync(new TerminalSelection(new(0, 2), new(1, 2))));
    }

    [TestMethod]
    [DataRow("界")]
    [DataRow("界\r\e[KX")]
    public async Task ReplayResolvesWideCharacterSpacersAcrossHistoryPages(string tail)
    {
        var options = new TerminalSessionOptions { Columns = 5, Rows = 2 };
        await using var original = new TerminalSession(options);
        await original.FeedAsync("first\r\n1234" + tail + "\r\nhi");
        using var before = original.Attach(() => { });
        Assert.IsTrue(before.Capture(int.MaxValue));
        Assert.AreEqual(EngineWidth.SpacerHead, before.Frame.Rows[1].Cells[4].Width);
        await using var replay = new TerminalSession(options);
        await replay.FeedAsync((await original.SnapshotAsync(true)).Vt);
        using var after = replay.Attach(() => { });
        Assert.IsTrue(after.Capture());
        Assert.AreEqual(2, after.Frame.History);
        Assert.AreEqual((uint)tail[^1], after.Frame.Rows[0].Cells[0].Scalar);
        Assert.AreEqual((uint)'h', after.Frame.Rows[1].Cells[0].Scalar);
    }

    [TestMethod]
    public async Task SemanticMarkersSeparateEchoOutputAndTheNextPromptInOneRead()
    {
        await using var session = new TerminalSession();
        var first = session.WaitForPromptAsync();
        await session.FeedAsync("\e]133;A\a$ \e]133;B\aecho x\r\n\e]133;");
        var next = session.WaitForPromptAsync(await first.WaitAsync(Timeout));
        await session.FeedAsync("C\e\\\e[32mx\e[0m");
        Assert.IsFalse(session.IsAtPrompt);
        Assert.AreEqual("x", session.ActiveCommand?.Output);
        await session.FeedAsync("y\r\n\e]133;D;42\a\e]133;A\a$ \e]133;B\a");
        Assert.AreEqual(2L, await next.WaitAsync(Timeout));
        Assert.AreEqual(new TerminalCommand(1, "echo x", "xy", 42, false), session.Commands.Single());
        Assert.IsNull(session.ActiveCommand);
        Assert.AreEqual(ShellIntegrationConfidence.Observed, session.IntegrationConfidence);
    }

    [TestMethod]
    public async Task RepeatedPrimaryPromptCompletesWaitWithoutAnInterveningCommand()
    {
        await using var session = new TerminalSession();
        await session.FeedAsync("\e]133;A\a$ \e]133;B\a");
        var next = session.WaitForPromptAsync(session.PromptCount);
        await session.FeedAsync("\r\e]133;A\a$ \e]133;B\a");
        Assert.IsFalse(next.IsCompleted);
        await session.FeedAsync("\r\n\e]133;A\a$ \e]133;B\a");
        Assert.AreEqual(2L, await next.WaitAsync(Timeout));
        Assert.AreEqual(2L, session.PromptCount);
    }

    [TestMethod]
    public async Task WideGridCommandBudgetCountsRenderedTextAfterRowsMove()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 1024, Rows = 4 });
        string lines = string.Concat(Enumerable.Repeat("ab\r\n", 70));
        await session.FeedAsync("before\r\n\e]133;C\afirst\r\n\e[2;1H\e[L\e[4;1H" + lines + "done\e]133;D;0\a");
        var command = session.Commands.Single();
        Assert.IsFalse(command.Truncated);
        Assert.AreEqual("first\n" + lines.Replace("\r", "") + "done", command.Output);
    }

    [TestMethod]
    public async Task CommandEndingAtTheRightMarginIncludesThePendingWrapCell()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 5 });
        await session.FeedAsync("hello\e]133;B\aabcde\e]133;C\a12345\e]133;D;0\a");
        Assert.AreEqual(new TerminalCommand(1, "abcde", "12345", 0, false), session.Commands.Single());
    }

    [TestMethod]
    public async Task InvalidArgumentsAreRejectedBeforeInputAdmission()
    {
        await using var session = new TerminalSession();
        string oversized = new('界', 350000);
        Assert.ThrowsExactly<ArgumentNullException>(() => { _ = session.SendTextAsync(null!); });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => { _ = session.PasteAsync(oversized); });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => { _ = session.SendKeyAsync(KeyCode.KeyA, text: oversized); });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => { _ = session.WaitForPromptAsync(-1); });
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => session.ReadAsync(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            TerminalSession.StartLocal(new() { FileName = "" }, new() { HistoryLines = -1 }));
    }

    [TestMethod]
    public void ProgressComparesAndFormatsKnownAndUnknownStates()
    {
        var progress = new TerminalProgress(TerminalProgressState.Normal, 45);
        var copy = progress with { };
        var unknown = progress with { State = (TerminalProgressState)99 };
        Assert.IsTrue(progress.Equals(copy));
        Assert.AreEqual(progress.GetHashCode(), copy.GetHashCode());
        Assert.AreNotEqual(progress, unknown);
        Assert.AreNotEqual(progress, progress with { Percent = 46 });
        Assert.AreEqual("TerminalProgress { State = Normal, Percent = 45 }", progress.ToString());
        Assert.AreEqual("TerminalProgress { State = 99, Percent = 45 }", unknown.ToString());
    }

    [TestMethod]
    public async Task ReadOnlyStreamDrainsWithoutWritingBackOrOwningTheStream()
    {
        using var source = new MemoryStream("end\e[6n\a\e]2;done\a\e]7;file:///tmp\a\e]9;4;1;45\a\e]777;notify;title;message\a"u8.ToArray());
        await using (var session = TerminalSession.FromStream(source, new() { AllowQueries = true }, true, true))
        {
            await session.Completion.WaitAsync(Timeout);
            Assert.IsFalse(session.CanWrite);
            Assert.IsFalse(session.IsRunning);
            Assert.AreEqual(0, session.ExitCode);
            Assert.AreEqual("done", session.Title);
            Assert.AreEqual(1L, session.BellCount);
            Assert.AreEqual(new TerminalProgress(TerminalProgressState.Normal, 45), session.Progress);
            Assert.AreEqual(new TerminalNotification("title", "message"), session.Notification);
            StringAssert.EndsWith(session.WorkingDirectory, "/tmp");
            Assert.IsTrue(session.HasUnreadOutput);
            session.MarkRead();
            Assert.IsFalse(session.HasUnreadOutput);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.SendTextAsync("x"));
        }
        Assert.IsTrue(source.CanRead);
    }

    [TestMethod]
    public async Task ClipboardReadSnapshotDoesNotAuthorizeWritesOrOtherQueries()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection);
        await session.FeedAsync("\e]52;c;?\a\e[6n\e]7400;custom\a");
        session.SetClipboardReadSnapshot("Hi");
        await session.FeedAsync("\e]52;c;SGk=\a\e]52;c;?\a\e]52;c;?\a");
        await session.SendTextAsync("!");
        Assert.AreEqual("\e]52;c;SGk=\a!", connection.Input.ToString());
        await using var unknown = session.ReadUnknownSequencesAsync().GetAsyncEnumerator();
        Assert.IsTrue(await unknown.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.IsTrue(unknown.Current.IsOsc && unknown.Current.BellTerminated);
        Assert.IsTrue(unknown.Current.Payload.Span.SequenceEqual("7400;custom"u8));
        await session.DisposeAsync();
        await using var writes = session.ReadClipboardWritesAsync().GetAsyncEnumerator();
        Assert.IsFalse(await writes.MoveNextAsync());
    }

    [TestMethod]
    public async Task FullReplyQueuePreservesTheClipboardSnapshot()
    {
        var connection = new Connection { Block = true };
        await using var session = new TerminalSession(connection, new() { AllowQueries = true });
        using var stop = new CancellationTokenSource();
        var blocked = session.SendTextAsync("blocked", stop.Token);
        await connection.Started.Task.WaitAsync(Timeout);
        for (int i = 0; i < 8; i++)
            await session.FeedAsync("\e[6n");
        session.SetClipboardReadSnapshot("Hi");
        await session.FeedAsync("\e]52;c;?\a");

        connection.Block = false;
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => blocked.WaitAsync(Timeout));
        await session.SendTextAsync("|").WaitAsync(Timeout);
        await session.FeedAsync("\e]52;c;?\a");
        await session.SendTextAsync("!").WaitAsync(Timeout);
        StringAssert.EndsWith(connection.Input.ToString(), "|\e]52;c;SGk=\a!");
    }

    [TestMethod]
    public async Task RepliesAndEncodedInputUseOneOrderedWriter()
    {
        var connection = new Connection();
        await using var session = new TerminalSession(connection, new() { AllowQueries = true, AllowClipboardWrite = true });
        using var view = session.Attach(() => { });
        await session.FeedAsync("\e[6n\e[?1h\e[?1004h\e[?2004h\e]52;c;SGk=\a\e]52;c;?\a");
        await view.SetFocusAsync(true);
        await session.SendKeyAsync(KeyCode.ArrowUp);
        await session.PasteAsync("x");
        Assert.AreEqual("\e[1;1R\e[I\eOA\e[200~x\e[201~", connection.Input.ToString());
        await using var writes = session.ReadClipboardWritesAsync().GetAsyncEnumerator();
        Assert.IsTrue(await writes.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.AreEqual("Hi", writes.Current);
    }

    [TestMethod]
    public async Task FocusReportsKeepTheirPlaceAmongKeysWhileTheWriterIsBusy()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new Connection { Hold = hold.Task };
        await using var session = new TerminalSession(connection);
        using var view = session.Attach(() => { });
        await session.FeedAsync("\e[?1004h");
        List<Task> writes = [session.SendTextAsync("x")];
        await connection.Started.Task.WaitAsync(Timeout);
        for (int i = 0; i < 3; i++)
        {
            // Reports with nothing between them need only the last one.
            writes.Add(view.SetFocusAsync(true));
            writes.Add(session.SendTextAsync("a"));
            writes.Add(view.SetFocusAsync(false));
            writes.Add(view.SetFocusAsync(true));
            writes.Add(view.SetFocusAsync(false));
            writes.Add(session.SendTextAsync("b"));
        }
        // The executor has run everything before this.
        await session.ResizeAsync(100, 30).WaitAsync(Timeout);
        hold.SetResult();
        await Task.WhenAll(writes).WaitAsync(Timeout);
        Assert.AreEqual("x" + string.Concat(Enumerable.Repeat("\e[Ia\e[Ob", 3)), connection.Input.ToString());
    }

    [TestMethod]
    public async Task SlowWritesLeaveRoomForEchoAndShutdownCancelsTheBacklog()
    {
        var connection = new Connection { Block = true };
        await using var session = new TerminalSession(connection, new() { AllowQueries = true });
        using var view = session.Attach(() => { });
        await session.FeedAsync("\e[?1004h");
        var blocked = session.SendTextAsync("x");
        await connection.Started.Task.WaitAsync(Timeout);
        List<Task> writes = [blocked], sizes = [], focus = [];
        for (int i = 0; i < 64; i++)
        {
            sizes.Add(session.ResizeAsync(81 + i, 24));
            focus.Add(view.SetFocusAsync(i % 2 == 0));
            writes.Add(session.SendTextAsync("x"));
        }
        using var stop = new CancellationTokenSource();
        var cancelled = session.SendTextAsync("y", stop.Token);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
        await Task.WhenAll(sizes).WaitAsync(Timeout);
        await Task.WhenAll(focus.SkipLast(1)).WaitAsync(Timeout);
        Assert.AreEqual(144, session.Columns);
        Assert.IsFalse(view.Focused);
        connection.Echo.TrySetResult();
        await session.WaitForPromptAsync().WaitAsync(Timeout);
        StringAssert.StartsWith(await session.ReadAsync().WaitAsync(Timeout), "echo");
        session.Dispose();
        await session.DisposeAsync().AsTask().WaitAsync(Timeout);
        var all = Task.WhenAll(writes.Concat(focus));
        await all.WaitAsync(Timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Assert.IsTrue(writes.All(task => task.IsCanceled || task.IsFaulted));
        Assert.AreEqual(1, connection.Disposals);
    }

    [TestMethod]
    public async Task EachSynchronizedOutputHoldGetsItsOwnTimeout()
    {
        await using var session = new TerminalSession();
        await session.FeedAsync("\e[?2026hfirst");
        await Task.Delay(85);
        long started = Environment.TickCount64;
        await session.FeedAsync("\e[?2026l\e[?2026hsecond");
        var released = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        TerminalSession.Attachment? view = null;
        using var attachment = view = session.Attach(() =>
        {
            if (view!.Capture())
                released.TrySetResult(Environment.TickCount64);
        });
        Assert.IsFalse(attachment.Capture());
        Assert.IsTrue(await released.Task.WaitAsync(Timeout) - started >= 150);
    }

    [TestMethod]
    public async Task ScrollingAndMatchRevealUseLivePinsBetweenCaptures()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Rows = 3 });
        using var view = session.Attach(() => { });
        await session.FeedAsync("0\r\n1\r\n2\r\n3\r\n4\r\n5\r\n6");
        Assert.IsTrue(view.Capture(1, nowMs: 100));
        view.Match = new(new(0, 1), new(0, 1));
        await session.FeedAsync("\r\n7\r\n8");
        Assert.IsTrue(view.CaptureRelative(1, nowMs: 110));
        Assert.AreEqual(2, view.Frame.Top);
        await session.FeedAsync("\r\n9");
        Assert.IsTrue(view.RevealMatch(2, nowMs: 120));
        Assert.AreEqual(0, view.Frame.Top);
        Assert.IsFalse(view.RevealMatch(2));
        Assert.IsTrue(view.Match?.Start == new TerminalPoint(0, 1));
        Assert.IsTrue(view.Match?.End != new TerminalPoint(1, 1));
    }

    [TestMethod]
    public async Task DetachedAndDisposedViewsCannotTranslatePoints()
    {
        await using var session = new TerminalSession();
        using var first = session.Attach(() => { });
        using var second = session.Attach(() => { });
        Assert.IsTrue(first.Capture());
        Assert.IsTrue(second.Capture());
        first.Dispose();
        Assert.IsNull(first.ToEngine(default));
        Assert.IsNull(first.FromEngine(default));
        await session.DisposeAsync();
        Assert.IsNull(second.ToEngine(default));
        Assert.IsNull(second.FromEngine(default));
    }

    [TestMethod]
    public async Task ViewAnchorsFollowWrappedTextAndExpireWhenHistoryIsEvicted()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 6, Rows = 3, HistoryLines = 4 });
        using var live = session.Attach(() => { });
        using var past = session.Attach(() => { });
        await session.FeedAsync("foo\r\n123456789\r\nbar\r\nhello");
        Assert.IsTrue(past.Capture(1));
        past.Selection = new(new(1, 1), new(1, 2));
        await session.FeedAsync("\r\nhi\r\nmore\r\n!");
        await session.ResizeAsync(4, 4);
        Assert.IsTrue(live.Capture());
        Assert.IsTrue(past.Capture());
        Assert.AreEqual("2345678", past.SelectedText());
        Assert.AreEqual((uint)'1', past.Frame.Rows[0].Cells[0].Scalar);
        Assert.AreEqual(live.Frame.History, live.Frame.Top);
        await session.FeedAsync(string.Concat(Enumerable.Repeat("next\r\n", 50000)));
        Assert.IsTrue(past.Capture());
        Assert.AreEqual(0, past.Frame.Top);
        Assert.IsNull(past.Selection);
    }

    [TestMethod]
    public async Task ViewPointsNeverResolveToOtherRowsAfterHistoryIsTrimmed()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 10, Rows = 3, HistoryLines = 4 });
        using var view = session.Attach(() => { });
        await session.FeedAsync("\e]8;;https://target.example\aTARGET\e]8;;\a");
        Assert.IsTrue(view.Capture());
        var target = new TerminalPoint(0, view.Frame.Top);
        Assert.AreEqual("https://target.example", view.Hyperlink(target.Column, target.Row));
        // Every later line links elsewhere, so a stale row index would find another link.
        await session.FeedAsync(string.Concat(Enumerable.Range(0, 50000).Select(i => $"\r\n\e]8;;https://{i}.example\aline{i}\e]8;;\a")));
        Assert.IsNull(view.Hyperlink(target.Column, target.Row));
        view.Selection = new(target, new(5, target.Row));
        Assert.AreEqual("", view.SelectedText());
    }

    [TestMethod]
    public async Task PrimaryAnchorsSurviveResizingTheAlternateScreen()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 6, Rows = 4 });
        using var view = session.Attach(() => { });
        await session.FeedAsync("old\r\nolder\r\nabcdefghi\r\nxyz\r\n!");
        Assert.IsTrue(view.Capture(1));
        view.Selection = new(new(1, 2), new(1, 3));
        await session.FeedAsync("\e[?1049");
        await session.FeedAsync("hfullscreen");
        await session.ResizeAsync(4, 5);
        Assert.IsTrue(view.Capture());
        Assert.IsNull(view.Selection);
        await session.FeedAsync("\e[?1049l");
        Assert.IsTrue(view.Capture());
        Assert.AreEqual("bcdefgh", view.SelectedText());
        Assert.AreEqual((uint)'o', view.Frame.Rows[0].Cells[0].Scalar);
    }

    [TestMethod]
    public async Task InsertAndScrollDownMoveSelectionWithHistory()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 6, Rows = 4 });
        using var view = session.Attach(() => { });
        await session.FeedAsync("old\r\nolder\r\nabc\r\ndef\r\nxyz\r\n!");
        Assert.IsTrue(view.Capture());
        view.Selection = new(new(0, 2), new(2, 2));
        await session.FeedAsync("\e[H\e[L\e[1");
        await session.FeedAsync("T");
        Assert.AreEqual("abc", view.SelectedText());
        // Until the next capture the selection stays where the captured frame shows it.
        Assert.AreEqual(2, view.Selection?.Start.Row);
        Assert.IsNull(view.FromEngine(new(0, 0)));
        Assert.IsTrue(view.Capture());
        Assert.AreEqual(4, view.Selection?.Start.Row);
    }

    [TestMethod]
    public async Task CellMetricsBelongToTheCapturedGridUntilTheNextPull()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions
        {
            ResizePolicy = TerminalResizePolicy.Manual, CellWidth = 9, CellHeight = 17
        });
        using var view = session.Attach(() => { });
        await view.SetSizeAsync(40, 12, 6, 11);
        Assert.IsTrue(view.Capture());
        await session.ResizeAsync(60, 20, 12, 24);
        Assert.AreEqual((80, 9, 17), (view.Frame.Columns, view.CellWidth, view.CellHeight));
        Assert.IsTrue(view.Capture());
        Assert.AreEqual((60, 12, 24), (view.Frame.Columns, view.CellWidth, view.CellHeight));
    }

    [TestMethod]
    [DataRow(TerminalResizePolicy.Manual, 80, 24)]
    [DataRow(TerminalResizePolicy.Primary, 50, 20)]
    [DataRow(TerminalResizePolicy.Smallest, 40, 20)]
    public async Task ViewsShareOneSizeAndDetachFreezesIt(TerminalResizePolicy policy, int cols, int rows)
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { ResizePolicy = policy });
        using var first = session.Attach(() => { });
        using var second = session.Attach(() => { });
        await first.SetSizeAsync(50, 20, 8, 16);
        await second.SetSizeAsync(40, 30, 8, 16);
        Assert.AreEqual((cols, rows), (session.Columns, session.Rows));
        first.Dispose();
        await session.FeedAsync(".");
        second.Dispose();
        await session.FeedAsync(".");
        Assert.AreEqual(policy == TerminalResizePolicy.Manual ? (80, 24) : (40, 30), (session.Columns, session.Rows));
    }

    [TestMethod]
    public async Task TokenizedShellIntegrationIgnoresUnauthenticatedMarkers()
    {
        var connection = new Connection
        {
            ShellIntegrationState = ShellIntegrationState.Injected,
            ShellIntegrationToken = "0123456789abcdef"
        };
        await using var session = new TerminalSession(connection);
        Assert.AreEqual(ShellIntegrationConfidence.Injected, session.IntegrationConfidence);
        await session.FeedAsync("\e]133;A\a$ \e]133;B\a");
        Assert.AreEqual(0L, session.PromptCount);
        Assert.IsFalse(session.IsAtPrompt);
        Assert.AreEqual(ShellIntegrationConfidence.Injected, session.IntegrationConfidence);

        await session.FeedAsync(
            "\e]133;A;aid=0123456789abcdef\a$ \e]133;B;aid=0123456789abcdef\aecho hi\r\n" +
            "\e]133;C;aid=0123456789abcdef\aout");
        Assert.AreEqual(1L, session.PromptCount);
        Assert.AreEqual(ShellIntegrationConfidence.Observed, session.IntegrationConfidence);
        var next = session.WaitForPromptAsync(1);

        await session.FeedAsync("\e]133;D;0\a\e]133;A\a\e]133;D;0;aid=wrong\a!");
        Assert.IsFalse(next.IsCompleted);
        Assert.IsEmpty(session.Commands);
        Assert.AreEqual("out\n!", session.ActiveCommand?.Output);

        await session.FeedAsync("\e]133;D;7;aid=0123456789abcdef\a\e]133;A;aid=0123456789abcdef\a");
        Assert.AreEqual(2L, await next.WaitAsync(Timeout));
        Assert.AreEqual(new TerminalCommand(1, "echo hi", "out\n!", 7, false), session.Commands.Single());
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ObserversReceiveCoalescedStateAcrossScopeLifetimes()
    {
        await using var session = new TerminalSession();
        var showFirst = new Signal<bool>(true);
        using (var ui = UITest.Mount(() => UI.Column(
            UI.Show(() => showFirst.Value, () => UI.Text(() =>
            {
                // Ambient scope state is thread-local, so a concurrent host read does not subscribe.
                var worker = Task.Run(() => session.Title);
                Assert.IsTrue(worker.Wait(Timeout));
                return session.Title;
            })),
            UI.Text(() => "kept:" + session.Title))))
        {
            var feed = session.FeedAsync("\e]2;first\a\e]2;second\a");
            ui.RunUntil(() => feed.IsCompletedSuccessfully);
            ui.RunUntilIdle();
            ui.FindByText("kept:second");
            showFirst.Value = false;
            ui.RunUntilIdle();
            var afterClose = session.FeedAsync("\e]2;survived\a");
            ui.RunUntil(() => afterClose.IsCompletedSuccessfully);
            ui.RunUntilIdle();
            ui.FindByText("kept:survived");
        }
        await session.FeedAsync("\e]2;detached\a");
        using var next = UITest.Mount(() => UI.Text(() => session.Title));
        next.FindByText("detached");
        var update = session.FeedAsync("\e]2;third\a");
        next.RunUntil(() => update.IsCompletedSuccessfully);
        next.RunUntilIdle();
        next.FindByText("third");
    }

    [TestMethod]
    public async Task ActiveCommandKeepsMainScreenOutputWhileAFullScreenProgramRuns()
    {
        await using var session = new TerminalSession(new TerminalSessionOptions { Columns = 20, Rows = 4 });
        await session.FeedAsync("\e]133;A\a$ \e]133;B\atop\r\n\e]133;C\aloading\r\n");
        string before = session.ActiveCommand!.Output;
        StringAssert.Contains(before, "loading");
        await session.FeedAsync("\e[?25l\e");
        await session.FeedAsync("[?1;10");
        await session.FeedAsync("49hfull screen");
        Assert.AreEqual(before, session.ActiveCommand!.Output);
        await session.FeedAsync("\e]133;D;3\a");
        Assert.AreEqual(before, session.Commands[^1].Output);
        Assert.AreEqual(3, session.Commands[^1].ExitCode);
    }

    [TestMethod]
    public async Task FeedPreservesRawAndUtf8ContinuationBytesInTextAndOsc()
    {
        await using var session = new TerminalSession();
        await session.FeedAsync("\e]133;C\a");
        await session.FeedAsync(new byte[] { 0xC3 });
        await session.FeedAsync(new byte[] { 0x9B, 0x9B });
        await session.FeedAsync("?1049h");
        using var view = session.Attach(() => { });
        Assert.IsTrue(view.Capture());
        Assert.IsFalse(view.Frame.Alternate);
        Assert.AreEqual("Û\uFFFD?1049h", session.ActiveCommand?.Output);

        byte[] payload = [.. "7400;Û"u8, 0x9B, .. "tail"u8];
        await session.FeedAsync("\e]");
        await session.FeedAsync(payload);
        await session.FeedAsync("\a");
        await using var unknown = session.ReadUnknownSequencesAsync().GetAsyncEnumerator();
        Assert.IsTrue(await unknown.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.IsTrue(unknown.Current.IsOsc && unknown.Current.BellTerminated);
        Assert.IsTrue(unknown.Current.Payload.Span.SequenceEqual(payload));
    }

    [TestMethod]
    public async Task OutputAfterExitIsKeptWhileAnEarlierFeedIsSlow()
    {
        var transport = new SlowFeedAfterExit();
        await using var session = new TerminalSession(transport);
        var view = session.Attach(() => { });
        // The resize holds the executor, so the first feed after exit outlasts the idle interval.
        var resize = view.SetSizeAsync(100, 30, 8, 16);
        using var timeout = new CancellationTokenSource(Timeout);
        while (session.IsRunning)
            await Task.Delay(1, timeout.Token);
        var prompt = session.WaitForPromptAsync();
        await resize.WaitAsync(Timeout);
        Assert.AreEqual(1L, await prompt.WaitAsync(Timeout));
        await session.Completion.WaitAsync(Timeout);
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => session.WaitForPromptAsync(1));
        StringAssert.Contains(await session.ReadAsync(), "first second");
    }

    private sealed class SlowFeedAfterExit : ITerminalTransport
    {
        private readonly TaskCompletionSource _resizing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public bool ReportsProcessExit => true;
        public Task<int> ExitCode => _exit.Task;

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            switch (++_reads)
            {
                case 1:
                    await _resizing.Task.WaitAsync(cancellationToken);
                    _exit.TrySetResult(0);
                    return Encoding.UTF8.GetBytes("first ", buffer.Span);
                case 2:
                    await Task.Delay(20, cancellationToken);
                    return Encoding.UTF8.GetBytes("second\e]133;A\a", buffer.Span);
                default:
                    return 0;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) => default;

        public async ValueTask ResizeAsync(int cols, int rows, int cellWidth, int cellHeight, CancellationToken cancellationToken)
        {
            _resizing.TrySetResult();
            await Task.Delay(400, cancellationToken);
        }

        public ValueTask DisposeAsync() => default;
    }

    [TestMethod]
    public async Task TransportShutdownCancelsOutstandingPromptWaits()
    {
        await using var session = new TerminalSession(new Connection());
        var prompt = session.WaitForPromptAsync();
        await session.DisposeAsync();
        Assert.IsTrue(prompt.IsCanceled);
    }

    [TestMethod]
    public async Task FailedTransportResizeCanRetryTheCurrentGridSize()
    {
        var connection = new Connection { FailFirstResize = true };
        await using var session = new TerminalSession(connection);
        await Assert.ThrowsExactlyAsync<IOException>(() => session.ResizeAsync(100, 30));
        Assert.AreEqual((100, 30), (session.Columns, session.Rows));
        await session.ResizeAsync(100, 30);
        await session.ResizeAsync(100, 30);
        Assert.AreEqual(2, connection.ResizeAttempts);
    }

    [TestMethod]
    [DoNotParallelize]
    public void DisposalReachesObserversOfARunningSession()
    {
        var session = new TerminalSession(new Connection());
        using var ui = UITest.Mount(() => UI.Text(() => session.IsRunning ? "running" : "stopped"));
        ui.FindByText("running");
        // Block the UI thread so teardown finishes before any delivery runs.
        Assert.IsTrue(session.DisposeAsync().AsTask().Wait(Timeout));
        ui.RunUntilIdle();
        ui.FindByText("stopped");
    }

    [TestMethod]
    public async Task DisposalSettlesRunningAndQueuedViewUpdatesQuietly()
    {
        var connection = new Connection { BlockResize = true };
        var session = new TerminalSession(connection);
        var view = session.Attach(() => { });
        var resize = view.SetSizeAsync(100, 30, 8, 16);
        await connection.Resizing.Task.WaitAsync(Timeout);
        var focus = view.SetFocusAsync(true);
        await session.DisposeAsync().AsTask().WaitAsync(Timeout);
        await resize.WaitAsync(Timeout);
        await focus.WaitAsync(Timeout);
    }

    private sealed class Connection : ITerminalTransport
    {
        internal readonly StringBuilder Input = new();
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Echo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resizing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        internal Task Hold = Task.CompletedTask;
        internal bool Block, BlockResize, FailFirstResize;
        internal int ResizeAttempts;
        internal int Disposals;

        public bool ReportsProcessExit { get; init; }
        public ShellIntegrationState ShellIntegrationState { get; init; }
        public string? ShellIntegrationToken { get; init; }
        public Task<int> ExitCode => Task.FromResult(0);

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Echo.Task.WaitAsync(cancellationToken);
            if (++_reads <= 32)
                return Encoding.UTF8.GetBytes("\e[6n", buffer.Span);
            if (_reads == 33)
                return Encoding.UTF8.GetBytes("echo\e]133;A\a", buffer.Span);
            await Task.Delay(-1, cancellationToken);
            return 0;
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            if (Block)
                await Task.Delay(-1, cancellationToken);
            await Hold.WaitAsync(cancellationToken);
            Input.Append(Encoding.UTF8.GetString(buffer.Span));
        }

        public async ValueTask ResizeAsync(int cols, int rows, int cellWidth, int cellHeight, CancellationToken cancellationToken)
        {
            if (++ResizeAttempts == 1 && FailFirstResize)
                throw new IOException();
            Resizing.TrySetResult();
            if (BlockResize)
                await Task.Delay(-1, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return default;
        }
    }
}
