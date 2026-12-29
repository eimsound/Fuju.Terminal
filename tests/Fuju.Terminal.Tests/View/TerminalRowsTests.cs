using System.Text;
using Fuju.Accessibility;
using Fuju.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Fuju.UI;

namespace Fuju.Terminal.Tests;

[TestClass]
[DoNotParallelize]
public sealed class TerminalRowsTests
{
    // Styles, palette and direct colours, combining marks, an emoji sequence, wide characters across a wrap, tabs,
    // box drawing, hidden text, trailing blanks and a blank line.
    private const string Output =
        "\e[1;31mbold\e[0m \e[3;4:3;58;5;2mcurly\e[0m \e[7;2minv\e[0m \e[38;5;200;48;2;10;20;30mpal\e[0m e\u0301 👩‍👩‍👧\n" +
        "中文字符和全角，宽字符跨行 abc\n\t┌─┬─┐\e[9m~\e[0m \e[53mover\e[0m  \n\n\e[8mhidden\e[0m end   ";

    private static string Grapheme(EngineRow row, int x)
    {
        var cell = row.Cells[x];
        if (cell.Width is EngineWidth.SpacerHead or EngineWidth.SpacerTail || cell.Scalar == 0)
            return "";
        var builder = new StringBuilder();
        foreach (uint scalar in cell.Count == 0 ? [cell.Scalar] : row.Grapheme(x).ToArray())
            builder.Append(char.ConvertFromUtf32((int)scalar));
        return builder.ToString();
    }

    [TestMethod]
    public void OutputLaysOutAsATerminalOfTheSameWidthShowsIt()
    {
        const int columns = 13;
        var rows = TerminalRow.FromOutput(Output, columns);
        using var engine = new TerminalEngine(columns, 24);
        engine.Write(Encoding.UTF8.GetBytes(Output.Replace("\n", "\r\n", StringComparison.Ordinal)));
        var frame = new EngineFrame();
        Assert.IsTrue(engine.Capture(frame, 0, 0));

        Assert.IsTrue(rows.Length > 8);
        for (int y = 0; y < frame.Rows.Length; y++)
        {
            var screen = frame.Rows[y];
            if (y >= rows.Length)
            {
                Assert.IsTrue(screen.Cells.ToArray().All(cell => cell.Scalar == 0), $"row {y} is past the last row");
                continue;
            }
            var row = rows[y];
            Assert.AreEqual(columns, row.Columns);
            Assert.AreEqual(screen.Continuation, row.IsContinuation, $"row {y}");
            for (int x = 0; x < columns; x++)
            {
                var cell = screen.Cells[x];
                int width = cell.Width switch { EngineWidth.Wide => 2, EngineWidth.Narrow => 1, _ => 0 };
                Assert.AreEqual(width, row.GetWidth(x), $"width at {x},{y}");
                Assert.AreEqual(Grapheme(screen, x), row.GetText(x), $"text at {x},{y}");
                Assert.AreEqual(cell.Attributes, row.GetAttributes(x), $"attributes at {x},{y}");
            }
        }
        Assert.AreEqual(engine.ScreenText(), TerminalRow.Join(rows));
        Assert.AreEqual(TerminalTextStyle.Bold, rows[0].GetAttributes(0).Style);
        Assert.AreEqual(TerminalColor.Palette(1), rows[0].GetAttributes(0).Foreground);
        Assert.AreEqual(TerminalUnderline.Curly, rows[0].GetAttributes(5).Underline);

        // Palette entries past the ANSI colours have the engine's colours.
        var palette = new StringBuilder();
        for (int i = 16; i < 256; i++)
            palette.Append($"\e[38;5;{i}m#");
        engine.Reset();
        engine.Write(Encoding.UTF8.GetBytes(palette.ToString()));
        Assert.IsTrue(engine.Capture(frame, 0, 0));
        for (int i = 16; i < 256; i++)
        {
            var cell = frame.Rows[(i - 16) / columns].Cells[(i - 16) % columns];
            Assert.AreEqual(i, cell.ForegroundIndex);
            Assert.AreEqual(cell.Foreground, TerminalColor.Palette(i).Argb, $"palette entry {i}");
        }
    }

    [TestMethod]
    public void OtherSequencesActOnTheOutputsOwnScreenOnly()
    {
        var rows = TerminalRow.FromOutput("gone\e[2J\e[Hnew\e[5Aup\e]0;title\a\e]52;c;aGk=\a\e[6n\r50%\r100%", 10);
        Assert.AreEqual("100%p", TerminalRow.Join(rows));
        Assert.AreEqual(1, rows.Length);

        rows = TerminalRow.FromOutput("main\e[?1049halternate", 10);
        Assert.AreEqual("main", TerminalRow.Join(rows));
        rows = TerminalRow.FromOutput("\e[?40h\e[?3hwide", 10);
        Assert.AreEqual(10, rows[0].Columns);

        // Nothing carries over: not the pen, the modes, the history or the screen.
        TerminalRow.FromOutput("\e[31;4mred\e[4h\e[?7l" + new string('\n', 400), 5);
        rows = TerminalRow.FromOutput("abcdefg", 5);
        Assert.AreEqual(2, rows.Length);
        Assert.IsTrue(rows[1].IsContinuation);
        Assert.AreEqual(default, rows[0].GetAttributes(0));
        Assert.AreEqual("abcdefg", TerminalRow.Join(rows));

        // Output longer than the screen is read back from its history.
        rows = TerminalRow.FromOutput(new string('x', 4 * 300) + "end", 4);
        Assert.AreEqual(301, rows.Length);
        Assert.AreEqual("end", TerminalRow.Join([rows[^1]]));
        Assert.AreEqual(1, TerminalRow.FromOutput("", 4).Length);
        Assert.AreEqual(3, TerminalRow.FromOutput("a\n\nb\n\n"u8, 4).Length);
    }

    [TestMethod]
    public async Task RowsPaintTheirCellsAsTheTerminalPaintsTheSameRows()
    {
        const int columns = 16;
        string output = Output.Replace("\n", "\r\n", StringComparison.Ordinal);
        await using var session = new TerminalSession(new TerminalSessionOptions
            { ResizePolicy = TerminalResizePolicy.Manual, Columns = columns, Rows = 8 });
        await session.FeedAsync(output);
        var rows = TerminalRow.FromOutput(Output, columns);
        using var ui = UITest.Mount(() => Column(
                TerminalUI.Terminal(session).Height(160),
                TerminalUI.Rows(rows))
            .AlignItems(Align.Start).Theme(t => t.With(b => b.Set(TerminalTheme.Ansi(1), Color.White))),
            new Size(400, 400), new TestOptions { PaintsIntoSink = true });
        var terminal = ui.Find<TerminalNode>();
        var view = ui.Find<TerminalRowsNode>();

        static IEnumerable<string> Operations(string description) => description.Split('\n')
            .Select(line => line.Trim()).Where(line => line.Length > 0 &&
                !line.StartsWith("Node ", StringComparison.Ordinal) && !line.StartsWith("PushClip", StringComparison.Ordinal) &&
                !line.StartsWith("PopClip", StringComparison.Ordinal));

        Assert.AreEqual(rows.Length, view.Children.Length);
        int glyphs = 0;
        for (int y = 0; y < rows.Length; y++)
        {
            string[] expected = [.. Operations(ui.Sink.Describe(terminal.Children[1].Children[y])),
                .. Operations(ui.Sink.Describe(terminal.Children[3].Children[y]))];
            CollectionAssert.AreEqual(expected, Operations(ui.Sink.Describe(view.Children[y])).ToArray(), $"row {y}");
            glyphs += expected.Count(line => line.StartsWith("DrawGlyphs", StringComparison.Ordinal));
        }
        Assert.IsTrue(glyphs > 8);
        StringAssert.Contains(ui.Sink.Describe(view), "color=rgba(1,1,1,1)");

        // Assistive technologies read hidden text as blanks, as in the terminal view.
        string value = ui.AccessibleElementOf(view)!.Value!;
        StringAssert.EndsWith(value, "\n" + new string(' ', 7) + "end");
        StringAssert.Contains(TerminalRow.Join(rows), "hidden end");
    }

    [TestMethod]
    public void RangesOfTheCopiedTextChangeTheCellsTheyComeFrom()
    {
        // Wide characters across a wrap, hidden text, blanks between words and trailing blanks on a continuation row.
        var rows = TerminalRow.FromOutput("ab  中文字\e[8mxy\e[0mz end   \nnext", 6);
        const string text = "ab  中文字xyz end\nnext";
        Assert.AreEqual(5, rows.Length);
        Assert.AreEqual(text, TerminalRow.Join(rows));

        static TerminalAttributes Mark(TerminalAttributes a) => a with { Style = a.Style | TerminalTextStyle.Inverse };
        // Touching ranges, a range across a wrap, one that ends past the text and one wholly past it.
        (int, int)[] ranges = [(0, 2), .. new[] { "  中文", "yz e", "d\nn" }
            .Select(match => (text.IndexOf(match, StringComparison.Ordinal), match.Length)), (text.Length - 2, 10), (100, 5)];
        var marked = TerminalRow.WithAttributes(rows, ranges, Mark);
        var oneByOne = rows;
        foreach (var (start, length) in ranges)
            oneByOne = TerminalRow.WithAttributes(oneByOne, start, length, Mark);

        (int, int)[] expected = [(0, 0), (0, 1), (0, 2), (0, 3), (0, 4), (0, 5), (1, 0), (1, 1), (1, 5), (2, 0), (2, 1),
            (2, 2), (2, 4), (4, 0), (4, 2), (4, 3)];
        for (int y = 0; y < rows.Length; y++)
            for (int x = 0; x < rows[y].Columns; x++)
            {
                Assert.AreEqual(expected.Contains((y, x)),
                    (marked[y].GetAttributes(x).Style & TerminalTextStyle.Inverse) != 0, $"cell {x},{y}");
                Assert.AreEqual(oneByOne[y].GetAttributes(x), marked[y].GetAttributes(x), $"cell {x},{y} one by one");
            }
        Assert.AreSame(rows[3], marked[3]);
        Assert.AreEqual(text, TerminalRow.Join(marked));
        Assert.AreEqual(TerminalTextStyle.Invisible | TerminalTextStyle.Inverse, marked[1].GetAttributes(5).Style);

        // A cell in overlapping ranges changes once; ranges out of order are refused.
        static TerminalAttributes Flip(TerminalAttributes a) => a with { Style = a.Style ^ TerminalTextStyle.Inverse };
        Assert.AreEqual(TerminalTextStyle.Inverse, TerminalRow.WithAttributes(rows, [(0, 2), (1, 1)], Flip)[0].GetAttributes(1).Style);
        Assert.ThrowsExactly<ArgumentException>(() => TerminalRow.WithAttributes(rows, [(2, 1), (1, 1)], Mark));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TerminalRow.WithAttributes(rows, [(0, -1)], Mark));

        // Inside a grapheme cluster the whole cell changes.
        var cluster = TerminalRow.FromOutput("xe\u0301y", 5);
        var one = TerminalRow.WithAttributes(cluster, 2, 1, Mark)[0];
        Assert.AreEqual(TerminalTextStyle.Inverse, one.GetAttributes(1).Style);
        Assert.AreEqual(TerminalTextStyle.None, one.GetAttributes(0).Style);
        Assert.AreEqual(TerminalTextStyle.None, one.GetAttributes(2).Style);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TerminalRow.WithAttributes(cluster, -1, 1, Mark));
    }

    [TestMethod]
    public void BuiltRowsMatchLaidOutRows()
    {
        var bold = new TerminalAttributes { Style = TerminalTextStyle.Bold, Foreground = TerminalColor.Rgb(1, 2, 3) };
        var row = new TerminalRowBuilder().Append("e\u0301", 1, bold).Append("中", 2).Append(" ").Append("👍", 2)
            .Append("").ToRow();
        var laid = TerminalRow.FromOutput("\e[1;38;2;1;2;3me\u0301\e[0m中 👍", row.Columns)[0];
        for (int x = 0; x < row.Columns; x++)
        {
            Assert.AreEqual(laid.GetWidth(x), row.GetWidth(x), $"width at {x}");
            Assert.AreEqual(laid.GetText(x), row.GetText(x), $"text at {x}");
            Assert.AreEqual(laid.GetAttributes(x), row.GetAttributes(x), $"attributes at {x}");
        }
        Assert.AreEqual("e\u0301中 👍", row.ToString());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TerminalRowBuilder().Append("x", 3));
    }

    [TestMethod]
    public void RowsInAListTakePartInTheSelectionAreaAndRelayOutWithTheWidth()
    {
        string[] lines = ["first \e[1mline\e[0m", "中文" + new string('x', 20) + "tail", "", "last   ",
            .. Enumerable.Range(0, 40).Select(i => $"\e[2mfiller {i}\e[0m\t|")];
        int layouts = 0;
        using var ui = UITest.Mount(() => List(() => Enumerable.Range(0, lines.Length).ToList(), i => i,
                i => TerminalUI.Rows(columns =>
                {
                    layouts++;
                    return TerminalRow.FromOutput(lines[i], columns);
                }).FontSize(16).LineHeight(20))
            .Grow().SelectionArea(),
            new Size(96, 300));
        var list = ui.Find<ListNode>();
        var views = ui.FindAll<TerminalRowsNode>().ToArray();
        Assert.IsTrue(views.Length < lines.Length);
        Assert.AreEqual(12, views[0].Rows[0].Columns);
        Assert.AreEqual(3, views[1].Rows.Count);

        // Items that are not built copy too.
        var area = SelectionArea.Of(list)!;
        area.SelectAll();
        Assert.AreEqual("first line\n中文" + new string('x', 20) + "tail\n\nlast\n" +
            string.Join("\n", lines.Skip(4).Select(line => TerminalRow.Join(TerminalRow.FromOutput(line, 12)))),
            area.GetText());

        // From "line" in the first item to the third column of the second row of the next one.
        Point Cell(TerminalRowsNode view, int column, int row) =>
            new(view.BoundsInWindow.X + column * 8 + 1, view.BoundsInWindow.Y + row * 20 + 10);
        ui.Window.Move(Cell(views[0], 6, 0));
        ui.Window.Down(Cell(views[0], 6, 0));
        ui.Window.Move(Cell(views[1], 2, 1));
        ui.Window.Up(Cell(views[1], 2, 1));
        ui.RunUntilIdle();
        const string selected = "line\n中文xxxxxxxxxx";
        Assert.AreEqual(selected, area.GetText());
        Assert.AreEqual("first line", ui.AccessibleElementOf(views[0])!.Name);

        // Wider rows hold more columns and the selection keeps its text.
        int before = layouts;
        ui.Window.Resize(new Size(200, 300), 1);
        ui.RunUntilIdle();
        Assert.AreEqual(25, views[0].Rows[0].Columns);
        Assert.AreEqual(2, views[1].Rows.Count);
        Assert.IsTrue(layouts >= before + 2);
        Assert.AreEqual(selected, area.GetText());
    }
}
