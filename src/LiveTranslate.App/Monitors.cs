using System.Runtime.InteropServices;

namespace LiveTranslate.Ui;

/// <summary>Bounds are physical pixels in virtual-desktop coordinates.</summary>
public sealed record MonitorInfo(string Device, int Number, int Left, int Top, int Width, int Height, bool Primary)
{
    public string Display => $"Display {Number}  —  {Width}×{Height}{(Primary ? "  (primary)" : "")}";

    public override string ToString() => Display;
}

public static class Monitors
{
    public static IReadOnlyList<MonitorInfo> List()
    {
        var result = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, IntPtr _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(handle, ref info))
            {
                // Device names look like \\.\DISPLAY2, matching the numbers in Windows settings.
                var digits = new string([.. info.Device.Where(char.IsDigit)]);
                var r = info.Monitor;
                result.Add(new MonitorInfo(info.Device, int.TryParse(digits, out var n) ? n : result.Count + 1,
                    r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, (info.Flags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);
        return [.. result.OrderBy(m => m.Number)];
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
}
