namespace Fuju.Terminal;

/// <summary>How attached views share a terminal grid.</summary>
public enum TerminalResizePolicy
{
    /// <summary>Use the first attached view with a measured size.</summary>
    Primary,
    /// <summary>Use the smallest width and height across measured views.</summary>
    Smallest,
    /// <summary>Only the host resizes the grid.</summary>
    Manual
}

/// <summary>Initial dimensions, storage limits and protocol permissions for a session.</summary>
public sealed class TerminalSessionOptions
{
    /// <summary>Initial width in columns.</summary>
    public int Columns { get; init; } = 80;
    /// <summary>Initial height in rows.</summary>
    public int Rows { get; init; } = 24;
    /// <summary>Initial cell width in pixels.</summary>
    public int CellWidth { get; init; } = 8;
    /// <summary>Initial cell height in pixels.</summary>
    public int CellHeight { get; init; } = 16;
    /// <summary>Scrollback row budget. The engine evicts whole pages, so more rows can remain.</summary>
    public int HistoryLines { get; init; } = 10000;
    /// <summary>Native scrollback budget in bytes.</summary>
    public int HistoryBytes { get; init; } = 64 << 20;
    /// <summary>Native image storage budget in bytes.</summary>
    public int ImageBytes { get; init; } = 10_000_000;
    /// <summary>How measured view sizes affect this session.</summary>
    public TerminalResizePolicy ResizePolicy { get; init; }
    /// <summary>Accept text writes to the standard clipboard for asynchronous delivery to the host.</summary>
    public bool AllowClipboardWrite { get; init; }
    internal bool? QueryPermission { get; private init; }
    /// <summary>Allow device and cursor status replies. Defaults to enabled for StartLocal only.</summary>
    public bool AllowQueries
    {
        get => QueryPermission ?? false;
        init => QueryPermission = value;
    }
}

/// <summary>Zero-based cell in the retained grid. Row zero is the oldest retained row.</summary>
public readonly struct TerminalPoint(int column, int row) : IEquatable<TerminalPoint>
{
    /// <summary>Zero-based column.</summary>
    public int Column { get; } = column;
    /// <summary>Zero-based row.</summary>
    public int Row { get; } = row;
    /// <inheritdoc/>
    public bool Equals(TerminalPoint other) => Column == other.Column && Row == other.Row;
    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TerminalPoint other && Equals(other);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Column, Row);
    /// <summary>Whether both points refer to the same cell.</summary>
    public static bool operator ==(TerminalPoint left, TerminalPoint right) => left.Equals(right);
    /// <summary>Whether the points refer to different cells.</summary>
    public static bool operator !=(TerminalPoint left, TerminalPoint right) => !left.Equals(right);
}

/// <summary>Inclusive endpoints of a linear or rectangular selection.</summary>
public sealed record TerminalSelection(TerminalPoint Start, TerminalPoint End, bool Rectangle = false);

/// <summary>Evidence of shell integration, independent of the launcher's configured policy.</summary>
public enum ShellIntegrationConfidence
{
    /// <summary>No integration detected.</summary>
    None,
    /// <summary>Startup hooks installed, awaiting shell output.</summary>
    Injected,
    /// <summary>The shell emitted semantic command markers.</summary>
    Observed
}

/// <summary>An OSC 133 command with its retained plain text output. Exit status may be absent.</summary>
public sealed record TerminalCommand(long Id, string Command, string Output, int? ExitCode, bool Truncated)
{
    /// <summary>Origin of the record. Injected local shell hooks tag markers with a per-launch token; other transports accept unauthenticated markers.</summary>
    public string Source => "OSC 133";
}

/// <summary>Progress state reported by a terminal application.</summary>
public enum TerminalProgressState
{
    /// <summary>Normal progress.</summary>
    Normal = EngineProgress.Set,
    /// <summary>The job reported an error.</summary>
    Error = EngineProgress.Error,
    /// <summary>The remaining amount is unknown.</summary>
    Indeterminate = EngineProgress.Indeterminate,
    /// <summary>The job is paused.</summary>
    Paused = EngineProgress.Pause
}

/// <summary>Latest OSC progress report.</summary>
public sealed record TerminalProgress(TerminalProgressState State, int Percent)
{
    /// <inheritdoc/>
    public bool Equals(TerminalProgress? other) =>
        other != null && (int)State == (int)other.State && Percent == other.Percent;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine((int)State, Percent);

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("State = ").Append(State switch
        {
            TerminalProgressState.Normal => nameof(TerminalProgressState.Normal),
            TerminalProgressState.Error => nameof(TerminalProgressState.Error),
            TerminalProgressState.Indeterminate => nameof(TerminalProgressState.Indeterminate),
            TerminalProgressState.Paused => nameof(TerminalProgressState.Paused),
            _ => ((int)State).ToString()
        });
        builder.Append(", Percent = ").Append(Percent);
        return true;
    }
}

/// <summary>Untrusted notification text supplied by the program.</summary>
public sealed record TerminalNotification(string Title, string Body);

/// <summary>An unrecognized OSC or APC payload, without delimiters.</summary>
public sealed record TerminalSequence(bool IsOsc, ReadOnlyMemory<byte> Payload, bool Truncated, bool BellTerminated);
