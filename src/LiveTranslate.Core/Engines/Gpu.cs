using System.Diagnostics;
using LiveTranslate.Core.Models;

namespace LiveTranslate.Core.Engines;

public sealed record GpuInfo(string Name, int MemoryMb, Version Driver);

public static class Gpu
{
    private static readonly Lazy<GpuInfo?> Detected = new(Query);

    /// <summary>The first NVIDIA GPU, or null when there is none.</summary>
    public static GpuInfo? Current => Detected.Value;

    /// <summary>CUDA 13 builds need driver 580 or newer.</summary>
    public static string LlamaEngineId =>
        Current is { Driver.Major: >= 580 } ? Catalog.LlamaCuda13EngineId : Catalog.LlamaCuda12EngineId;

    private static GpuInfo? Query()
    {
        try
        {
            var info = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total,driver_version --format=csv,noheader,nounits")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
            };
            using var process = Process.Start(info);
            if (process is null) return null;
            var line = process.StandardOutput.ReadLine();
            process.WaitForExit(5000);
            var parts = line?.Split(',', StringSplitOptions.TrimEntries);
            return parts is { Length: 3 } && int.TryParse(parts[1], out var mb) && Version.TryParse(parts[2], out var driver)
                ? new GpuInfo(parts[0], mb, driver)
                : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
