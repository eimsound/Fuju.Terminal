using System;
using System.Collections.Generic;
using System.IO;

namespace Fuju.Terminal;

internal sealed class ShellIntegration : IDisposable
{
    private DirectoryInfo? _directory;
    internal ShellIntegrationState State { get; private set; }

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
                        return ["--rcfile", Write(".bashrc", Bash), "-i"];
                    case "zsh" when !OperatingSystem.IsWindows():
                        string restore = env.TryGetValue("ZDOTDIR", out string? original)
                            ? "export ZDOTDIR='" + original.Replace("'", "'\\''") + "'"
                            : "unset ZDOTDIR";
                        Write(".zshenv", "__term_dir=$ZDOTDIR\n" + restore + "\n" + ZshEnv);
                        Write(".zshrc", Zsh);
                        env["ZDOTDIR"] = _directory!.FullName;
                        return args;
                    case "fish" when !OperatingSystem.IsWindows():
                        return ["-i", "-C", Fish];
                    case "pwsh":
                        return [.. args, "-NoExit", "-Command", PowerShell];
                    case "nu":
                        return ["--execute", "$env.config.shell_integration.osc7 = true; $env.config.shell_integration.osc133 = true"];
                }
            }
            catch (Exception e) when (mode == ShellIntegrationMode.Auto && e is IOException or UnauthorizedAccessException)
            {
                Dispose();
                State = ShellIntegrationState.Failed;
                return args;
            }
        }

        if (mode == ShellIntegrationMode.Required)
            throw new NotSupportedException("This invocation does not support interactive shell integration.");
        State = ShellIntegrationState.Unsupported;
        return args;
    }

    private string Write(string name, string script)
    {
        _directory ??= Directory.CreateTempSubdirectory();
        string path = Path.Combine(_directory.FullName, name);
        File.WriteAllText(path, script.ReplaceLineEndings("\n"));
        return path;
    }

    public void Dispose()
    {
        if (_directory == null)
            return;
        try { _directory.Delete(true); }
        catch (DirectoryNotFoundException) { }
        _directory = null;
    }

    // Encode bytes, not Unicode code points. Keep control characters and
    // percent signs in the working directory out of the OSC framing.
    private const string ReportDirectory = """
        __term_cwd() {
            local LC_ALL=C p="$PWD" c out='' i
            for ((i=0; i<${#p}; i++)); do
                c=${p:$i:1}
                case "$c" in
                    [a-zA-Z0-9/._~-]) out+="$c" ;;
                    *) printf -v c '%%%02X' "'$c"; out+="$c" ;;
                esac
            done
            printf '\033]7;file://%s\007' "$out"
        }
        """;

    private const string Bash = """
        if [[ -r ~/.bashrc ]]; then source ~/.bashrc; fi
        """ + "\n" + ReportDirectory + "\n" + """
        __term_before_prompt() {
            local result=$?
            if [[ ${__term_ready-} ]]; then
                unset __term_ready
            elif [[ ${__term_started-} ]]; then
                printf '\033]133;D;%d\007' "$result"
            fi
            __term_started=1
            return "$result"
        }
        __term_prompt() {
            __term_cwd
            printf '\033]133;A\007'
            local end='\[\e]133;B\a\]'
            [[ $PS1 == *"$end" ]] || PS1+="$end"
        }
        __term_arm=''
        if (( BASH_VERSINFO[0] > 4 || BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] >= 4 )); then
            PS0+='\e]133;C\a'
        elif [[ -z $(trap -p DEBUG) ]]; then
            __term_debug() {
                if [[ ${__term_ready-} && $BASH_COMMAND != __term_before_prompt ]]; then
                    unset __term_ready
                    printf '\033]133;C\007'
                fi
            }
            trap __term_debug DEBUG
            __term_arm=$'\n__term_ready=1'
        fi
        if (( BASH_VERSINFO[0] > 5 || BASH_VERSINFO[0] == 5 && BASH_VERSINFO[1] >= 1 )); then
            PROMPT_COMMAND=(__term_before_prompt "${PROMPT_COMMAND[@]}" __term_prompt)
        else
            PROMPT_COMMAND=$'__term_before_prompt\n'"${PROMPT_COMMAND-}"$'\n__term_prompt'"$__term_arm"
        fi
        unset __term_arm
        """;

    // Install the prompt hooks after .zshrc, including when .zshenv moves it.
    private const string ZshEnv = """
        if [[ -r ${ZDOTDIR-$HOME}/.zshenv ]]; then source "${ZDOTDIR-$HOME}/.zshenv"; fi
        if [[ -o interactive && -o rcs ]]; then
            if (( ${+ZDOTDIR} )); then __term_zdotdir=$ZDOTDIR; fi
            ZDOTDIR=$__term_dir
        fi
        unset __term_dir
        """;

    private const string Zsh = """
        if (( ${+__term_zdotdir} )); then
            ZDOTDIR=$__term_zdotdir
            unset __term_zdotdir
        else
            unset ZDOTDIR
        fi
        if [[ -r ${ZDOTDIR-$HOME}/.zshrc ]]; then source "${ZDOTDIR-$HOME}/.zshrc"; fi
        """ + "\n" + ReportDirectory + "\n" + """
        __term_precmd() {
            local result=$?
            if [[ ${__term_running-} ]]; then printf '\033]133;D;%d\007' "$result"; fi
            unset __term_running
            __term_cwd
            printf '\033]133;A\007'
            local end=$'%{\033]133;B\007%}'
            [[ $PS1 == *"$end" ]] || PS1+="$end"
        }
        __term_preexec() {
            typeset -g __term_running=1
            printf '\033]133;C\007'
        }
        precmd_functions+=(__term_precmd)
        preexec_functions+=(__term_preexec)
        """;

    private const string Fish = """
        functions -c fish_prompt __term_user_prompt
        if string match -rq '^[1-3]\.' $version
            function fish_prompt
                set -l text (__term_user_prompt | string collect -N)
                set -l path (string escape --style=url "$PWD" | string replace -ai '%2F' /)
                printf '\e]7;file://%s\a\e]133;A\a%s\e]133;B\a' "$path" "$text"
            end
            function __term_preexec --on-event fish_preexec
                printf '\e]133;C\a'
            end
            function __term_postexec --on-event fish_postexec
                printf '\e]133;D;%d\a' $status
            end
        else
            # fish 4 emits the other markers itself.
            function fish_prompt
                __term_user_prompt
                printf '\e]133;B\a'
            end
        end
        """;

    private const string PowerShell = """
        $global:__termRunning = $false
        $global:__termPrompt = $function:prompt
        $global:__termRead = $function:PSConsoleHostReadLine
        if ($global:__termRead) {
            function global:PSConsoleHostReadLine {
                $line = & $global:__termRead
                $global:__termRunning = $true
                [Console]::Write("`e]133;C`a")
                return $line
            }
        }
        function global:prompt {
            $ok = $?
            if ($global:__termRunning) {
                $last = $ExecutionContext.SessionState.PSVariable.GetValue('global:LASTEXITCODE', 0)
                $code = if ($ok) { 0 } elseif ($last) { $last } else { 1 }
                [Console]::Write("`e]133;D;$code`a")
                $global:__termRunning = $false
            }
            if ($PWD.Provider.Name -eq 'FileSystem') {
                $uri = [Uri]::new($PWD.ProviderPath).AbsoluteUri
                [Console]::Write("`e]7;$uri`a")
            }
            [Console]::Write("`e]133;A`a")
            # Restore $? for the user's prompt without adding to $Error.
            if (!$ok) { Write-Error 'Command failed' -ErrorAction Ignore }
            $text = & $global:__termPrompt
            return "$text`e]133;B`a"
        }
        """;
}
