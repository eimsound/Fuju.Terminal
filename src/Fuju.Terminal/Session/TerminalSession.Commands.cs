namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private ShellIntegrationConfidence _confidence;
    private readonly Queue<TerminalCommand> _commands = new();
    private int _retained;
    private TerminalCommand? _active, _beforeAlternate;
    private long _nextCommand, _promptCount;
    private bool _atPrompt;
    private TaskCompletionSource<long>? _nextPrompt;
    private EngineEvent? _marker;
    private string _argument = "";
    private int? _status;
    private TerminalEngine.Pin _input, _outputStart, _prompt;
    private bool _resetPins;

    /// <summary>Level of evidence for shell integration.</summary>
    public ShellIntegrationConfidence IntegrationConfidence => Observe(ref _confidence);
    /// <summary>Number of primary prompts reported by OSC 133.</summary>
    public long PromptCount => Observe(ref _promptCount);
    /// <summary>True between a primary prompt or input marker and the start of output.</summary>
    public bool IsAtPrompt => Observe(ref _atPrompt);
    /// <summary>Command currently producing output.</summary>
    public TerminalCommand? ActiveCommand
    {
        get
        {
            Observe(ref _revision);
            lock (_gate)
                return _disposed == 0 ? CurrentCommand() : _active;
        }
    }

    /// <summary>Completed commands, oldest first. Retains at most 256 entries and one million characters.</summary>
    public IReadOnlyList<TerminalCommand> Commands
    {
        get
        {
            Observe(ref _revision);
            lock (_gate)
                return _commands.ToArray();
        }
    }

    /// <summary>Wait for the current or next prompt. Pass the last seen count to require a newer one.</summary>
    public Task<long> WaitForPromptAsync(long? after = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (after.HasValue ? after < _promptCount : _atPrompt)
                return Task.FromResult(_promptCount);
            if (after > _promptCount)
                throw new ArgumentOutOfRangeException(nameof(after));
            if (!_running && _transport != null)
                return Task.FromException<long>(new EndOfStreamException());
            _nextPrompt ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextPrompt.Task.WaitAsync(cancellationToken);
        }
    }

    // A callback cannot query the engine. Stop at parser-reported OSC boundaries
    // so the cursor belongs to the marker, even for several commands per read.
    private void Feed(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;
        SetUnread(!_focused);
        while (!bytes.IsEmpty)
        {
            _replyingToClipboard = false;
            // The main screen cursor is unavailable once the alternate screen is active,
            // so record the command output just before a full-screen program takes over.
            int write = bytes.Length;
            if (_active != null && _outputStart.IsSet && !_engine.Alternate && AlternateScreenEntry(bytes) is >= 0 and var entry)
            {
                if (entry == 0)
                    _beforeAlternate = CurrentCommand();
                else
                    write = entry;
            }
            bytes = bytes[_engine.WriteUntilBoundary(bytes[..write])..];
            if (_size.Columns != _engine.Columns)
            {
                _size = _size with { Columns = _engine.Columns };
                _dirty = true;
            }
            if (_resetPins)
            {
                _engine.Clear(ref _prompt);
                _engine.Clear(ref _input);
                _engine.Clear(ref _outputStart);
                _resetPins = false;
            }
            if (_marker is { } kind)
            {
                _marker = null;
                HandleMarker(kind);
            }
        }
        if (_active != null)
            _dirty = true;
        CheckHold();
        Invalidate();
    }

    private void HandleMarker(EngineEvent kind)
    {
        _confidence = ShellIntegrationConfidence.Observed;
        switch (kind)
        {
            case EngineEvent.PromptStart:
            case EngineEvent.InputStart:
                FinishCommand(null);
                // Fish redraws the same prompt on resize. A blank Enter instead moves to a new line.
                if (!_atPrompt || (kind == EngineEvent.PromptStart &&
                    Locate(_prompt)?.Row != _engine.Grid.History + _engine.Grid.Y))
                {
                    TrackCursor(ref _prompt);
                    _promptCount++;
                    _nextPrompt?.TrySetResult(_promptCount);
                    _nextPrompt = null;
                }
                _atPrompt = true;
                if (kind == EngineEvent.InputStart)
                    TrackCursor(ref _input);
                else
                    _engine.Clear(ref _input);
                break;
            case EngineEvent.OutputStart:
                FinishCommand(null);
                _atPrompt = false;
                string command = _argument;
                if (command.Length == 0 && _input.IsSet)
                    command = UntilCursor(_input, out _).TrimEnd();
                _engine.Clear(ref _input);
                TrackCursor(ref _outputStart);
                _active = new(++_nextCommand, command, "", null, false);
                _beforeAlternate = null;
                break;
            case EngineEvent.CommandEnd:
                _atPrompt = false;
                _engine.Clear(ref _input);
                FinishCommand(_status);
                break;
        }
    }

    // Offset of the first CSI ? Pm h that switches to the alternate screen (modes 47, 1047 or 1049), or -1.
    private static int AlternateScreenEntry(ReadOnlySpan<byte> bytes)
    {
        int offset = 0;
        while (bytes[offset..].IndexOf("\e[?"u8) is >= 0 and var found)
        {
            int start = offset + found, i = start + 3, mode = 0;
            bool entry = false;
            for (; i < bytes.Length && (char.IsAsciiDigit((char)bytes[i]) || bytes[i] == ';'); i++)
            {
                if (bytes[i] == ';')
                {
                    entry |= mode is 47 or 1047 or 1049;
                    mode = 0;
                }
                else
                    mode = Math.Min(mode * 10 + bytes[i] - '0', 100_000);
            }
            if (i < bytes.Length && bytes[i] == 'h' && (entry || mode is 47 or 1047 or 1049))
                return start;
            offset = start + 3;
        }
        return -1;
    }

    private TerminalCommand? CurrentCommand()
    {
        if (_active == null || !_outputStart.IsSet)
            return _active;
        if (_outputStart.Alternate != _engine.Alternate)
            return _beforeAlternate ?? _active;
        var output = UntilCursor(_outputStart, out bool truncated);
        return _active with { Output = output, Truncated = truncated };
    }

    private void FinishCommand(int? status)
    {
        if (CurrentCommand() is not { } command)
            return;
        _commands.Enqueue(command with { ExitCode = status });
        _retained += command.Command.Length + command.Output.Length;
        while (_retained > 1_000_000 || _commands.Count > 256)
        {
            var old = _commands.Dequeue();
            _retained -= old.Command.Length + old.Output.Length;
        }
        _active = _beforeAlternate = null;
        _engine.Clear(ref _outputStart);
        _dirty = true;
    }

    private string UntilCursor(in TerminalEngine.Pin start, out bool truncated)
    {
        const int limit = 65536;
        var grid = _engine.Grid;
        int row = grid.History + grid.Y, col = grid.X - 1 + grid.PendingWrap;
        if (col < 0)
        {
            row--;
            col = _size.Columns - 1;
        }
        var point = Locate(start);
        truncated = !point.HasValue;
        TerminalPoint from = point ?? new(0, 0);
        if (row < from.Row || (row == from.Row && col < from.Column))
            return "";

        // Start with a dense screenful of text. Extend sparse selections
        // backward until the rendered text itself fills the budget.
        int step = limit / _size.Columns;
        int oldest = row + 1;
        string value;
        do
        {
            oldest = Math.Max(from.Row, oldest - step);
            value = _engine.SelectText(oldest == from.Row ? from.Column : 0, oldest, col, row);
            step = Math.Min(step * 2, 1_000_000 / _size.Columns);
        } while (oldest > from.Row && value.Length <= limit);
        if (value.Length <= limit)
            return value;
        truncated = true;
        int first = value.Length - limit;
        return value[(char.IsLowSurrogate(value[first]) ? first + 1 : first)..];
    }
}
