using System.ComponentModel;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fuju.Terminal.Tests;

[TestClass]
public sealed class LocalPtyTests
{
    [TestMethod]
    public void InvalidLaunchOptionsAreRejectedBeforeStartingTheChild()
    {
        Assert.Throws<ArgumentNullException>(() => LocalPty.Start(new() { Arguments = null! }));
        Assert.Throws<ArgumentNullException>(() => LocalPty.Start(new() { Environment = null! }));
        Assert.Throws<ArgumentException>(() => LocalPty.Start(new() { WorkingDirectory = ".\0ignored" }));
    }

    [TestMethod]
    public async Task EmptyShellVariableUsesTheSystemShell()
    {
        bool windows = OperatingSystem.IsWindows();
        await using var terminal = LocalPty.Start(new()
        {
            Environment = { [windows ? "ComSpec" : "SHELL"] = "" },
            Arguments = windows ? ["/d", "/c", "exit 31"] : ["-c", "exit 31"]
        });
        Assert.AreEqual(31, await terminal.ExitCode.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public async Task UnixShutdownLetsTheShellFlushBeforeForcedTermination()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var terminal = LocalPty.Start(new()
        {
            FileName = "/bin/sh",
            Arguments = ["-c", "trap 'exit 42' HUP; echo ready; while :; do read line; done"]
        });
        await new Output(terminal, timeout.Token).UntilAsync("ready");
        await terminal.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.AreEqual(42, await terminal.ExitCode);
    }

    [TestMethod]
    public async Task TerminalResizesAndDrainsOutputThroughExit()
    {
        Assert.IsTrue(LocalPty.IsSupported);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        bool windows = OperatingSystem.IsWindows();
        await using var terminal = LocalPty.Start(new()
        {
            FileName = windows ? "cmd.exe" : "/bin/sh",
            Arguments = windows ? ["/d", "/q"] :
                ["-c", "stty -echo; stty size; read line; stty size; printf '%s|%s|%s' \"$line\" \"$1\" \"$VALUE\"; exit 37",
                 "sh", "a 'quote'"],
            Columns = 92,
            Rows = 28,
            Environment = { ["VALUE"] = "two words" }
        });
        Assert.IsTrue(terminal.ProcessId > 0);
        Assert.IsTrue(terminal.ShellIntegrationState == ShellIntegrationState.Unsupported);
        var output = new Output(terminal, token);
        if (!windows)
            await output.UntilAsync("28 92");
        await terminal.ResizeAsync(115, 41, 9, 18, token);
        await terminal.WriteAsync(Encoding.UTF8.GetBytes(windows ? "echo %VALUE%\rexit 37\r" : "input\r"), token);
        await output.DrainAsync();
        Assert.AreEqual(37, await terminal.ExitCode.WaitAsync(token));
        if (!windows)
            StringAssert.Contains(output.Text, "41 115");
        StringAssert.Contains(output.Text, windows ? "two words" : "input|a 'quote'|two words");
    }

    [TestMethod]
    public async Task BlockedOperationsCancelAndDisposalReapsTheChild()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        bool windows = OperatingSystem.IsWindows();
        await using var terminal = LocalPty.Start(new()
        {
            FileName = windows ? "cmd.exe" : "/bin/sh",
            Arguments = windows ? ["/q", "/d", "/c", "echo ready & set /p X="] :
                ["-c", "stty raw -echo; printf ready; exec sleep 60"]
        });
        var output = new Output(terminal, token);
        await output.UntilAsync("ready");
        using var cancel = new CancellationTokenSource();
        if (!windows)
        {
            var read = terminal.ReadAsync(new byte[1], cancel.Token).AsTask();
            var write = terminal.WriteAsync(new byte[1024 * 1024], cancel.Token).AsTask();
            Assert.IsFalse(read.IsCompleted);
            Assert.IsFalse(write.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(token));
            await Assert.ThrowsAsync<OperationCanceledException>(() => write.WaitAsync(token));
        }
        else
        {
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                terminal.WriteAsync(new byte[1], cancel.Token).AsTask());
        }

        var draining = output.DrainAsync();
        Task closing = terminal.DisposeAsync().AsTask();
        Assert.AreSame(closing, terminal.DisposeAsync().AsTask());
        Assert.Throws<ObjectDisposedException>(() => terminal.ResizeAsync(80, 24));
        await closing.WaitAsync(token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => draining);
        Assert.IsTrue(terminal.ExitCode.IsCompletedSuccessfully);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => terminal.ReadAsync(new byte[1]).AsTask());
    }

    [TestMethod]
    public async Task UnixChildExitUnblocksWritesWhileADescendantHoldsTheTerminal()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var terminal = LocalPty.Start(new()
        {
            FileName = "/bin/sh",
            Arguments = ["-c", "stty raw -echo; trap '' HUP; sleep 5 & printf ready; wait"]
        });
        await new Output(terminal, timeout.Token).UntilAsync("ready");
        var write = terminal.WriteAsync(new byte[1024 * 1024], timeout.Token).AsTask();
        Assert.IsFalse(write.IsCompleted);
        using var child = System.Diagnostics.Process.GetProcessById(terminal.ProcessId);
        child.Kill();
        await terminal.ExitCode.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => write.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task ExecFailureIsDistinctFromExit127()
    {
        bool windows = OperatingSystem.IsWindows();
        var error = Assert.Throws<Win32Exception>(() => LocalPty.Start(new()
        {
            FileName = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        }));
        Assert.AreEqual(2, error.NativeErrorCode);
        await using var terminal = LocalPty.Start(new()
        {
            FileName = windows ? "cmd.exe" : "/bin/sh",
            Arguments = windows ? ["/d", "/c", "exit 127"] : ["-c", "exit 127"]
        });
        Assert.AreEqual(127, await terminal.ExitCode.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    internal sealed class Output(ITerminalTransport terminal, CancellationToken token)
    {
        private readonly byte[] _buffer = new byte[4096];
        private readonly StringBuilder _text = new();
        internal string Text => _text.ToString();

        internal async Task UntilAsync(string marker, int start = 0)
        {
            while (Text.IndexOf(marker, start, StringComparison.Ordinal) < 0)
                if (!await ReadAsync())
                    Assert.Fail($"EOF before {marker}. Output: {Text}");
        }

        internal async Task DrainAsync()
        {
            while (await ReadAsync()) { }
        }

        private async Task<bool> ReadAsync()
        {
            int n = await terminal.ReadAsync(_buffer, token);
            if (n == 0)
                return false;
            int start = Math.Max(0, _text.Length - 3);
            _text.Append(Encoding.UTF8.GetString(_buffer, 0, n));
            // Interactive editors query cursor position before accepting input.
            if (_text.ToString(start, _text.Length - start).Contains("\u001b[6n", StringComparison.Ordinal))
                await terminal.WriteAsync("\u001b[1;1R"u8.ToArray(), token);
            return true;
        }
    }
}
