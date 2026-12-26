using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Fuju.Terminal;

internal sealed partial class UnixPty : PtyBackend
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
            try { return Native.Available() == 1; }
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
        var size = new WindowSize(options.Columns, options.Rows, options.CellWidth, options.CellHeight);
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
                int error = Native.Start(path, args, variables, cwd, &size, out _master,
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
            Native.Close(_master, _wakeRead, _wakeWrite);
            Native.Reap(ProcessId);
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
            if (Native.Executable(path) != 0 && !Directory.Exists(path))
                return path;
        }
        throw new FileNotFoundException("Could not find an executable on PATH.", file);
    }

    private void WaitForExit()
    {
        int result = Native.Wait(ProcessId);
        lock (_sync)
        {
            if (result < 0)
                Exit.SetException(new Win32Exception(-result));
            else
            {
                Native.Reap(ProcessId);
                Exit.SetResult(result);
            }
        }
    }

    // A single poller sleeps when neither direction is waiting. The wake
    // pipe carries interest changes, never caller data or pinned buffers.
    private void Poll()
    {
        int ready = 0;
        while (true)
        {
            int interests;
            lock (_sync)
            {
                if (_stopping)
                    return;
                if (ready < 0)
                {
                    _pollError = new Win32Exception(-ready);
                    _reader?.TrySetException(_pollError);
                    _writer?.TrySetException(_pollError);
                    return;
                }
                if ((ready & 1) != 0)
                {
                    _reader?.TrySetResult();
                    _reader = null;
                }
                if ((ready & 2) != 0)
                {
                    _writer?.TrySetResult();
                    _writer = null;
                }
                interests = (_reader != null ? 1 : 0) | (_writer != null ? 2 : 0);
            }
            ready = Native.Poll(_master, _wakeRead, interests);
        }
    }

    private Task ReadyAsync(ref TaskCompletionSource? waiter, CancellationToken token)
    {
        lock (_sync)
        {
            if (_pollError != null)
                throw _pollError;
            if (waiter == null)
            {
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Native.Wake(_wakeWrite);
            }
            return waiter.Task.WaitAsync(token);
        }
    }

    internal override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count;
            unsafe
            {
                fixed (byte* data = buffer.Span)
                    count = Native.Transfer(_master, data, buffer.Length, 0);
            }
            if (count >= 0)
                return count;
            if (count != -1)
                throw new IOException("PTY read failed.", new Win32Exception(-count - 1));
            await ReadyAsync(ref _reader, token).ConfigureAwait(false);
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
            unsafe
            {
                fixed (byte* data = buffer.Span)
                    count = Native.Transfer(_master, data, buffer.Length, 1);
            }
            if (count > 0)
                buffer = buffer[count..];
            else if (count == -1)
                await ReadyAsync(ref _writer, token).ConfigureAwait(false);
            else
                throw new IOException("PTY write failed.", count == 0 ? null : new Win32Exception(-count - 1));
        }
    }

    internal override unsafe void Resize(int cols, int rows, int cellWidth, int cellHeight)
    {
        var size = new WindowSize(cols, rows, cellWidth, cellHeight);
        int error = Native.Resize(_master, &size);
        if (error != 0)
            throw new Win32Exception(error);
    }

    private void Stop()
    {
        lock (_sync)
        {
            _stopping = true;
            if (!ExitCode.IsCompleted)
                Native.Stop(ProcessId);
            Native.Wake(_wakeWrite);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        Stop();
        await _poll.ConfigureAwait(false);
        Native.Close(_master, _wakeRead, _wakeWrite);
        await ExitCode.ConfigureAwait(false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct WindowSize(int cols, int rows, int width, int height)
    {
        private readonly ushort _rows = (ushort)rows;
        private readonly ushort _cols = (ushort)cols;
        private readonly ushort _width = (ushort)Math.Min(ushort.MaxValue, (long)cols * width);
        private readonly ushort _height = (ushort)Math.Min(ushort.MaxValue, (long)rows * height);
    }

    private static unsafe partial class Native
    {
        private const string Module = "fuju_terminal";

        [LibraryImport(Module, EntryPoint = "pty_available")]
        internal static partial int Available();
        [LibraryImport(Module, EntryPoint = "pty_executable", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int Executable(string path);
        [LibraryImport(Module, EntryPoint = "pty_start", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int Start(string path, nint* args, nint* env, string cwd, WindowSize* size,
            out int master, out int wakeRead, out int wakeWrite, out int pid);
        [LibraryImport(Module, EntryPoint = "pty_resize")]
        internal static partial int Resize(int fd, WindowSize* size);
        [LibraryImport(Module, EntryPoint = "pty_transfer")]
        internal static partial int Transfer(int fd, byte* data, int count, int writing);
        [LibraryImport(Module, EntryPoint = "pty_poll")]
        internal static partial int Poll(int fd, int wake, int interests);
        [LibraryImport(Module, EntryPoint = "pty_wake")]
        internal static partial void Wake(int fd);
        [LibraryImport(Module, EntryPoint = "pty_wait")]
        internal static partial int Wait(int pid);
        [LibraryImport(Module, EntryPoint = "pty_reap")]
        internal static partial void Reap(int pid);
        [LibraryImport(Module, EntryPoint = "pty_stop")]
        internal static partial void Stop(int pid);
        [LibraryImport(Module, EntryPoint = "pty_close")]
        internal static partial void Close(int fd, int wakeRead, int wakeWrite);
    }
}
