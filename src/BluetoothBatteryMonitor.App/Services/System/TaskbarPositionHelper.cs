using System;
using System.Runtime.InteropServices;
using System.Windows;
using BluetoothBatteryMonitor.App.Helpers;

namespace BluetoothBatteryMonitor.App.Services.System;

public enum TaskbarEdge
{
    Left,
    Top,
    Right,
    Bottom
}

public record TaskbarInfo(TaskbarEdge Edge, Rect Bounds);

public static class TaskbarPositionHelper
{
    internal static bool TryMoveToMonitorCorner(IntPtr window, string monitorHardwareId)
    {
        if (window == IntPtr.Zero || !NativeMethods.GetWindowRect(window, out var bounds))
            return false;

        NativeMethods.RECT? workArea = null;
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new NativeMethods.MONITORINFOEX { Size = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return true;

            var display = new NativeMethods.DISPLAY_DEVICE { Size = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
            for (uint index = 0; NativeMethods.EnumDisplayDevices(info.DeviceName, index, ref display, 0); index++)
            {
                var hardwareId = display.HardwareId.Split('\\').ElementAtOrDefault(1);
                if (string.Equals(hardwareId, monitorHardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    workArea = info.WorkArea;
                    return false;
                }
            }

            return true;
        }, IntPtr.Zero);

        if (workArea is not { } area) return false;

        // Work area and window rectangle use physical pixels, including on mixed-DPI displays.
        const int margin = 12;
        int left = Math.Max(area.Left + margin, area.Right - (bounds.Right - bounds.Left) - margin);
        int top = Math.Max(area.Top + margin, area.Bottom - (bounds.Bottom - bounds.Top) - margin);
        if (bounds.Left == left && bounds.Top == top) return true;

        return NativeMethods.SetWindowPos(window, IntPtr.Zero, left, top, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    public static TaskbarInfo GetTaskbarInfo()
    {
        var workArea = SystemParameters.WorkArea;
        double screenWidth = SystemParameters.PrimaryScreenWidth;
        double screenHeight = SystemParameters.PrimaryScreenHeight;

        var appbarData = new NativeMethods.APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.APPBARDATA))
        };

        IntPtr result = NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETTASKBARPOS, ref appbarData);
        TaskbarEdge edge;

        if (result != IntPtr.Zero)
        {
            edge = appbarData.uEdge switch
            {
                NativeMethods.ABE_LEFT => TaskbarEdge.Left,
                NativeMethods.ABE_TOP => TaskbarEdge.Top,
                NativeMethods.ABE_RIGHT => TaskbarEdge.Right,
                _ => TaskbarEdge.Bottom
            };
        }
        else
        {
            // Fallback to WorkArea if SHAppBarMessage fails
            if (workArea.Top > 0) edge = TaskbarEdge.Top;
            else if (workArea.Left > 0) edge = TaskbarEdge.Left;
            else if (workArea.Right < screenWidth) edge = TaskbarEdge.Right;
            else edge = TaskbarEdge.Bottom;
        }

        // Calculate taskbar bounds in WPF Device Independent Pixels (DIPs)
        Rect bounds = edge switch
        {
            TaskbarEdge.Top => new Rect(0, 0, screenWidth, Math.Max(0, workArea.Top)),
            TaskbarEdge.Left => new Rect(0, 0, Math.Max(0, workArea.Left), screenHeight),
            TaskbarEdge.Right => new Rect(workArea.Right, 0, Math.Max(0, screenWidth - workArea.Right), screenHeight),
            TaskbarEdge.Bottom or _ => new Rect(0, workArea.Bottom, screenWidth, Math.Max(0, screenHeight - workArea.Bottom))
        };

        return new TaskbarInfo(edge, bounds);
    }

    /// <summary>
    /// Calculates the top-left DIP coordinates where the flyout window will dock alongside the taskbar.
    /// Fully compliant with multi-monitor layouts and high-DPI scaling.
    /// </summary>
    public static Point CalculateFlyoutPosition(double windowWidth, double windowHeight, double margin = 12)
    {
        var taskbar = GetTaskbarInfo();
        var workArea = SystemParameters.WorkArea;

        double left;
        double top;

        switch (taskbar.Edge)
        {
            case TaskbarEdge.Top:
                left = workArea.Right - windowWidth - margin;
                top = workArea.Top + margin;
                break;

            case TaskbarEdge.Left:
                left = workArea.Left + margin;
                top = workArea.Bottom - windowHeight - margin;
                break;

            case TaskbarEdge.Right:
                left = workArea.Right - windowWidth - margin;
                top = workArea.Bottom - windowHeight - margin;
                break;

            case TaskbarEdge.Bottom:
            default:
                left = workArea.Right - windowWidth - margin;
                top = workArea.Bottom - windowHeight - margin;
                break;
        }

        // Constrain within screen work area boundaries
        left = Math.Max(workArea.Left + margin, Math.Min(left, workArea.Right - windowWidth - margin));
        top = Math.Max(workArea.Top + margin, Math.Min(top, workArea.Bottom - windowHeight - margin));

        return new Point(left, top);
    }
}
