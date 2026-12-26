using System.Text;

namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private volatile bool _running;
    private int? _exitCode;
    private string _title = "", _workingDirectory = "";
    private long _bellCount;
    private TerminalNotification? _notification;
    private TerminalProgress? _progress;
    private bool _unread;

    /// <summary>Whether the transport is still running or draining output.</summary>
    public bool IsRunning => _running;
    /// <summary>Process exit status once all output has been consumed.</summary>
    public int? ExitCode => _exitCode;
    /// <summary>Most recent window title.</summary>
    public string Title => _title;
    /// <summary>Working directory reported by the application.</summary>
    public string WorkingDirectory => _workingDirectory;
    /// <summary>Number of bell events.</summary>
    public long BellCount => _bellCount;
    /// <summary>Latest notification from the application.</summary>
    public TerminalNotification? Notification => _notification;
    /// <summary>Progress reported by the application, or null when cleared.</summary>
    public TerminalProgress? Progress => _progress;
    /// <summary>Output has arrived since the session was last read.</summary>
    public bool HasUnreadOutput => _unread;

    private EngineReply Effect(EngineEvent kind, int a, int b, ReadOnlySpan<byte> data, ReadOnlySpan<byte> extra)
    {
        switch (kind)
        {
            case EngineEvent.Title: _title = Encoding.UTF8.GetString(data); break;
            case EngineEvent.WorkingDirectory: _workingDirectory = Encoding.UTF8.GetString(data); break;
            case EngineEvent.Bell: _bellCount++; break;
            case EngineEvent.Notification:
                _notification = new(Encoding.UTF8.GetString(data), Encoding.UTF8.GetString(extra));
                break;
            case EngineEvent.Progress: _progress = a == 0 ? null : new(a, b); break;
        }
        return default;
    }
}
