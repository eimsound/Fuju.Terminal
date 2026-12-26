using System.ComponentModel;
using System.Text;
using Fuju;
using Fuju.Fluent;
using Fuju.Terminal;
using Fuju.Theming;
using static Fuju.UI;
using static Fuju.Terminal.TerminalUI;

namespace TerminalSample;

[Main]
public sealed class MainApp : App
{
    private TerminalNode? _shellView;

    protected override bool QuitsWithLastWindow => true;

    protected override Window MainWindow()
    {
        TerminalSession log;
        try
        {
            log = new TerminalSession();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return Window("Terminal Sample", () => Text("The native terminal engine is unavailable.").Padding(20));
        }

        TerminalSession? shell = null;
        string unavailable = "Local pseudoterminals are unavailable on this system.";
        if (LocalPty.IsSupported)
        {
            try
            {
                shell = TerminalSession.StartLocal();
            }
            catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
                or NotSupportedException or ArgumentException)
            {
                unavailable = $"Could not start the local shell. {error.Message}";
            }
        }

        // The desktop event loop stops here. Finish releasing the child before the process exits.
        Ending += () => Task.WhenAll(log.DisposeAsync().AsTask(),
            shell?.DisposeAsync().AsTask() ?? Task.CompletedTask).GetAwaiter().GetResult();

        return new Window("Terminal Sample", new Size(840, 600), () =>
        {
            Node console = shell == null ? Text(unavailable).Wrap() : Shell(shell);
            return Column(
                console,
                Row(
                    Text("Session log").TextStyle(FluentTextStyles.BodyStrong).Grow(),
                    Button("Log grid size", async ct =>
                    {
                        var grid = shell ?? log;
                        string line = $"\e[36m{DateTime.Now:HH:mm:ss}\e[0m  {(shell == null ? "Log" : "Shell")}  " +
                            $"{grid.Columns} columns × {grid.Rows} rows\r\n";
                        await log.FeedAsync(Encoding.UTF8.GetBytes(line), ct);
                    }).TestId("log-size")
                ).AlignItems(Align.Center),
                Await(async ct =>
                {
                    await log.FeedAsync("\e[?25l\e[32mReady\e[0m   Resize the window and log the grid size.\r\n", ct);
                    return log;
                }, loading: null, error: e => Text(e.Message),
                    content: session => Terminal(session).ReadOnly().AccessibleName("Session log").TestId("log")
                        .Border(1, ThemeColors.Divider).Padding(10).Grow())
            ).Gap(10).Padding(16);
        }) { MinSize = new Size(380, 320) };
    }

    private Node Shell(TerminalSession shell)
    {
        _shellView = Terminal(shell).AccessibleName("Local shell").TestId("shell");
        return Column(
            Row(
                Text("Local shell").TextStyle(FluentTextStyles.BodyStrong).Grow(),
                Await(async ct =>
                {
                    await shell.Completion.WaitAsync(ct);
                    return shell.ExitCode;
                }, loading: () => Text(() => $"{shell.Columns} × {shell.Rows}").Foreground(ThemeColors.ForegroundSecondary),
                    error: _ => Text("Disconnected"), content: code => Text($"Exited with code {code}"))
            ),
            _shellView.Border(1, ThemeColors.Divider).Padding(10).Grow()
        ).Gap(10).Grow(3);
    }

    protected override void OnStarted() => _shellView?.Focus();
}
