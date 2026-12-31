using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Fuju.Terminal;

internal sealed class UnixPty : PtyBackend
{
    private readonly int _master, _wakeRead, _wakeWrite;
    private readonly Lock _sync = new();
    private TaskCompletionSource? _reader, _writer;
    private Exception? _pollError;
    private readonly Task _poll;
    private bool _stopping;

    internal static bool IsAvailable
    {
        get
        {
            try { return EngineNative.PtyAvailable() == 1; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
        }
    }

    internal unsafe UnixPty(string file, string[] arguments, Dictionary<string, string> env,
        string cwd, LocalPtyOptions options)
    {
        string path = Resolve(file, cwd, env);
        var size = Dimensions(options.Columns, options.Rows, options.CellWidth, options.CellHeight);
        var argv = new nint[arguments.Length + 2];
        var envp = new nint[env.Count + 1];
        try
        {
            argv[0] = Marshal.StringToCoTaskMemUTF8(file);
            for (int i = 0; i < arguments.Length; i++)
                argv[i + 1] = Marshal.StringToCoTaskMemUTF8(arguments[i]);
            int index = 0;
            foreach (var (key, value) in env)
                envp[index++] = Marshal.StringToCoTaskMemUTF8(key + "=" + value);
            fixed (nint* args = argv, variables = envp)
            {
                int error = EngineNative.PtyStart(path, args, variables, cwd, &size, out _master,
                    out _wakeRead, out _wakeWrite, out int pid);
                if (error != 0)
                    throw new Win32Exception(error, $"Could not start '{file}' in '{cwd}': {new Win32Exception(error).Message}");
                ProcessId = pid;
            }
        }
        finally
        {
            foreach (nint item in argv)
                Marshal.FreeCoTaskMem(item);
            foreach (nint item in envp)
                Marshal.FreeCoTaskMem(item);
        }

        try
        {
            _poll = Task.Factory.StartNew(Poll, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            new Thread(WaitForExit) { IsBackground = true }.Start();
        }
        catch
        {
            Stop();
            _poll?.GetAwaiter().GetResult();
            EngineNative.PtyClose(_master, _wakeRead, _wakeWrite);
            EngineNative.PtyReap(ProcessId);
            throw;
        }
    }

    private static string Resolve(string file, string cwd, Dictionary<string, string> env)
    {
        if (file.Contains('/'))
            return file;
        foreach (string dir in (env.GetValueOrDefault("PATH") ?? "/usr/bin:/bin").Split(':'))
        {
            string path = Path.Combine(cwd, dir, file);
            if (EngineNative.PtyExecutable(path) != 0 && !Directory.Exists(path))
                return path;
        }
        throw new FileNotFoundException("Could not find an executable on PATH.", file);
    }

    private void WaitForExit()
    {
        var status = EngineNative.PtyWait(ProcessId, out int result);
        lock (_sync)
        {
            if (status == PtyStatus.Error)
                Exit.SetException(new Win32Exception(result));
            else
            {
                EngineNative.PtyReap(ProcessId);
                Exit.SetResult(result);
            }
            if (_writer != null)
            {
                _writer.TrySetResult();
                _writer = null;
                EngineNative.PtyWake(_wakeWrite);
            }
        }
    }

    // A single poller sleeps when neither direction is waiting. The wake
    // pipe carries interest changes, never caller data or pinned buffers.
    private void Poll()
    {
        var status = PtyStatus.Complete;
        int ready = 0;
        while (true)
        {
            int interests;
            lock (_sync)
            {
                if (_stopping)
                    return;
                if (status == PtyStatus.Error)
                {
                    _pollError = new Win32Exception(ready);
                    _reader?.TrySetException(_pollError);
                    _writer?.TrySetException(_pollError);
                    _reader = _writer = null;
                    return;
                }
                if ((ready & (int)PtyReady.Read) != 0)
                {
                    _reader?.TrySetResult();
                    _reader = null;
                }
                if ((ready & (int)PtyReady.Write) != 0)
                {
                    _writer?.TrySetResult();
                    _writer = null;
                }
                interests = (_reader != null ? (int)PtyReady.Read : 0) | (_writer != null ? (int)PtyReady.Write : 0);
            }
            status = EngineNative.PtyPoll(_master, _wakeRead, interests, out ready);
        }
    }

    private async Task ReadyAsync(PtyReady direction, CancellationToken token)
    {
        TaskCompletionSource pending;
        lock (_sync)
        {
            if (_pollError != null)
                throw _pollError;
            if (direction == PtyReady.Write && ExitCode.IsCompleted)
                return;
            ref var waiter = ref (direction == PtyReady.Read ? ref _reader : ref _writer);
            pending = waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EngineNative.PtyWake(_wakeWrite);
        }

        // Complete the waiter itself so cancellation and poll errors cannot both win.
        using var registration = token.UnsafeRegister(static (state, cancellation) =>
            ((TaskCompletionSource)state!).TrySetCanceled(cancellation), pending);
        try
        {
            await pending.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                ref var waiter = ref (direction == PtyReady.Read ? ref _reader : ref _writer);
                if (waiter == pending)
                {
                    waiter = null;
                    EngineNative.PtyWake(_wakeWrite);
                }
            }
            throw;
        }
    }

    internal override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count;
            PtyTransfer result;
            unsafe
            {
                fixed (byte* data = buffer.Span)
                    result = EngineNative.PtyTransfer(_master, data, buffer.Length, 0, out count);
            }
            if (result == PtyTransfer.Complete)
                return count;
            if (result == PtyTransfer.Error)
                throw new IOException("PTY read failed.", new Win32Exception(count));
            await ReadyAsync(PtyReady.Read, token).ConfigureAwait(false);
        }
    }

    internal override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (ExitCode.IsCompleted)
                throw new IOException("The child process has exited.");
            int count;
            PtyTransfer result;
            unsafe
            {
                fixed (byte* data = buffer.Span)
                    result = EngineNative.PtyTransfer(_master, data, buffer.Length, 1, out count);
            }
            if (result == PtyTransfer.Complete && count > 0)
                buffer = buffer[count..];
            else if (result == PtyTransfer.Retry)
                await ReadyAsync(PtyReady.Write, token).ConfigureAwait(false);
            else
                throw new IOException("PTY write failed.", count == 0 ? null : new Win32Exception(count));
        }
    }

    internal override unsafe void Resize(int cols, int rows, int cellWidth, int cellHeight)
    {
        var size = Dimensions(cols, rows, cellWidth, cellHeight);
        int error = EngineNative.PtyResize(_master, &size);
        if (error != 0)
            throw new Win32Exception(error);
    }

    private void Stop()
    {
        lock (_sync)
        {
            _stopping = true;
            if (!ExitCode.IsCompleted)
                EngineNative.PtyStop(ProcessId, 1);
            EngineNative.PtyWake(_wakeWrite);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (!ExitCode.IsCompleted)
                EngineNative.PtyStop(ProcessId, 0);
        }
        // Ours: let an interactive shell flush history and notify its jobs,
        // but bound shutdown even if a foreground program ignores SIGHUP.
        if (!ExitCode.IsCompleted)
        {
            using var grace = new CancellationTokenSource(250);
            var drain = Task.Run(() => DrainAsync(grace.Token));
            await ((Task)ExitCode).WaitAsync(grace.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await grace.CancelAsync().ConfigureAwait(false);
            await drain.ConfigureAwait(false);
        }
        Stop();
        await _poll.ConfigureAwait(false);
        EngineNative.PtyClose(_master, _wakeRead, _wakeWrite);
    }

    // A child blocks when it writes more than the terminal holds. On macOS it cannot even
    // exit, or be killed, until its last output is read or the master closes.
    private async Task DrainAsync(CancellationToken token)
    {
        byte[] buffer = new byte[4096];
        try
        {
            while (await ReadAsync(buffer, token).ConfigureAwait(false) != 0) { }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or Win32Exception) { }
    }

    private static PtySize Dimensions(int cols, int rows, int width, int height) => new()
    {
        Columns = (ushort)cols,
        Rows = (ushort)rows,
        PixelWidth = (ushort)Math.Min(ushort.MaxValue, (long)cols * width),
        PixelHeight = (ushort)Math.Min(ushort.MaxValue, (long)rows * height)
    };
}
