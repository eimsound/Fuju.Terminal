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
    private bool _resetPins, _inputWrapped, _outputWrapped;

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
            if (after < 0 || after > _promptCount)
                throw new ArgumentOutOfRangeException(nameof(after));
            if (after.HasValue ? after < _promptCount : _atPrompt)
                return Task.FromResult(_promptCount);
            if (_drained)
                return Task.FromException<long>(new EndOfStreamException());
            _nextPrompt ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextPrompt.Task.WaitAsync(cancellationToken);
        }
    }

    private void Feed(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;
        SetUnread(!_focused);
        WriteVt(bytes);
        if (_active != null)
            _dirty = true;
        CheckHold();
        Invalidate();
    }

    // A callback cannot query the engine. Stop at parser-reported OSC boundaries
    // so the cursor belongs to the marker, even for several commands per read.
    private void WriteVt(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            _replyingToClipboard = false;
            // The main screen cursor is unavailable once the alternate screen is active,
            // so record the command output just before a full-screen program takes over.
            int write = bytes.Length;
            if (_active != null && _outputStart.IsSet && !_outputStart.Alternate)
            {
                write = AlternateScreenEntry(bytes);
                if (write == 0)
                {
                    if (!_engine.Alternate)
                        _beforeAlternate = CurrentCommand();
                    _sequence = Sequence.None;
                    write = 1;
                }
            }
            int consumed = _engine.WriteUntilBoundary(bytes[..write]);
            if (consumed < write)
                _sequence = Sequence.None; // The engine stopped at an earlier OSC terminator.
            bytes = bytes[consumed..];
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
                _sequence = Sequence.None;
                _mode = 0;
                _alternateMode = false;
                _resetPins = false;
            }
            if (_marker is { } kind)
            {
                _marker = null;
                HandleMarker(kind);
            }
        }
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
                    _inputWrapped = TrackCursor(ref _input);
                else
                    _engine.Clear(ref _input);
                break;
            case EngineEvent.OutputStart:
                FinishCommand(null);
                _atPrompt = false;
                string command = _argument;
                if (command.Length == 0 && _input.IsSet)
                    command = UntilCursor(_input, _inputWrapped, out _).TrimEnd();
                _engine.Clear(ref _input);
                _outputWrapped = TrackCursor(ref _outputStart);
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

    private enum Sequence { None, Escape, Csi, PrivateMode }
    private Sequence _sequence;
    private int _mode;
    private bool _alternateMode;

    // Stop before the final 'h'. The engine can consume an incomplete CSI while
    // the main screen cursor is still available, even across multiple reads.
    private int AlternateScreenEntry(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (_sequence == Sequence.None)
            {
                int escape = bytes[i..].IndexOf((byte)'\e');
                if (escape < 0)
                    break;
                i += escape;
            }
            byte b = bytes[i];
            if (b == '\e')
                _sequence = Sequence.Escape;
            else if (_sequence == Sequence.Escape && b == '[')
                _sequence = Sequence.Csi;
            else if (_sequence == Sequence.Csi && b == '?')
            {
                _sequence = Sequence.PrivateMode;
                _mode = 0;
                _alternateMode = false;
            }
            else if (_sequence == Sequence.PrivateMode && char.IsAsciiDigit((char)b))
                _mode = Math.Min(_mode * 10 + b - '0', 100_000);
            else if (_sequence == Sequence.PrivateMode && b == ';')
            {
                _alternateMode |= _mode is 47 or 1047 or 1049;
                _mode = 0;
            }
            else if (_sequence == Sequence.PrivateMode && b == 'h' && (_alternateMode || _mode is 47 or 1047 or 1049))
                return i;
            else
                _sequence = Sequence.None;
        }
        return bytes.Length;
    }

    private TerminalCommand? CurrentCommand()
    {
        if (_active == null || !_outputStart.IsSet)
            return _active;
        if (_outputStart.Alternate != _engine.Alternate)
            return _beforeAlternate ?? _active;
        var output = UntilCursor(_outputStart, _outputWrapped, out bool truncated);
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

    private string UntilCursor(in TerminalEngine.Pin start, bool pendingWrap, out bool truncated)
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
        if (pendingWrap && point.HasValue)
            from = from.Column + 1 < _size.Columns ? new(from.Column + 1, from.Row) : new(0, from.Row + 1);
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
