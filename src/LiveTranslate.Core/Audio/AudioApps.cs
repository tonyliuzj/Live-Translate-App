using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace LiveTranslate.Core.Audio;

/// <summary>An application that can be captured. ProcessName is stable across restarts; ProcessId is not.</summary>
public sealed record AudioApp(string ProcessName, int ProcessId, string Title, bool HasAudio)
{
    public static AudioApp System { get; } = new("", 0, "All system audio", true);

    public string Display => ProcessName.Length == 0 ? Title
        : $"{(HasAudio ? "🔊 " : "")}{ProcessName}{(Title.Length > 0 ? $"  —  {Title}" : "")}";

    public override string ToString() => Display;
}

public static class AudioApps
{
    /// <summary>Apps with an audio session first, then other apps that have a window.</summary>
    public static IReadOnlyList<AudioApp> List()
    {
        var processes = Process.GetProcesses();
        var apps = new Dictionary<string, AudioApp>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var byId = processes.ToDictionary(p => p.Id);

            foreach (var id in SessionProcessIds())
            {
                if (id == Environment.ProcessId || !byId.TryGetValue(id, out var process)) continue;
                var root = Root(process, byId);
                apps[root.ProcessName] = new AudioApp(root.ProcessName, root.Id, TitleOf(root), true);
            }

            foreach (var process in processes)
            {
                if (process.Id == Environment.ProcessId || apps.ContainsKey(process.ProcessName)) continue;
                var title = TitleOf(process);
                if (title.Length > 0) apps[process.ProcessName] = new AudioApp(process.ProcessName, process.Id, title, false);
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }

        return [AudioApp.System, .. apps.Values.OrderByDescending(a => a.HasAudio).ThenBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)];
    }

    private static IEnumerable<int> SessionProcessIds()
    {
        var ids = new HashSet<int>();
        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                var manager = device.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    if (!session.IsSystemSoundsSession) ids.Add((int)session.GetProcessID);
                }
            }
            catch (System.Runtime.InteropServices.COMException ex) { Log.Write($"Audio session list failed: {ex.Message}"); }
            finally { device.Dispose(); }
        }
        return ids;
    }

    /// <summary>
    /// Browsers and similar apps play audio from a child process. Capturing the top process of the
    /// same executable includes the whole tree.
    /// </summary>
    private static Process Root(Process process, Dictionary<int, Process> byId)
    {
        var current = process;
        for (var depth = 0; depth < 8; depth++)
        {
            var parentId = ParentId(current);
            if (!byId.TryGetValue(parentId, out var parent) ||
                !parent.ProcessName.Equals(current.ProcessName, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
        return current;
    }

    private static string TitleOf(Process process)
    {
        try { return process.MainWindowTitle; }
        catch (InvalidOperationException) { return ""; }
    }

    private static int ParentId(Process process)
    {
        try
        {
            var info = new ProcessBasicInformation();
            return NtQueryInformationProcess(process.Handle, 0, ref info, System.Runtime.InteropServices.Marshal.SizeOf(info), out _) == 0
                ? (int)info.InheritedFromUniqueProcessId
                : 0;
        }
        // Protected and elevated processes refuse a handle.
        catch (System.ComponentModel.Win32Exception) { return 0; }
        catch (InvalidOperationException) { return 0; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int length, out int returned);
}
