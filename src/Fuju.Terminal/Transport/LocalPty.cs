using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Fuju.Terminal;

/// <summary>A local process attached to a Unix PTY or Windows pseudoconsole.</summary>
public sealed class LocalPty : ITerminalTransport
{
    private readonly PtyBackend _backend;
    private readonly ShellIntegration _integration;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _reads = new(1);
    private readonly SemaphoreSlim _writes = new(1);
    private readonly Lock _lifetime = new();
    private Task? _disposal;

    private LocalPty(PtyBackend backend, ShellIntegration integration)
    {
        _backend = backend;
        _integration = integration;
    }

    /// <summary>Whether the native PTY facility is available on this host.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() ? WindowsPty.IsAvailable
        : (OperatingSystem.IsMacOS() || (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()))
          && !OperatingSystem.IsBrowser() && UnixPty.IsAvailable;

    bool ITerminalTransport.RedrawsOnResize => OperatingSystem.IsWindows();
    bool ITerminalTransport.ReportsProcessExit => true;

    /// <summary>The child process identifier.</summary>
    public int ProcessId => _backend.ProcessId;

    /// <summary>The launcher's integration result.</summary>
    public ShellIntegrationState ShellIntegrationState => _integration.State;

    string? ITerminalTransport.ShellIntegrationToken => _integration.Token;

    /// <summary>Completes with the process exit code or 128 plus the terminating Unix signal.</summary>
    public Task<int> ExitCode => _backend.ExitCode;

    /// <summary>Starts a process. Launch errors are reported before the transport is returned.</summary>
    public static LocalPty Start(LocalPtyOptions? options = null)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Local pseudoterminals are unavailable.");
        options ??= new LocalPtyOptions();
        ArgumentNullException.ThrowIfNull(options.Arguments);
        ArgumentNullException.ThrowIfNull(options.Environment);
        ValidateSize(options.Columns, options.Rows, options.CellWidth, options.CellHeight);

        bool windows = OperatingSystem.IsWindows();
        var env = new Dictionary<string, string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            string key = (string)item.Key;
            if (key.StartsWith("KITTY_", windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;
            env[key] = (string)item.Value!;
        }
        env.Remove("TERM_PROGRAM");
        env.Remove("TERM_PROGRAM_VERSION");
        env.Remove("WT_SESSION");
        env.Remove("WT_PROFILE_ID");
        env.Remove("VTE_VERSION");
        env.Remove("GHOSTTY_RESOURCES_DIR");
        env.Remove("WEZTERM_PANE");
        env.Remove("WEZTERM_UNIX_SOCKET");
        if (!windows)
            env["TERM"] = "xterm-256color";
        foreach (var (key, value) in options.Environment)
        {
            ValidateString(key);
            if (key.Length == 0 || key.Contains('='))
                throw new ArgumentException("Invalid environment key.", nameof(options));
            if (value == null)
                env.Remove(key);
            else
            {
                ValidateString(value);
                env[key] = value;
            }
        }

        string? shell = env.GetValueOrDefault(windows ? "ComSpec" : "SHELL");
        string file = options.FileName ?? (!string.IsNullOrEmpty(shell) ? shell
            : windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh");
        ArgumentException.ThrowIfNullOrEmpty(file);
        ValidateString(file);
        string cwd = options.WorkingDirectory ?? Environment.CurrentDirectory;
        ValidateString(cwd);
        cwd = Path.GetFullPath(cwd);
        var arguments = (string[])options.Arguments.Clone();
        foreach (string arg in arguments)
            ValidateString(arg);
        var integration = new ShellIntegration();
        try
        {
            arguments = integration.Prepare(options.ShellIntegration, file, arguments, env);
            PtyBackend backend;
            if (OperatingSystem.IsWindows())
                backend = new WindowsPty(file, arguments, env, cwd, options);
            else if (!OperatingSystem.IsBrowser() &&
                (OperatingSystem.IsMacOS() || (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())))
                backend = new UnixPty(file, arguments, env, cwd, options);
            else
                throw new PlatformNotSupportedException();
            return new LocalPty(backend, integration);
        }
        catch
        {
            integration.Dispose();
            throw;
        }
    }

    private static void ValidateString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0'))
            throw new ArgumentException("Process launch strings cannot contain NUL.");
    }

    private static void ValidateSize(int cols, int rows, int cellWidth, int cellHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cols, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cols, (int)short.MaxValue);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, (int)short.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegative(cellWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(cellHeight);
    }

    /// <inheritdoc/>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var pending = Link(cancellationToken);
        await _reads.WaitAsync(pending.Token).ConfigureAwait(false);
        try
        {
            return buffer.IsEmpty ? 0 : await _backend.ReadAsync(buffer, pending.Token).ConfigureAwait(false);
        }
        finally
        {
            _reads.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var pending = Link(cancellationToken);
        await _writes.WaitAsync(pending.Token).ConfigureAwait(false);
        try
        {
            await _backend.WriteAsync(buffer, pending.Token).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    private CancellationTokenSource Link(CancellationToken token)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            return CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, token);
        }
    }

    /// <inheritdoc/>
    public ValueTask ResizeAsync(int cols, int rows, int cellWidth = ITerminalTransport.UnknownPixels,
        int cellHeight = ITerminalTransport.UnknownPixels,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSize(cols, rows, cellWidth, cellHeight);
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            _backend.Resize(cols, rows, cellWidth, cellHeight);
        }
        return default;
    }

    /// <summary>Cancels outstanding I/O, terminates a running child and releases its terminal and startup files.
    /// Process wait errors are reported through <see cref="ExitCode"/>.</summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource start;
        lock (_lifetime)
        {
            if (_disposal != null)
                return new ValueTask(_disposal);
            start = new TaskCompletionSource();
            _disposal = CloseAsync(start.Task);
        }
        // Publish the task before cancellation can reenter DisposeAsync.
        start.SetResult();
        return new ValueTask(_disposal);
    }

    private async Task CloseAsync(Task start)
    {
        await start.ConfigureAwait(false);
        _shutdown.Cancel();
        await _reads.WaitAsync().ConfigureAwait(false);
        await _writes.WaitAsync().ConfigureAwait(false);
        try
        {
            await _backend.DisposeAsync().ConfigureAwait(false);
            await ((Task)ExitCode).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            _shutdown.Dispose();
            _integration.Dispose();
        }
    }
}

internal abstract class PtyBackend : IAsyncDisposable
{
    protected readonly TaskCompletionSource<int> Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<int> ExitCode => Exit.Task;
    internal int ProcessId { get; init; }
    internal abstract ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token);
    internal abstract ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token);
    internal abstract void Resize(int cols, int rows, int cellWidth, int cellHeight);
    public abstract ValueTask DisposeAsync();
}
