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
internal sealed partial class WindowsPty : PtyBackend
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
                if (_process != 0)
                {
                    Kernel.TerminateProcess(_process, 1);
                    Kernel.CloseHandle(_process);
                }
                if (_console != 0)
                    Kernel.CloseConsole(_console);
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
        Kernel.InitializeProcThreadAttributeList(null, 1, 0, &bytes);
        if (bytes == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        void* list = NativeMemory.Alloc(bytes);
        bool initialized = false;
        try
        {
            if (Kernel.InitializeProcThreadAttributeList(list, 1, 0, &bytes) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            initialized = true;
            const int pseudoConsoleAttribute = 0x20016;
            if (Kernel.UpdateProcThreadAttribute(list, 0, pseudoConsoleAttribute, _console, (nuint)sizeof(nint), null, null) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            // Explicit null handles keep the child on ConPTY even when the host's streams are redirected.
            const uint startfUseStdHandles = 0x100;
            var startup = new StartupInfoEx { Size = sizeof(StartupInfoEx), Flags = startfUseStdHandles, Attributes = list };
            ProcessInfo process;
            const uint extendedStartupInfo = 0x80000, unicodeEnvironment = 0x400;
            fixed (char* cmd = (command.ToString() + "\0").ToCharArray(), block = variables.ToString(), dir = cwd)
            {
                if (Kernel.CreateProcessW(null, cmd, null, null, 0, extendedStartupInfo | unicodeEnvironment,
                    block, dir, &startup, &process) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            return process;
        }
        finally
        {
            if (initialized)
                Kernel.DeleteProcThreadAttributeList(list);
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
        if (Kernel.WaitForSingleObject(_process, uint.MaxValue) != 0 || Kernel.GetExitCodeProcess(_process, &code) == 0)
            Exit.TrySetException(new Win32Exception(Marshal.GetLastPInvokeError()));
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
        if (!ExitCode.IsCompleted)
            Kernel.TerminateProcess(_process, 1);
        await _wait.ConfigureAwait(false);
        Kernel.CloseHandle(_process);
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

    private static unsafe partial class Kernel
    {
        private static readonly nint Library = NativeLibrary.Load("kernel32.dll",
            typeof(WindowsPty).Assembly, DllImportSearchPath.System32);

        private static nint Get(string name) => NativeLibrary.TryGetExport(Library, name, out nint p) ? p : 0;

        internal static readonly delegate* unmanaged[Stdcall]<uint, nint, nint, uint, nint*, int> CreateConsole =
            (delegate* unmanaged[Stdcall]<uint, nint, nint, uint, nint*, int>)Get("CreatePseudoConsole");
        internal static readonly delegate* unmanaged[Stdcall]<nint, uint, int> ResizeConsole =
            (delegate* unmanaged[Stdcall]<nint, uint, int>)Get("ResizePseudoConsole");
        internal static readonly delegate* unmanaged[Stdcall]<nint, void> CloseConsole =
            (delegate* unmanaged[Stdcall]<nint, void>)Get("ClosePseudoConsole");

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial int InitializeProcThreadAttributeList(void* list, uint count, uint flags, nuint* size);

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial int UpdateProcThreadAttribute(void* list, uint flags, nuint attribute, nint value,
            nuint size, void* previousValue, nuint* returnSize);

        [LibraryImport("kernel32")]
        internal static partial void DeleteProcThreadAttributeList(void* list);

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial int CreateProcessW(char* application, char* command, void* processAttributes,
            void* threadAttributes, int inheritHandles, uint flags, char* environment, char* directory,
            StartupInfoEx* startup, ProcessInfo* process);

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial uint WaitForSingleObject(nint handle, uint milliseconds);

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial int GetExitCodeProcess(nint process, int* code);

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial int TerminateProcess(nint process, uint code);

        [LibraryImport("kernel32", SetLastError = true)]
        internal static partial int CloseHandle(nint handle);
    }
}
