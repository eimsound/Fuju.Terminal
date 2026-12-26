using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fuju.Terminal.Tests;

[TestClass]
public sealed class ShellIntegrationTests
{
    [TestMethod]
    public async Task CommandInvocationsAreNeverRewritten()
    {
        bool windows = OperatingSystem.IsWindows();
        string file = windows ? "cmd.exe" : "/bin/bash";
        string[] arguments = windows ? ["/d", "/c", "echo plain"] : ["-c", "printf plain"];
        Assert.Throws<NotSupportedException>(() => LocalPty.Start(new()
        {
            FileName = file,
            Arguments = arguments,
            ShellIntegration = ShellIntegrationMode.Required
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var terminal = LocalPty.Start(new()
        {
            FileName = file,
            Arguments = arguments,
            ShellIntegration = ShellIntegrationMode.Off
        });
        Assert.IsTrue(terminal.ShellIntegrationState == ShellIntegrationState.Disabled);
        var output = new LocalPtyTests.Output(terminal, timeout.Token);
        await output.DrainAsync();
        StringAssert.Contains(output.Text, "plain");
        Assert.IsFalse(output.Text.Contains("]133;", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TokensStayOutOfShellCommandLines()
    {
        foreach (string shell in OperatingSystem.IsWindows() ? new[] { "pwsh.exe" } : ["bash", "zsh", "fish", "pwsh"])
        {
            using var integration = new ShellIntegration();
            string[] arguments = integration.Prepare(ShellIntegrationMode.Required, shell, [], []);
            Assert.IsFalse(string.IsNullOrEmpty(integration.Token), shell);
            foreach (string argument in arguments)
                Assert.IsFalse(argument.Contains(integration.Token, StringComparison.Ordinal), shell);
        }
    }

    [TestMethod]
    public async Task InteractiveStartupPreservesProfilesAndReportsCommandBoundaries()
    {
        if (OperatingSystem.IsWindows())
        {
            // ConPTY consumes OSCs in its console host on some releases.
            await CheckWindowsShellAsync();
            return;
        }

        await CheckShellAsync("/bin/bash", "bash");
        await CheckForgedMarkersAsync("/bin/bash", "bash");
        foreach (string shell in new[] { "zsh", "fish", "pwsh", "nu" })
        {
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
            {
                string path = Path.Combine(dir, shell);
                if (!File.Exists(path))
                    continue;
                await CheckShellAsync(path, shell);
                if (shell == "fish")
                    await CheckForgedMarkersAsync(path, shell);
                break;
            }
        }
    }

    private static async Task CheckForgedMarkersAsync(string file, string shell)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            await using var session = TerminalSession.StartLocal(new()
            {
                FileName = file,
                WorkingDirectory = root.FullName,
                Environment =
                {
                    ["HOME"] = root.FullName,
                    ["XDG_CONFIG_HOME"] = root.FullName,
                    ["XDG_CACHE_HOME"] = root.FullName,
                    ["XDG_DATA_HOME"] = root.FullName
                }
            });
            long first = await session.WaitForPromptAsync(cancellationToken: token);
            string command = shell == "fish"
                ? "printf '\\033]133;D;0\\007\\033]133;A\\007forged\\n'; false\r"
                : "printf '\\033]133;D;0\\007\\033]133;A\\007forged\\n'; (exit 19)\r";
            await session.SendTextAsync(command, token);
            long next = await session.WaitForPromptAsync(first, token);
            Assert.IsGreaterThan(first, next);
            var last = session.Commands[^1];
            StringAssert.Contains(last.Output, "forged");
            Assert.AreEqual(shell == "fish" ? 1 : 19, last.ExitCode);
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static async Task CheckWindowsShellAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var shell = LocalPty.Start(new() { FileName = "cmd.exe", Arguments = ["/d", "/q"] });
        Assert.IsTrue(shell.ShellIntegrationState == ShellIntegrationState.Unsupported);
        await shell.WriteAsync("exit 23\r"u8.ToArray(), timeout.Token);
        await new LocalPtyTests.Output(shell, timeout.Token).DrainAsync();
        Assert.AreEqual(23, await shell.ExitCode.WaitAsync(timeout.Token));
    }

    private static async Task CheckShellAsync(string file, string shell)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string home = root.FullName;
            string cwd = Directory.CreateDirectory(Path.Combine(home, "space # %2F")).FullName;
            string zdir = Directory.CreateDirectory(Path.Combine(home, "z's config")).FullName;
            File.WriteAllText(Path.Combine(home, ".bashrc"),
                "PS1='user-prompt>'; PROMPT_COMMAND='echo user-status-$?'\n");
            File.WriteAllText(Path.Combine(zdir, ".zshenv"), "export CONFIG_LOADED=yes\n");
            File.WriteAllText(Path.Combine(zdir, ".zshrc"),
                "dynamic_prompt() { PS1='user-prompt>'; }\n" +
                "if [[ $CONFIG_LOADED = yes && $ZDOTDIR = \"$HOME/z's config\" ]]; then precmd_functions+=(dynamic_prompt); fi\n");
            Directory.CreateDirectory(Path.Combine(home, "fish"));
            File.WriteAllText(Path.Combine(home, "fish/config.fish"),
                "function fish_prompt; printf 'user-prompt>'; end\n");
            Directory.CreateDirectory(Path.Combine(home, "powershell"));
            File.WriteAllText(Path.Combine(home, "powershell/Microsoft.PowerShell_profile.ps1"),
                "Set-StrictMode -Version Latest\n" +
                "function prompt { Write-Host \"status-$?\" -NoNewline; 'user-prompt>' }\n");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            await using var terminal = LocalPty.Start(new()
            {
                FileName = file,
                WorkingDirectory = cwd,
                Environment =
                {
                    ["HOME"] = home,
                    ["ZDOTDIR"] = zdir,
                    ["XDG_CONFIG_HOME"] = home,
                    ["XDG_CACHE_HOME"] = home,
                    ["XDG_DATA_HOME"] = home,
                    ["POWERSHELL_TELEMETRY_OPTOUT"] = "1"
                }
            });
            Assert.IsTrue(terminal.ShellIntegrationState == ShellIntegrationState.Injected);
            string? aidToken = ((ITerminalTransport)terminal).ShellIntegrationToken;
            if (shell == "nu")
                Assert.IsNull(aidToken);
            else
                Assert.IsFalse(string.IsNullOrEmpty(aidToken));
            var output = new LocalPtyTests.Output(terminal, token);
            string promptEnd = aidToken == null ? "\u001b]133;B" : $"\u001b]133;B;aid={aidToken}";
            await output.UntilAsync(promptEnd);
            if (shell != "nu")
                StringAssert.Contains(output.Text, "user-prompt>");
            StringAssert.Contains(output.Text, "\u001b]7;file://");
            if (shell is "bash" or "zsh" or "fish")
            {
                int uriStart = output.Text.LastIndexOf("file://", StringComparison.Ordinal);
                int uriEnd = output.Text.IndexOfAny(['\a', '\u001b'], uriStart);
                var uri = new Uri(output.Text[uriStart..uriEnd]);
                StringAssert.EndsWith(Uri.UnescapeDataString(uri.AbsolutePath), $"/{root.Name}/space # %2F");
            }
            if (shell == "bash")
            {
                int next = output.Text.Length;
                await terminal.WriteAsync("\r"u8.ToArray(), token);
                await output.UntilAsync("\u001b]133;B", next);
                Assert.IsFalse(output.Text.Contains("\u001b]133;C", StringComparison.Ordinal));
                Assert.IsFalse(output.Text.Contains("\u001b]133;D", StringComparison.Ordinal));
            }
            if (shell == "pwsh")
            {
                int status = output.Text.IndexOf("status-True", StringComparison.Ordinal);
                Assert.IsTrue(status >= 0 && status > output.Text.IndexOf("\u001b]133;A", StringComparison.Ordinal));
                Assert.IsTrue(status < output.Text.IndexOf("\u001b]133;B", StringComparison.Ordinal));
            }
            await terminal.WriteAsync(Encoding.UTF8.GetBytes(shell == "nu" ? "^false\r" : "false\r"), token);
            await output.UntilAsync(aidToken == null ? "\u001b]133;D;1" : $"\u001b]133;D;1;aid={aidToken}");
            if (shell == "bash")
                await output.UntilAsync("user-status-1");
            if (shell == "pwsh")
                await output.UntilAsync("status-False");

            int start = 0;
            foreach (string phase in new[] { "A", "B", "C", "D" })
            {
                string marker = aidToken == null ? "\u001b]133;" + phase
                    : phase == "D" ? $"\u001b]133;D;1;aid={aidToken}" : $"\u001b]133;{phase};aid={aidToken}";
                int index = output.Text.IndexOf(marker, start, StringComparison.Ordinal);
                Assert.IsTrue(index >= 0, $"{shell} did not report phase {phase}");
                start = index + 1;
            }
        }
        finally
        {
            root.Delete(true);
        }
    }
}
