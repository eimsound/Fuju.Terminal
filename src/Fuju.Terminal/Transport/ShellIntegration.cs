using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Fuju.Terminal;

internal sealed class ShellIntegration : IDisposable
{
    private const string TokenPlaceholder = "__TERM_TOKEN__";
    private DirectoryInfo? _directory;
    internal ShellIntegrationState State { get; private set; }
    internal string? Token { get; private set; }

    internal string[] Prepare(ShellIntegrationMode mode, string file, string[] args, Dictionary<string, string> env)
    {
        if (mode == ShellIntegrationMode.Off)
            return args;
        string shell = Path.GetFileName(file);
        if (OperatingSystem.IsWindows())
        {
            shell = shell.ToLowerInvariant();
            if (shell.EndsWith(".exe", StringComparison.Ordinal))
                shell = shell[..^4];
        }

        // Never rewrite scripts, commands, custom rc files or profile opt-outs.
        bool interactive = args.Length == 0 || (args.Length == 1 &&
            (args[0] == "-i" && shell is "bash" or "zsh" or "fish" or "nu"
             || args[0] == "--interactive" && shell is "fish" or "nu"
             || shell == "pwsh" && args[0].Equals("-NoLogo", StringComparison.OrdinalIgnoreCase)));
        if (interactive)
        {
            State = ShellIntegrationState.Injected;
            try
            {
                switch (shell)
                {
                    case "bash" when !OperatingSystem.IsWindows():
                        return ["--rcfile", Write(".bashrc", WithToken(Bash)), "-i"];
                    case "zsh" when !OperatingSystem.IsWindows():
                        string restore = env.TryGetValue("ZDOTDIR", out string? original)
                            ? "export ZDOTDIR='" + original.Replace("'", "'\\''") + "'"
                            : "unset ZDOTDIR";
                        Write(".zshenv", restore + "\n" + WithToken(Zsh));
                        env["ZDOTDIR"] = _directory!.FullName;
                        return args;
                    // Keep the token out of the command line, which other local users can list.
                    case "fish" when !OperatingSystem.IsWindows():
                        return ["-i", "-C", "source " + FishQuote(Write("integration.fish", WithToken(Fish)))];
                    case "pwsh":
                        // A script block, unlike a script file, runs under any execution policy.
                        string script = Write("integration.ps1", WithToken(PowerShell));
                        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
                        return [.. args, "-NoExit", "-Command",
                            ". ([ScriptBlock]::Create([IO.File]::ReadAllText(" +
                            "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + encoded + "')))))"];
                    case "nu":
                        string path = Write("integration.nu", WithToken(Nu));
                        string fence = "#";
                        while (path.Contains("'" + fence, StringComparison.Ordinal))
                            fence += "#";
                        return [.. args, "--execute", "source r" + fence + "'" + path + "'" + fence];
                }
            }
            catch (Exception e) when (mode == ShellIntegrationMode.Auto && e is IOException or UnauthorizedAccessException)
            {
                Dispose();
                Token = null;
                State = ShellIntegrationState.Failed;
                return args;
            }
        }

        if (mode == ShellIntegrationMode.Required)
            throw new NotSupportedException("This invocation does not support interactive shell integration.");
        State = ShellIntegrationState.Unsupported;
        return args;
    }

    private string WithToken(string script)
    {
        Token ??= RandomNumberGenerator.GetHexString(32, lowercase: true);
        return script.Replace(TokenPlaceholder, Token, StringComparison.Ordinal);
    }

    private string Write(string name, string script)
    {
        _directory ??= Directory.CreateTempSubdirectory();
        string path = Path.Combine(_directory.FullName, name);
        File.WriteAllText(path, script.ReplaceLineEndings("\n"));
        return path;
    }

    private static string FishQuote(string value) =>
        "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    public void Dispose()
    {
        if (_directory == null)
            return;
        try { _directory.Delete(true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        _directory = null;
    }

    // Percent-encode bytes, not Unicode code points, into __term_reply. Keeps control
    // characters, semicolons and percent signs out of the OSC framing.
    private const string EncodeUrl = """
            local LC_ALL=C p="$1" c i
            for ((i=0; i<${#p}; i++)); do
                c=${p:$i:1}
                case "$c" in
                    [a-zA-Z0-9/._~-]) __term_reply+="$c" ;;
                    *) printf -v c '%%%02X' "'$c"; __term_reply+="$c" ;;
                esac
            done
            """;

    private const string ReportDirectory = """
            __term_url "$PWD"
            printf '\033]7;file://%s\007' "$__term_reply"
            """;

    private const string Bash = $$"""
        if [[ -r /etc/bash.bashrc ]]; then source /etc/bash.bashrc; fi
        if [[ -r ~/.bashrc ]]; then source ~/.bashrc; fi
        export -n PS0 2>/dev/null || true
        export -n PS1 2>/dev/null || true
        __term_url() {
            __term_reply=''
            {{EncodeUrl}}
        }
        __term_cwd() {
            {{ReportDirectory}}
        }
        __term_before_prompt() {
            local result=$?
            if [[ ${__term_running-} ]]; then
                printf '\033]133;D;%d;aid=__TERM_TOKEN__\007' "$result"
            fi
            unset __term_ready __term_running
            return "$result"
        }
        __term_prompt() {
            __term_cwd
            printf '\033]133;A;aid=__TERM_TOKEN__\007'
            export -n PS1 2>/dev/null || true
            local end='\[\e]133;B;aid=__TERM_TOKEN__\a\]'
            [[ ${PS1-} == *"$end" ]] || PS1+="$end"
        }
        __term_arm=''
        if (( BASH_VERSINFO[0] > 4 || BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] >= 4 )) && shopt -q promptvars; then
            # PS0 is expanded only before a command, including on Bash 4.4.
            # An empty substring lets the arithmetic update run in this shell.
            PS0+='\e]133;C;aid=__TERM_TOKEN__\a${__term_arm:0:$((__term_running=1,0))}'
        elif [[ -z $(trap -p DEBUG) ]]; then
            __term_debug() {
                if [[ ${__term_ready-} && ${BASH_COMMAND-} != __term_before_prompt ]]; then
                    unset __term_ready
                    __term_running=1
                    printf '\033]133;C;aid=__TERM_TOKEN__\007'
                fi
            }
            trap __term_debug DEBUG
            __term_arm=$'\n__term_ready=1'
        fi
        if (( BASH_VERSINFO[0] > 5 || BASH_VERSINFO[0] == 5 && BASH_VERSINFO[1] >= 1 )); then
            PROMPT_COMMAND=(__term_before_prompt ${PROMPT_COMMAND[@]+"${PROMPT_COMMAND[@]}"} __term_prompt)
            if [[ $__term_arm ]]; then PROMPT_COMMAND+=(__term_ready=1); fi
        else
            PROMPT_COMMAND=$'__term_before_prompt\n'"${PROMPT_COMMAND-}"$'\n__term_prompt'"$__term_arm"
        fi
        __term_arm=''
        """;

    // Restore ZDOTDIR before the real .zshenv and leave startup to zsh.
    // In particular the system zshrc must see the user's configuration.
    private const string Zsh = $$"""
        if [[ -r ${ZDOTDIR:-$HOME}/.zshenv ]]; then source "${ZDOTDIR:-$HOME}/.zshenv"; fi
        [[ -o interactive && -o rcs ]] || return
        __term_url() {
            emulate -L zsh
            typeset -g __term_reply=''
            {{EncodeUrl}}
        }
        __term_cwd() {
            emulate -L zsh
            {{ReportDirectory}}
        }
        # Continuation lines, vared and select also start the line editor.
        __term_line_init() {
            emulate -L zsh
            if [[ ${CONTEXT-} == start ]]; then printf '\033]133;B;aid=__TERM_TOKEN__\007'; fi
        }
        __term_precmd() {
            local result=$?
            emulate -L zsh
            if [[ ${__term_running-} ]]; then printf '\033]133;D;%d;aid=__TERM_TOKEN__\007' "$result"; fi
            unset __term_running
            __term_cwd
            printf '\033]133;A;aid=__TERM_TOKEN__\007'
            # Install after user startup so dynamic prompts can still replace PS1.
            if [[ -o zle ]]; then
                if [[ ${__term_zle-} ]]; then return; fi
                if zmodload zsh/zle && autoload -Uz +X add-zle-hook-widget 2>/dev/null &&
                    add-zle-hook-widget line-init __term_line_init; then
                    typeset -g __term_zle=1
                    return
                fi
            fi
            typeset -g +x PS1 2>/dev/null || true
            local end=$'%{\033]133;B;aid=__TERM_TOKEN__\007%}'
            [[ ${PS1-} == *"$end" ]] || PS1+="$end"
        }
        __term_preexec() {
            emulate -L zsh
            typeset -g __term_running=1
            __term_url "$1"
            printf '\033]133;C;cmdline_url=%s;aid=__TERM_TOKEN__\007' "$__term_reply"
        }
        __term_install() {
            emulate -L zsh
            typeset -ga precmd_functions preexec_functions
            precmd_functions+=(__term_precmd)
            preexec_functions+=(__term_preexec)
        }
        # A scheduled event runs before the first prompt, after startup files
        # that may assign the hook arrays, and after their precmd hooks.
        if zmodload zsh/sched 2>/dev/null; then
            __term_first() { __term_install; __term_precmd; }
            sched +0 __term_first
        else
            __term_install
        fi
        """;

    private const string Fish = """
        functions -c fish_prompt __term_user_prompt
        function fish_prompt
            set -l text (__term_user_prompt | string collect -N)
            set -l path (string escape --style=url "$PWD" | string replace -ai '%2F' /)
            printf '\e]7;file://%s\a\e]133;A;aid=__TERM_TOKEN__\a%s\e]133;B;aid=__TERM_TOKEN__\a' "$path" "$text"
        end
        function __term_preexec --on-event fish_preexec
            printf '\e]133;C;cmdline_url=%s;aid=__TERM_TOKEN__\a' (string escape --style=url -- $argv[1])
        end
        function __term_postexec --on-event fish_postexec
            printf '\e]133;D;%d;aid=__TERM_TOKEN__\a' $status
        end
        """;

    private const string PowerShell = """
        $global:__termRunning = $false
        $global:__termPrompt = $function:prompt
        $global:__termRead = $function:PSConsoleHostReadLine
        if ($global:__termRead) {
            function global:PSConsoleHostReadLine {
                $line = & $global:__termRead
                if (![string]::IsNullOrWhiteSpace($line)) {
                    $global:__termPreviousError = if ($Error.Count) { $Error[0] }
                    $global:__termRunning = $true
                    $url = [Uri]::EscapeDataString($line)
                    [Console]::Write("`e]133;C;cmdline_url=$url;aid=__TERM_TOKEN__`a")
                }
                return $line
            }
        }
        function global:prompt {
            $ok = $?
            if ($global:__termRunning) {
                $last = $ExecutionContext.SessionState.PSVariable.GetValue('global:LASTEXITCODE', 0)
                # Cmdlet failures leave LASTEXITCODE unchanged.
                $newError = $Error.Count -and ![object]::ReferenceEquals($Error[0], $global:__termPreviousError)
                $code = if ($ok) { 0 } elseif ($newError -or !$last) { 1 } else { $last }
                $global:__termPreviousError = $null
                [Console]::Write("`e]133;D;$code;aid=__TERM_TOKEN__`a")
                $global:__termRunning = $false
            }
            if ($PWD.Provider.Name -eq 'FileSystem') {
                $uri = [Uri]::new($PWD.ProviderPath).AbsoluteUri
                [Console]::Write("`e]7;$uri`a")
            }
            [Console]::Write("`e]133;A;aid=__TERM_TOKEN__`a")
            # Restore $? for the user's prompt without adding to $Error.
            if (!$ok) { Write-Error 'Command failed' -ErrorAction Ignore }
            $text = & $global:__termPrompt
            return "$text`e]133;B;aid=__TERM_TOKEN__`a"
        }
        """;

    // Nushell's own OSC 133 markers cannot carry a token, so emit them from hooks.
    private const string Nu = """
        $env.config.shell_integration.osc7 = true
        $env.config.shell_integration.osc133 = false
        $env.__term_running = false
        def __term_hooks [h] {
            let t = ($h | describe)
            if $h == null { [] } else if ($t starts-with 'list') or ($t starts-with 'table') { $h } else { [$h] }
        }
        $env.config.hooks.pre_prompt = (__term_hooks $env.config.hooks.pre_prompt? | append {||
            if $env.__term_running { print -n $"\e]133;D;($env.LAST_EXIT_CODE);aid=__TERM_TOKEN__\u{7}" }
            $env.__term_running = false
            print -n "\e]133;A;aid=__TERM_TOKEN__\u{7}"
        })
        $env.config.hooks.pre_execution = (__term_hooks $env.config.hooks.pre_execution? | append {||
            let line = commandline
            if ($line | str trim | is-empty) { return }
            $env.__term_running = true
            print -n $"\e]133;C;cmdline_url=($line | url encode --all);aid=__TERM_TOKEN__\u{7}"
        })
        hide __term_hooks
        def --env __term_indicator [name: string, fallback: string] {
            let original = if $name in $env { $env | get $name } else { $fallback }
            load-env { $name: {||
                let text = if ($original | describe) starts-with 'closure' { do $original } else { $original }
                $"($text)\e]133;B;aid=__TERM_TOKEN__\u{7}"
            } }
        }
        __term_indicator PROMPT_INDICATOR '> '
        __term_indicator PROMPT_INDICATOR_VI_INSERT ': '
        __term_indicator PROMPT_INDICATOR_VI_NORMAL '> '
        hide __term_indicator
        """;
}
