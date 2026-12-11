using System.Runtime.InteropServices;

namespace Mambo.App.Debug;

internal static partial class ProbeDisplay
{
    // VREFRESH on the device context for the monitor containing the window.
    // Drivers can report 0 or 1 when a nominal refresh rate is unavailable.
    internal static unsafe int? GetRefreshRate(nint window)
    {
        var monitor = MonitorFromWindow(window, 2);
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (monitor == 0 || GetMonitorInfoW(monitor, &info) == 0) return null;
        var dc = CreateDCW("DISPLAY", new string(info.Device), 0, 0);
        if (dc == 0) return null;
        try
        {
            var rate = GetDeviceCaps(dc, 116);
            return rate > 1 ? rate : null;
        }
        finally { _ = DeleteDC(dc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MonitorInfo
    {
        public uint Size;
        public fixed int MonitorAndWorkRects[8];
        public uint Flags;
        public fixed char Device[32];
    }

    [LibraryImport("user32")] private static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("user32")] private static unsafe partial int GetMonitorInfoW(nint monitor, MonitorInfo* info);
    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateDCW(string driver, string device, nint output, nint settings);
    [LibraryImport("gdi32")] private static partial int GetDeviceCaps(nint dc, int index);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint dc);
}
