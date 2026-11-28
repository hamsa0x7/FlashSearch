using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlashSearch.Core.Plugins;

namespace FlashSearch.App;

internal sealed class PluginWorkerClient
{
    private const int MaximumResponseCharacters = 2_097_152;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobLimitProcessMemory = 0x00000100;
    private const uint JobLimitKillOnClose = 0x00002000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? _workerExecutable;

    internal PluginWorkerClient(string? workerExecutable = null)
    {
        _workerExecutable = workerExecutable;
    }

    public async Task<string?> RunAsync(
        PluginWorkerRequest request,
        IProgress<PluginWorkerMessage>? progress = null,
        CancellationToken cancellationToken = default,
        Action? onConnected = null)
    {
        PluginWorkerServer.ValidateRequest(request);
        var requestJson = JsonSerializer.Serialize(request, JsonOptions);
        if (requestJson.Length > PluginWorkerServer.MaximumRequestCharacters)
        {
            throw new InvalidDataException("Action request exceeds the worker message size limit.");
        }

        var pipeName = $"FlashSearch.PluginWorker.{Environment.ProcessId}.{Guid.NewGuid():N}";
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            64 * 1024, 64 * 1024);
        using var process = StartWorker(pipeName);
        using var job = WorkerJob.TryAssign(process);
        using var registration = cancellationToken.Register(() =>
        {
            try { job?.Terminate(); }
            catch (ObjectDisposedException ex) { System.Diagnostics.Trace.TraceWarning($"WorkerJob already disposed: {ex.Message}"); }
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException ex) { System.Diagnostics.Trace.TraceWarning($"Process already exited: {ex.Message}"); }
            catch (System.ComponentModel.Win32Exception ex) { System.Diagnostics.Trace.TraceWarning($"Process termination error: {ex.Message}"); }
        });

        try
        {
            using (var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectionTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var connection = pipe.WaitForConnectionAsync(connectionTimeout.Token);
                var processExit = process.WaitForExitAsync(connectionTimeout.Token);
                var completed = await Task.WhenAny(connection, processExit).ConfigureAwait(false);
                if (completed == processExit && processExit.IsCompletedSuccessfully && !pipe.IsConnected)
                {
                    await connectionTimeout.CancelAsync().ConfigureAwait(false);
                    try { await connection.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (connectionTimeout.IsCancellationRequested) { }
                    string diagnostic = _workerExecutable is not null
                        ? (await process.StandardError.ReadLineAsync().ConfigureAwait(false)) ?? string.Empty
                        : string.Empty;
                    throw new InvalidOperationException($"The action worker exited before connecting (exit code {process.ExitCode}). {diagnostic}".TrimEnd());
                }

                try { await connection.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("The action worker did not connect within five seconds.");
                }
                finally { await connectionTimeout.CancelAsync().ConfigureAwait(false); }
            }
            onConnected?.Invoke();
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var boundedReader = new BoundedLineReader(reader);
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(requestJson.AsMemory(), cancellationToken).ConfigureAwait(false);
            string? pluginOutput = null;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var messageJson = await boundedReader.ReadLineAsync(MaximumResponseCharacters, cancellationToken).ConfigureAwait(false);
                if (messageJson is null)
                {
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    throw new InvalidOperationException($"The action worker exited without a result (exit code {process.ExitCode}).");
                }

                var message = JsonSerializer.Deserialize<PluginWorkerMessage>(messageJson, JsonOptions)
                    ?? throw new InvalidDataException("The action worker returned an invalid message.");
                progress?.Report(message);
                switch (message.Type)
                {
                    case "progress":
                        continue;
                    case "output":
                        if (pluginOutput is not null || message.Message is null ||
                            message.Message.Length > WasmPluginRuntime.MaximumOutputCharacters)
                        {
                            throw new InvalidDataException("The action worker returned an invalid or oversized plugin output.");
                        }
                        pluginOutput = message.Message;
                        continue;
                    case "completed":
                        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                        if (process.ExitCode != 0)
                        {
                            throw new InvalidOperationException($"The action worker returned exit code {process.ExitCode}.");
                        }
                        return pluginOutput;
                    case "canceled":
                        throw new OperationCanceledException(cancellationToken);
                    case "failed":
                        throw new PluginWorkerException(message.Message ?? "The action worker failed.");
                    default:
                        throw new InvalidDataException($"Unknown action worker message '{message.Type}'.");
                }
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException ex) { System.Diagnostics.Trace.TraceWarning($"Process already exited on cleanup: {ex.Message}"); }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private sealed class BoundedLineReader(TextReader reader)
    {
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _length;

        public async Task<string?> ReadLineAsync(int maximumCharacters, CancellationToken cancellationToken)
        {
            var builder = new System.Text.StringBuilder(Math.Min(maximumCharacters, 4096));
            while (true)
            {
                if (_offset == _length)
                {
                    _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    _offset = 0;
                    if (_length == 0)
                    {
                        return builder.Length == 0 ? null : builder.ToString();
                    }
                }

                var newlineIndex = Array.IndexOf(_buffer, '\n', _offset, _length - _offset);
                var charactersToAppend = newlineIndex >= 0 ? newlineIndex - _offset : _length - _offset;
                if (builder.Length + charactersToAppend > maximumCharacters)
                {
                    throw new InvalidDataException("The action worker exceeded the maximum response message size.");
                }

                builder.Append(_buffer, _offset, charactersToAppend);
                _offset += charactersToAppend;
                if (newlineIndex >= 0)
                {
                    _offset++;
                    if (builder.Length > 0 && builder[^1] == '\r') builder.Length--;
                    return builder.ToString();
                }
            }
        }
    }

    private Process StartWorker(string pipeName)
    {
        var executablePath = _workerExecutable ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not locate the FlashSearch executable for the action worker.");
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = _workerExecutable is not null,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("--plugin-worker");
        startInfo.ArgumentList.Add(pipeName);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the action worker process.");
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Process priority is a best-effort scheduling hint; the Job Object memory limit remains mandatory.
        }

        return process;
    }

    private sealed class WorkerJob : IDisposable
    {
        private IntPtr _handle;

        private WorkerJob(IntPtr handle) => _handle = handle;

        public static WorkerJob TryAssign(Process process)
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not create the action worker Job Object.");
            }

            var job = new WorkerJob(handle);
            try
            {
                var information = new JobObjectExtendedLimitInformation
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation
                    {
                        LimitFlags = JobLimitProcessMemory | JobLimitKillOnClose
                    },
                    ProcessMemoryLimit = new UIntPtr(256u * 1024u * 1024u)
                };
                var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(information, buffer, false);
                    if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, buffer, (uint)size))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not set the action worker memory limit.");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                if (!AssignProcessToJobObject(handle, process.Handle))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not assign the action worker to its resource Job Object.");
                }

                return job;
            }
            catch
            {
                job.Dispose();
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException ex) { System.Diagnostics.Trace.TraceWarning($"Process already exited on assignment failure: {ex.Message}"); }
                throw;
            }
        }

        public void Terminate()
        {
            if (_handle != IntPtr.Zero && !TerminateJobObject(_handle, 1))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            _ = CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int informationClass, IntPtr information, uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

internal sealed class PluginWorkerException(string message) : IOException(message);
