using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fuju.Terminal;

/// <summary>A full-duplex byte connection. A session may read and write concurrently.</summary>
public interface ITerminalTransport : IAsyncDisposable
{
    /// <summary>Unknown cell dimension, following the PTY window size convention.</summary>
    const int UnknownPixels = 0;

    /// <summary>Whether the peer accepts user input and replies.</summary>
    bool CanWrite => true;

    /// <summary>Whether the peer redraws its own screen when enlarged, as ConPTY does.</summary>
    bool RedrawsOnResize => false;

    /// <summary>Whether the peer reports process exit independently of EOF.</summary>
    bool ReportsProcessExit => false;

    /// <summary>Shell hooks supplied at launch, before any markers have arrived.</summary>
    ShellIntegrationState ShellIntegrationState => ShellIntegrationState.Disabled;

    /// <summary>Per-launch OSC 133 aid token emitted by injected shell hooks, or null to accept unauthenticated markers.</summary>
    string? ShellIntegrationToken => null;

    /// <summary>Completes with the remote exit status. Drain remaining output even after exit.</summary>
    Task<int> ExitCode { get; }

    /// <summary>Reads output. Zero means EOF for a nonempty destination.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>Writes all input with backpressure. Cancellation may leave a prefix written.</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>Sets the terminal dimensions concurrently with reads and writes. Pass zero for unknown cell sizes in pixels.</summary>
    ValueTask ResizeAsync(int cols, int rows, int cellWidth = UnknownPixels, int cellHeight = UnknownPixels,
        CancellationToken cancellationToken = default);
}

/// <summary>Launch policy for local shell prompt and working directory reporting.</summary>
public enum ShellIntegrationMode
{
    /// <summary>Try known interactive shells and fall back to a normal launch.</summary>
    Auto,
    /// <summary>Leave startup entirely to the child.</summary>
    Off,
    /// <summary>Reject launches for which startup hooks cannot be supplied.</summary>
    Required
}

/// <summary>What the launcher supplied. The shell may still override or disable its hooks.</summary>
public enum ShellIntegrationState
{
    /// <summary>Explicitly disabled.</summary>
    Disabled,
    /// <summary>The executable or invocation is not eligible.</summary>
    Unsupported,
    /// <summary>Startup hooks or native shell integration options were supplied.</summary>
    Injected,
    /// <summary>Setup failed and automatic mode launched without integration.</summary>
    Failed
}

/// <summary>Parameters for a local pseudoterminal.</summary>
public sealed class LocalPtyOptions
{
    /// <summary>Executable name or path. Defaults to SHELL or /bin/sh on Unix and ComSpec or cmd.exe on Windows.</summary>
    public string? FileName { get; init; }

    /// <summary>Separate arguments without the executable or shell quoting.</summary>
    public string[] Arguments { get; init; } = [];

    /// <summary>Child's initial working directory. Defaults to the host working directory.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Overrides inherited variables. Null values remove variables.</summary>
    public System.Collections.Generic.IDictionary<string, string?> Environment { get; init; }
        = new System.Collections.Generic.Dictionary<string, string?>();

    /// <summary>Initial width in columns.</summary>
    public int Columns { get; init; } = 80;

    /// <summary>Initial height in rows.</summary>
    public int Rows { get; init; } = 24;

    /// <summary>Initial cell width in pixels, or zero if unknown.</summary>
    public int CellWidth { get; init; } = ITerminalTransport.UnknownPixels;

    /// <summary>Initial cell height in pixels, or zero if unknown.</summary>
    public int CellHeight { get; init; } = ITerminalTransport.UnknownPixels;

    /// <summary>Whether to supply startup hooks. Defaults to automatic detection.</summary>
    public ShellIntegrationMode ShellIntegration { get; init; }
}
