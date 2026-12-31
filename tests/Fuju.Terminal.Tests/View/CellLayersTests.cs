using Fuju.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fuju.Terminal.Tests;

[TestClass]
[DoNotParallelize]
public sealed class CellLayersTests
{
    private const int Columns = 6;
    // Cells of 6.5 by 17.7 logical pixels begin on a whole device pixel only by chance.
    private const float CellWidth = 6.5f, CellHeight = 17.7f, Scale = 1.5f;

    private static Image Paint(string output, bool rows, int count, TerminalSelection? selection = null)
    {
        var text = "\e[?25l" + output.Replace("\n", "\e[m\r\n", StringComparison.Ordinal);
        using var session = new TerminalSession(new TerminalSessionOptions
            { ResizePolicy = TerminalResizePolicy.Manual, Columns = Columns, Rows = count });
        session.FeedAsync(text).GetAwaiter().GetResult();
        using var ui = UITest.Mount(() => (rows ? (Node)TerminalUI.Rows(TerminalRow.FromOutput(text, Columns))
                : TerminalUI.Terminal(session)).FontSize(13).LineHeight(CellHeight)
                .Foreground(Color.Black.WithAlpha(0.9f)).Background(Color.White),
            new Size(60, 80), new TestOptions { Scale = Scale });
        ui.RunUntilIdle();
        if (selection != null)
            ui.Find<TerminalNode>().Selection = selection;
        return ui.Capture();
    }

    private const string Red = "\e[38;2;200;40;40m", OnRed = "\e[48;2;200;40;40m", OnGreen = "\e[48;2;40;160;40m";

    [TestMethod]
    [DataRow(OnRed + "      \n" + OnRed + "      \n" + OnRed + "      ", DisplayName = "Backgrounds")]
    [DataRow("\e[7m      \n\e[7m      \n\e[7m      ", DisplayName = "Backgrounds in a translucent colour")]
    [DataRow(Red + "██████\n" + Red + "██████\n" + Red + "██████", DisplayName = "Blocks")]
    [DataRow(OnGreen + Red + "██████\n" + OnGreen + Red + "██████\n" + OnGreen + Red + "██████", DisplayName = "Blocks on another background")]
    [DataRow("██████\n██████\n██████", DisplayName = "Blocks in a translucent colour")]
    [DataRow("▒▒▒▒▒▒\n▒▒▒▒▒▒\n▒▒▒▒▒▒", DisplayName = "Shades")]
    [DataRow(OnRed + "      \n" + Red + "██████\n" + OnRed + "      ", DisplayName = "Blocks beside backgrounds of their colour")]
    public void CellsOfOneColourHaveNoSeam(string output)
    {
        foreach (bool rows in new[] { false, true })
        {
            var image = Paint(output, rows, 3);
            var first = image[4, 4];
            Assert.AreNotEqual(Pixel.Of(Color.White), first);
            for (int y = 1; y < (int)(3 * CellHeight * Scale); y++)
                for (int x = 1; x < (int)(Columns * CellWidth * Scale); x++)
                    Assert.IsLessThanOrEqualTo(4, Pixel.Distance(first, image[x, y]), $"{image[x, y]} at {x},{y}, not {first}");
        }
    }

    // The pixels around the middle of the picture, where two rows or two columns meet, against those of the cell before.
    [TestMethod]
    [DataRow("│┃║▌▐█\n│┃║▌▐█", false, DisplayName = "Lines down in a translucent colour")]
    [DataRow(Red + "│┃║▌▐█\n" + Red + "│┃║▌▐█", false, DisplayName = "Lines down")]
    [DataRow(Red + "╭╮╓╖▗▄\n" + Red + "╰╯╙╜▝▀", false, DisplayName = "Corners down")]
    [DataRow("╭╮╓╖▗▄\n╰╯╙╜▝▀", false, DisplayName = "Corners down in a translucent colour")]
    [DataRow(Red + "▄▄▄▄▄▄\n" + OnRed + "      ", false, DisplayName = "A block onto a background")]
    [DataRow(OnRed + "      \n" + Red + "▀▀▀▀▀▀", false, DisplayName = "A background onto a block")]
    [DataRow("──", true, DisplayName = "Lines across in a translucent colour")]
    [DataRow(Red + "━━\n" + Red + "══\n" + Red + "╺╸\n" + Red + "▄▄", true, DisplayName = "Lines across")]
    public void ShapesGoOnFromCellToCell(string output, bool across)
    {
        foreach (bool rows in new[] { false, true })
        {
            var image = Paint(output, rows, 4);
            float boundary = (across ? CellWidth : CellHeight) * Scale;
            int side = (int)((across ? 4 * CellHeight : Columns * CellWidth) * Scale);
            for (int i = 1; i < side; i++)
            {
                Pixel At(int along) => across ? image[along, i] : image[i, along];
                var before = At((int)boundary - 2);
                for (int along = (int)boundary - 1; along <= (int)boundary + 1; along++)
                    Assert.IsLessThanOrEqualTo(4, Pixel.Distance(before, At(along)), $"{At(along)} at {along} beside {i}, not {before}");
            }
        }
    }

    [TestMethod]
    public void ColoursThatMeetShowNothingFromBehindThem()
    {
        // Red beside green over white: a pixel on the line between them is a mix of the two, and one of white is not.
        string row = OnRed + "  " + OnGreen + "  " + OnRed + "  \n", blocks = Red + "██\e[38;2;40;160;40m██" + Red + "██\n";
        var image = Paint(row + blocks + OnGreen + "      ", rows: false, 3);
        for (int y = 1; y < (int)(3 * CellHeight * Scale); y++)
            for (int x = 1; x < (int)(Columns * CellWidth * Scale); x++)
                Assert.IsLessThanOrEqualTo(50, image[x, y].B, $"{image[x, y]} at {x},{y}");

        // A prompt's separator goes on from the background it ends.
        image = Paint(OnRed + "  \e[m" + Red + "\ue0b0", rows: false, 1);
        for (int x = 1; x <= (int)(2 * CellWidth * Scale) + 1; x++)
            Assert.IsLessThanOrEqualTo(4, Pixel.Distance(image[1, 12], image[x, 12]), $"{image[x, 12]} at {x}");
    }

    [TestMethod]
    public void AnEdgeStaysEvenWhereTheColourGoesOnUnderTheNextRow()
    {
        var image = Paint(OnRed + "  \n" + OnGreen + "  ", rows: false, 2);
        int edge = (int)(2 * CellWidth * Scale); // A pixel the red covers half of.
        for (int y = 2; y < (int)(CellHeight * Scale); y++)
            Assert.AreEqual(image[edge, 1], image[edge, y], $"at {y}");
    }
}
