using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Fuju.Terminal;

[SupportedOSPlatform("windows")]
internal sealed class WindowsPty : PtyBackend
{
    private readonly NamedPipeServerStream _input, _output;
    private readonly Lock _sync = new();
    private readonly Task _wait;
    private readonly nint _process;
    private nint _console;

    internal static unsafe bool IsAvailable => Kernel.CreateConsole != null
        && Kernel.ResizeConsole != null && Kernel.CloseConsole != null;

    internal unsafe WindowsPty(string file, string[] args, Dictionary<string, string> env, string cwd,
        LocalPtyOptions options)
    {
        _input = CreatePipe(PipeDirection.Out, out var reader);
        using (reader)
        {
            try
            {
                _output = CreatePipe(PipeDirection.In, out var writer);
                using (writer)
                {
                    nint console;
                    int hr = Kernel.CreateConsole(Size(options.Columns, options.Rows),
                        reader.SafePipeHandle.DangerousGetHandle(), writer.SafePipeHandle.DangerousGetHandle(), 0, &console);
                    Marshal.ThrowExceptionForHR(hr);
                    _console = console;
                }
                var child = StartProcess(file, args, env, cwd);
                _process = child.Process;
                ProcessId = child.Id;
                Kernel.CloseHandle(child.Thread);
                _wait = Task.Factory.StartNew(WaitForExit, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch
            {
                _input.Dispose();
                _output?.Dispose();
                if (_console != 0)
                    Kernel.CloseConsole(_console);
                if (_process != 0)
                    Kernel.CloseHandle(_process);
                throw;
            }
        }
    }

    // ConPTY needs synchronous handles. Only the host ends use overlapped
    // I/O so a cancellation never needs to close a pipe or interrupt a thread.
    private static NamedPipeServerStream CreatePipe(PipeDirection direction, out NamedPipeClientStream client)
    {
        string name = Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, direction, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        try
        {
            client = new NamedPipeClientStream(".", name,
                direction == PipeDirection.In ? PipeDirection.Out : PipeDirection.In);
            try
            {
                client.Connect(5000);
                server.WaitForConnection();
                return server;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    private unsafe ProcessInfo StartProcess(string file, string[] args, Dictionary<string, string> env, string cwd)
    {
        var command = new StringBuilder();
        Quote(command, file);
        foreach (string arg in args)
        {
            command.Append(' ');
            Quote(command, arg);
        }

        var variables = new StringBuilder();
        var keys = new List<string>(env.Keys);
        keys.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (string key in keys)
            variables.Append(key).Append('=').Append(env[key]).Append('\0');
        variables.Append('\0');

        nuint bytes = 0;
        Kernel.InitializeList(null, 1, 0, &bytes);
        if (bytes == 0)
            throw new Win32Exception(Marshal.GetLastSystemError());
        void* list = NativeMemory.Alloc(bytes);
        bool initialized = false;
        try
        {
            if (Kernel.InitializeList(list, 1, 0, &bytes) == 0)
                throw new Win32Exception(Marshal.GetLastSystemError());
            initialized = true;
            const int pseudoConsoleAttribute = 0x20016;
            if (Kernel.UpdateAttribute(list, 0, pseudoConsoleAttribute, _console, (nuint)sizeof(nint), null, null) == 0)
                throw new Win32Exception(Marshal.GetLastSystemError());

            // Explicit null handles keep the child on ConPTY even when the host's streams are redirected.
            const uint startfUseStdHandles = 0x100;
            var startup = new StartupInfoEx { Size = sizeof(StartupInfoEx), Flags = startfUseStdHandles, Attributes = list };
            ProcessInfo process;
            const uint extendedStartupInfo = 0x80000, unicodeEnvironment = 0x400;
            fixed (char* cmd = (command.ToString() + "\0").ToCharArray(), block = variables.ToString(), dir = cwd)
            {
                if (Kernel.CreateProcess(null, cmd, null, null, 0, extendedStartupInfo | unicodeEnvironment,
                    block, dir, &startup, &process) == 0)
                    throw new Win32Exception(Marshal.GetLastSystemError());
            }
            return process;
        }
        finally
        {
            if (initialized)
                Kernel.DeleteList(list);
            NativeMemory.Free(list);
        }
    }

    private static void Quote(StringBuilder text, string arg)
    {
        if (arg.Length != 0 && !arg.AsSpan().ContainsAny(" \t\r\n\""))
        {
            text.Append(arg);
            return;
        }
        text.Append('"');
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            text.Append('\\', c == '"' ? 2 * slashes + 1 : slashes);
            slashes = 0;
            text.Append(c);
        }
        text.Append('\\', 2 * slashes).Append('"');
    }

    private unsafe void WaitForExit()
    {
        int code;
        if (Kernel.Wait(_process, uint.MaxValue) != 0 || Kernel.GetExitCode(_process, &code) == 0)
            Exit.TrySetException(new Win32Exception(Marshal.GetLastSystemError()));
        else
            Exit.TrySetResult(code);

        nint console;
        lock (_sync)
        {
            console = _console;
            _console = 0;
        }
        // Older systems block in ClosePseudoConsole until output is drained.
        // Leave the reader free to consume final output through EOF.
        Kernel.CloseConsole(console);
    }

    private static uint Size(int cols, int rows) => (uint)(cols | (rows << 16));

    internal override unsafe void Resize(int cols, int rows, int cellWidth, int cellHeight)
    {
        lock (_sync)
        {
            if (_console != 0)
                Marshal.ThrowExceptionForHR(Kernel.ResizeConsole(_console, Size(cols, rows)));
        }
    }

    internal override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        => _output.ReadAsync(buffer, token);

    internal override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        => _input.WriteAsync(buffer, token);

    public override async ValueTask DisposeAsync()
    {
        _input.Dispose();
        _output.Dispose();
        unsafe
        {
            if (!ExitCode.IsCompleted)
                Kernel.Terminate(_process, 1);
        }
        await _wait.ConfigureAwait(false);
        unsafe { Kernel.CloseHandle(_process); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct StartupInfoEx
    {
        internal int Size;
        private nint _reserved, _desktop, _title;
        private uint _x, _y, _width, _height, _cols, _rows, _fill;
        internal uint Flags;
        private ushort _show, _reservedBytes;
        private nint _reservedData, _input, _output, _error;
        internal void* Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal nint Process, Thread;
        internal int Id, ThreadId;
    }

    private static unsafe class Kernel
    {
        private static readonly nint Library = NativeLibrary.Load("kernel32.dll");

        private static nint Get(string name) => NativeLibrary.TryGetExport(Library, name, out nint p) ? p : 0;

        internal static readonly delegate* unmanaged[Stdcall]<uint, nint, nint, uint, nint*, int> CreateConsole =
            (delegate* unmanaged[Stdcall]<uint, nint, nint, uint, nint*, int>)Get("CreatePseudoConsole");
        internal static readonly delegate* unmanaged[Stdcall]<nint, uint, int> ResizeConsole =
            (delegate* unmanaged[Stdcall]<nint, uint, int>)Get("ResizePseudoConsole");
        internal static readonly delegate* unmanaged[Stdcall]<nint, void> CloseConsole =
            (delegate* unmanaged[Stdcall]<nint, void>)Get("ClosePseudoConsole");
        internal static readonly delegate* unmanaged[Stdcall]<void*, int, int, nuint*, int> InitializeList =
            (delegate* unmanaged[Stdcall]<void*, int, int, nuint*, int>)Get("InitializeProcThreadAttributeList");
        internal static readonly delegate* unmanaged[Stdcall]<void*, int, nuint, nint, nuint, void*, void*, int> UpdateAttribute =
            (delegate* unmanaged[Stdcall]<void*, int, nuint, nint, nuint, void*, void*, int>)Get("UpdateProcThreadAttribute");
        internal static readonly delegate* unmanaged[Stdcall]<void*, void> DeleteList =
            (delegate* unmanaged[Stdcall]<void*, void>)Get("DeleteProcThreadAttributeList");
        internal static readonly delegate* unmanaged[Stdcall]<char*, char*, void*, void*, int, uint, char*, char*, StartupInfoEx*, ProcessInfo*, int> CreateProcess =
            (delegate* unmanaged[Stdcall]<char*, char*, void*, void*, int, uint, char*, char*, StartupInfoEx*, ProcessInfo*, int>)Get("CreateProcessW");
        internal static readonly delegate* unmanaged[Stdcall]<nint, uint, uint> Wait =
            (delegate* unmanaged[Stdcall]<nint, uint, uint>)Get("WaitForSingleObject");
        internal static readonly delegate* unmanaged[Stdcall]<nint, int*, int> GetExitCode =
            (delegate* unmanaged[Stdcall]<nint, int*, int>)Get("GetExitCodeProcess");
        internal static readonly delegate* unmanaged[Stdcall]<nint, int, int> Terminate =
            (delegate* unmanaged[Stdcall]<nint, int, int>)Get("TerminateProcess");
        internal static readonly delegate* unmanaged[Stdcall]<nint, int> CloseHandle =
            (delegate* unmanaged[Stdcall]<nint, int>)Get("CloseHandle");
    }
}
