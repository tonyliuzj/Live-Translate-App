using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LiveTranslate.Core.Engines;

/// <summary>A local inference server (whisper.cpp / llama.cpp) owned by this app.</summary>
public sealed class ServerProcess : IDisposable
{
    private readonly Process _process;
    private readonly Queue<string> _tail = new();
    private readonly StreamWriter _log;
    private bool _disposed;

    public Uri BaseAddress { get; }

    private ServerProcess(Process process, Uri baseAddress, StreamWriter log)
    {
        _process = process;
        BaseAddress = baseAddress;
        _log = log;
    }

    public bool HasExited => _process.HasExited;

    public static async Task<ServerProcess> StartAsync(
        string exe, IEnumerable<string> arguments, string logName, TimeSpan timeout, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null)
    {
        var port = FreePort();
        var info = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(exe)!,
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--host");
        info.ArgumentList.Add("127.0.0.1");
        info.ArgumentList.Add("--port");
        info.ArgumentList.Add(port.ToString());
        foreach (var pair in environment ?? new Dictionary<string, string>()) info.Environment[pair.Key] = pair.Value;

        var log = new StreamWriter(Path.Combine(AppPaths.Logs, logName + ".log"), append: false) { AutoFlush = true };
        var process = new Process { StartInfo = info };
        var server = new ServerProcess(process, new Uri($"http://127.0.0.1:{port}/"), log);
        process.OutputDataReceived += server.OnOutput;
        process.ErrorDataReceived += server.OnOutput;

        try
        {
            process.Start();
            JobObject.Assign(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // The game being played comes first.
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
            await server.WaitUntilReadyAsync(Path.GetFileName(exe), timeout, ct).ConfigureAwait(false);
            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;
        lock (_tail)
        {
            if (_disposed) return;
            _tail.Enqueue(e.Data);
            while (_tail.Count > 15) _tail.Dequeue();
            _log.WriteLine(e.Data);
        }
    }

    private async Task WaitUntilReadyAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(3) };
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (_process.HasExited)
            {
                // Let the async readers drain before quoting the output.
                _process.WaitForExit();
                throw new InvalidOperationException($"{name} exited while starting (code {_process.ExitCode}).\n{Tail()}");
            }
            try
            {
                using var response = await http.GetAsync("health", ct).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"{name} did not become ready.\n{Tail()}");
    }

    private string Tail()
    {
        lock (_tail) return string.Join('\n', _tail);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        lock (_tail)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        _process.Dispose();
        _log.Dispose();
    }

    /// <summary>Makes Windows kill the servers if this app dies, so they never keep holding VRAM.</summary>
    private static class JobObject
    {
        private static readonly IntPtr Handle = Create();

        public static void Assign(Process process)
        {
            if (Handle != IntPtr.Zero) AssignProcessToJobObject(Handle, process.Handle);
        }

        private static IntPtr Create()
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            var info = new ExtendedLimitInformation { BasicLimitInformation = { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ } };
            SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>());
            return job;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint length);

        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}
