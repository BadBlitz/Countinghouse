using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Countinghouse.Domain;

namespace Countinghouse.Desktop.Services;

// Reads and moves a window in screen pixels. WPF's own Left/Top/Width/Height would do for one
// screen, but it can't say where the other screens are.
internal static class WindowPlacementInterop
{
    public static WindowPlacement? Capture(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var placement = new NativePlacement { Length = Marshal.SizeOf<NativePlacement>() };
        if (handle == IntPtr.Zero || !GetWindowPlacement(handle, ref placement))
            return null;

        // An ordinary window is read where it stands, so one snapped to half the screen comes back
        // that way. Maximized or minimized, the bounds it would restore to are the ones to keep;
        // those are measured from the primary work area's corner rather than the screen's.
        if (placement.ShowCommand == ShowNormal && GetWindowRect(handle, out var actual))
            return new WindowPlacement(actual.ToScreenRect(), Maximized: false);

        var origin = WorkAreas().FirstOrDefault();
        var restored = placement.Normal.ToScreenRect();
        return new WindowPlacement(
            restored with { Left = restored.Left + origin.Left, Top = restored.Top + origin.Top },
            Maximized: placement.ShowCommand == ShowMaximized);
    }

    // For a window that has a handle but hasn't been shown.
    public static void Apply(Window window, WindowPlacement saved)
    {
        var bounds = saved.FitTo(WorkAreas());
        SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, NoZOrder | NoActivate);
        if (saved.Maximized)
            window.WindowState = WindowState.Maximized;
    }

    private static List<ScreenRect> WorkAreas()
    {
        var areas = new List<(bool Primary, ScreenRect Area)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref NativeRect _, IntPtr _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
                areas.Add(((info.Flags & PrimaryMonitor) != 0, info.Work.ToScreenRect()));
            return true;
        }, IntPtr.Zero);
        return areas.OrderByDescending(a => a.Primary).Select(a => a.Area).ToList();
    }

    private const int ShowNormal = 1;
    private const int ShowMaximized = 3;
    private const int PrimaryMonitor = 1;
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly ScreenRect ToScreenRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePlacement
    {
        public int Length, Flags, ShowCommand;
        public int MinX, MinY, MaxX, MaxY;
        public NativeRect Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public int Flags;
    }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr window, ref NativePlacement placement);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(
        IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
