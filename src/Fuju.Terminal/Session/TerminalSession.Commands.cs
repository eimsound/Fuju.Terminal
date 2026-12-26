namespace Fuju.Terminal;

public sealed partial class TerminalSession
{
    private ShellIntegrationConfidence _confidence;
    private readonly Queue<TerminalCommand> _commands = new();
    private int _retained;
    private TerminalCommand? _active;
    private long _nextCommand, _promptCount;
    private bool _atPrompt;
    private TaskCompletionSource<long>? _nextPrompt;
    private EngineEvent? _marker;
    private string _argument = "";
    private int? _status;
    private Anchor? _input, _outputStart;

    /// <summary>Level of evidence for shell integration.</summary>
    public ShellIntegrationConfidence IntegrationConfidence => Observe(ref _confidence);
    /// <summary>Number of primary prompts reported by OSC 133.</summary>
    public long PromptCount => Observe(ref _promptCount);
    /// <summary>True between a primary prompt or input marker and the start of output.</summary>
    public bool IsAtPrompt => Observe(ref _atPrompt);
    /// <summary>Command currently producing output.</summary>
    public TerminalCommand? ActiveCommand => Observe(ref _active);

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

    // A callback cannot query the engine. Stop at possible OSC terminators
    // so the cursor belongs to the marker, even for several commands per read.
    private void Feed(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;
        SetUnread(!_focused);
        while (!bytes.IsEmpty)
        {
            int i = bytes.IndexOfAny((byte)7, (byte)'\\');
            int length = i < 0 ? bytes.Length : i + 1;
            WriteWithAnchors(bytes[..length]);
            bytes = bytes[length..];
            if (_marker is { } kind)
            {
                _marker = null;
                HandleMarker(kind);
            }
        }
        if (_active != null)
            RefreshCommand();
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
                if (kind == EngineEvent.PromptStart || !_atPrompt)
                {
                    _promptCount++;
                    _nextPrompt?.TrySetResult(_promptCount);
                    _nextPrompt = null;
                }
                _atPrompt = true;
                _input = kind == EngineEvent.InputStart ? CursorAnchor() : null;
                break;
            case EngineEvent.OutputStart:
                FinishCommand(null);
                _atPrompt = false;
                string command = _argument;
                if (command.Length == 0 && _input != null)
                    command = UntilCursor(_input, out _).TrimEnd();
                _input = null;
                _outputStart = CursorAnchor();
                _active = new(++_nextCommand, command, "", null, false);
                break;
            case EngineEvent.CommandEnd:
                _atPrompt = false;
                _input = null;
                FinishCommand(_status);
                break;
        }
    }

    private void RefreshCommand()
    {
        if (_active == null || _outputStart == null || _outputStart.Alternate != Inspect(0).Alternate)
            return;
        var output = UntilCursor(_outputStart, out bool truncated);
        _active = _active with { Output = output, Truncated = truncated || _active.Truncated };
        _dirty = true;
    }

    private void FinishCommand(int? status)
    {
        if (_active == null)
            return;
        RefreshCommand();
        _commands.Enqueue(_active with { ExitCode = status });
        _retained += _active.Command.Length + _active.Output.Length;
        while (_retained > 1_000_000 || _commands.Count > 256)
        {
            var old = _commands.Dequeue();
            _retained -= old.Command.Length + old.Output.Length;
        }
        _active = null;
        _outputStart = null;
        _dirty = true;
    }

    private Anchor CursorAnchor()
    {
        var frame = Inspect(0);
        return new(frame, new(frame.Cursor.X, frame.History + frame.Cursor.Y));
    }

    private string UntilCursor(Anchor start, out bool truncated)
    {
        const int limit = 65536;
        var frame = Inspect(0);
        int row = frame.History + frame.Cursor.Y, col = frame.Cursor.X - 1;
        // In pending-wrap state the terminal holds the cursor on the
        // occupied final cell until the following printable character.
        if (frame.Cursor.X == _size.Columns - 1)
        {
            ref readonly var last = ref frame.Rows[frame.Cursor.Y].Cells[^1];
            if (last.Scalar != 0 || last.Width == EngineWidth.SpacerTail)
                col++;
        }
        if (col < 0)
        {
            row--;
            col = _size.Columns - 1;
        }
        truncated = !Locate(start, frame.History);
        TerminalPoint from = truncated ? new(0, 0) : start.Point;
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
