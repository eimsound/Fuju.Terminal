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
        foreach (string shell in OperatingSystem.IsWindows() ? new[] { "pwsh.exe" } : ["bash", "zsh", "fish", "pwsh", "nu"])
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

        // Every installed shell is checked. CI names the shells it installs,
        // so one that goes missing there fails instead of passing unnoticed.
        string[] required = ["bash", .. (Environment.GetEnvironmentVariable("FUJU_TERMINAL_TEST_SHELLS") ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        foreach (string shell in new[] { "bash", "zsh", "fish", "pwsh", "nu" })
        {
            string? path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
                .Select(dir => Path.Combine(dir, shell)).FirstOrDefault(File.Exists);
            if (path == null)
            {
                Assert.DoesNotContain(shell, required, $"{shell} is required but not installed.");
                continue;
            }
            try
            {
                await CheckShellAsync(path, shell);
                await CheckForgedMarkersAsync(path, shell);
            }
            catch (OperationCanceledException e)
            {
                throw new TimeoutException($"Timed out testing {shell} integration.", e);
            }
        }
    }

    [TestMethod]
    public async Task BashReportsCommandsWithoutPromptExpansion()
    {
        // Windows has no Bash integration.
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, ".bashrc"), "shopt -u promptvars\n");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            await using var session = TerminalSession.StartLocal(new()
            {
                FileName = "/bin/bash",
                WorkingDirectory = root.FullName,
                Environment = { ["HOME"] = root.FullName }
            });
            long prompt = await session.WaitForPromptAsync(cancellationToken: token);
            foreach (var (command, code) in new[] { ("false", 1), ("true", 0) })
            {
                await session.SendTextAsync(command + "\r", token);
                prompt = await session.WaitForPromptAsync(prompt, token);
                Assert.AreEqual(code, session.Commands[^1].ExitCode, command);
            }
        }
        finally
        {
            root.Delete(true);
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
                    ["ZDOTDIR"] = null,
                    // Ubuntu's system zshrc can prompt about completion directory permissions.
                    ["skip_global_compinit"] = "1",
                    ["XDG_CONFIG_HOME"] = root.FullName,
                    ["XDG_CACHE_HOME"] = root.FullName,
                    ["XDG_DATA_HOME"] = root.FullName
                }
            });
            long first = await session.WaitForPromptAsync(cancellationToken: token);
            // Output forges markers without the token; external printf and sh behave alike in every shell.
            string command = "printf '\\033]133;D;0\\007\\033]133;A\\007forged\\n'; sh -c 'exit 19'";
            await session.SendTextAsync((shell == "nu" ? "^" + command : command) + "\r", token);
            long next = await session.WaitForPromptAsync(first, token);
            Assert.IsGreaterThan(first, next);
            var last = session.Commands[^1];
            StringAssert.Contains(last.Output, "forged");
            Assert.AreEqual(19, last.ExitCode, shell);
            if (shell is "zsh" or "fish" or "pwsh" or "nu")
                Assert.AreEqual(shell == "nu" ? "^" + command : command, last.Command, shell);

            if (shell is "bash" or "zsh" or "fish")
            {
                // A continuation line starts the line editor again without a new prompt.
                await session.SendTextAsync("echo one \\\r", token);
                await session.SendTextAsync("two\r", token);
                long after = await session.WaitForPromptAsync(next, token);
                Assert.AreEqual(next + 1, after, shell);
                last = session.Commands[^1];
                StringAssert.Contains(last.Output, "one two");
                Assert.AreEqual(0, last.ExitCode, shell);
                if (shell != "bash")
                    Assert.AreEqual("echo one \\\ntwo", last.Command, shell);
                next = after;
            }

            if (shell == "zsh")
            {
                // vared starts the line editor inside a running command.
                await session.SendTextAsync("vared -c answer; echo got-$answer; (exit 7)\r", token);
                await session.SendTextAsync("yes\r", token);
                long after = await session.WaitForPromptAsync(next, token);
                Assert.AreEqual(next + 1, after);
                last = session.Commands[^1];
                StringAssert.Contains(last.Output, "got-yes");
                Assert.AreEqual(7, last.ExitCode);
            }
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
                "if [[ $CONFIG_LOADED = yes && $ZDOTDIR = \"$HOME/z's config\" ]]; then precmd_functions=(dynamic_prompt); fi\n");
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
                    ["skip_global_compinit"] = "1",
                    ["XDG_CONFIG_HOME"] = home,
                    ["XDG_CACHE_HOME"] = home,
                    ["XDG_DATA_HOME"] = home,
                    ["POWERSHELL_TELEMETRY_OPTOUT"] = "1"
                }
            });
            Assert.IsTrue(terminal.ShellIntegrationState == ShellIntegrationState.Injected);
            string? aidToken = ((ITerminalTransport)terminal).ShellIntegrationToken;
            Assert.IsFalse(string.IsNullOrEmpty(aidToken));
            var output = new LocalPtyTests.Output(terminal, token);
            string promptEnd = $"\u001b]133;B;aid={aidToken}";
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
            // An empty line runs no command.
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
            await output.UntilAsync($"\u001b]133;D;1;aid={aidToken}");
            if (shell == "bash")
                await output.UntilAsync("user-status-1");
            if (shell == "pwsh")
                await output.UntilAsync("status-False");

            int start = 0;
            foreach (string phase in new[] { "A", "B", "C", "D" })
            {
                string marker = phase switch
                {
                    "C" => "\u001b]133;C;",
                    "D" => $"\u001b]133;D;1;aid={aidToken}",
                    _ => $"\u001b]133;{phase};aid={aidToken}"
                };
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
