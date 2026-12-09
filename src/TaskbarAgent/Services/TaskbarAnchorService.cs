using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using TaskbarAgent.Models;
using TaskbarAgent.Native;
using FormsScreen = System.Windows.Forms.Screen;

namespace TaskbarAgent.Services;

public sealed class TaskbarAnchorService
{
    private readonly int _ownPid = Environment.ProcessId;

    public TaskbarGeometry QueryTaskbarGeometry()
    {
        var geo = new TaskbarGeometry();
        var tbHwnd = Win32Native.FindWindowW("Shell_TrayWnd", null);
        geo.TaskbarHandle = tbHwnd;
        geo.IsCenteredWin11 = IsWin11TaskbarCentered();

        if (tbHwnd != nint.Zero && Win32Native.GetWindowRect(tbHwnd, out var tbRect))
        {
            var abd = new Win32Native.APPBARDATA
            {
                cbSize = Marshal.SizeOf<Win32Native.APPBARDATA>(),
                hWnd = tbHwnd
            };

            var state = Win32Native.SHAppBarMessage(Win32Native.ABM_GETSTATE, ref abd);
            geo.IsAutoHide = ((uint)state & Win32Native.ABS_AUTOHIDE) != 0;

            var posRes = Win32Native.SHAppBarMessage(Win32Native.ABM_GETTASKBARPOS, ref abd);
            geo.Edge = posRes != 0 ? (TaskbarEdge)abd.uEdge : InferEdgeFromRect(tbRect);

            geo.TaskbarRectPx = ToRect(tbRect);

            uint dpi = Win32Native.GetDpiForWindow(tbHwnd);
            geo.DpiScale = dpi > 0 ? dpi / 96.0 : 1.0;

            var hMon = Win32Native.MonitorFromWindow(tbHwnd, Win32Native.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32Native.MONITORINFO { cbSize = Marshal.SizeOf<Win32Native.MONITORINFO>() };
            if (Win32Native.GetMonitorInfoW(hMon, ref mi))
            {
                geo.MonitorBoundsPx = ToRect(mi.rcMonitor);
                geo.WorkAreaPx = ToRect(mi.rcWork);
            }

            var trayHwnd = Win32Native.FindWindowExW(tbHwnd, nint.Zero, "TrayNotifyWnd", null);
            geo.TrayHandle = trayHwnd;
            if (trayHwnd != nint.Zero && Win32Native.GetWindowRect(trayHwnd, out var trayRect))
            {
                geo.TrayRectPx = ToRect(trayRect);
            }

            // Detect if taskbar is currently slid off-screen by Auto-Hide
            if (geo.IsAutoHide && geo.MonitorBoundsPx.Width > 0)
            {
                geo.IsHiddenByAutoHide = geo.Edge switch
                {
                    TaskbarEdge.Bottom => tbRect.Top >= mi.rcMonitor.Bottom - 6,
                    TaskbarEdge.Top => tbRect.Bottom <= mi.rcMonitor.Top + 6,
                    TaskbarEdge.Left => tbRect.Right <= mi.rcMonitor.Left + 6,
                    TaskbarEdge.Right => tbRect.Left >= mi.rcMonitor.Right - 6,
                    _ => false
                };
            }
        }
        else
        {
            // Fallback derivation via primary screen Bounds vs WorkingArea (works on all Windows sessions)
            var primary = FormsScreen.PrimaryScreen;
            if (primary is not null)
            {
                var b = primary.Bounds;
                var w = primary.WorkingArea;
                geo.MonitorBoundsPx = new Rect(b.X, b.Y, b.Width, b.Height);
                geo.WorkAreaPx = new Rect(w.X, w.Y, w.Width, w.Height);
                geo.DpiScale = 1.0;

                if (w.Bottom < b.Bottom)
                {
                    geo.Edge = TaskbarEdge.Bottom;
                    geo.TaskbarRectPx = new Rect(b.Left, w.Bottom, b.Width, b.Bottom - w.Bottom);
                }
                else if (w.Top > b.Top)
                {
                    geo.Edge = TaskbarEdge.Top;
                    geo.TaskbarRectPx = new Rect(b.Left, b.Top, b.Width, w.Top - b.Top);
                }
                else if (w.Left > b.Left)
                {
                    geo.Edge = TaskbarEdge.Left;
                    geo.TaskbarRectPx = new Rect(b.Left, b.Top, w.Left - b.Left, b.Height);
                }
                else if (w.Right < b.Right)
                {
                    geo.Edge = TaskbarEdge.Right;
                    geo.TaskbarRectPx = new Rect(w.Right, b.Top, b.Right - w.Right, b.Height);
                }
                else
                {
                    geo.Edge = TaskbarEdge.Bottom;
                    geo.TaskbarRectPx = new Rect(b.Left, b.Bottom - 48, b.Width, 48);
                }
            }
        }

        geo.IsFullscreenActive = DetectFullscreenApp(geo.MonitorBoundsPx, geo.TaskbarHandle);
        return geo;
    }

    public Rect ComputeIslandBoundsDip(
        TaskbarGeometry geo,
        IslandPositionMode mode,
        bool isWin11,
        double desiredLengthDip,
        double manualOffsetX,
        double manualOffsetY)
    {
        double scale = geo.DpiScale > 0 ? geo.DpiScale : 1.0;
        var tbDip = ScaleToDip(geo.TaskbarRectPx, scale);
        var trayDip = geo.TrayRectPx.Width > 0 ? ScaleToDip(geo.TrayRectPx, scale) : Rect.Empty;

        double pad = isWin11 ? 4.0 : 2.0;

        if (!geo.IsVertical)
        {
            double height = Math.Clamp(tbDip.Height - (pad * 2), 28, 44);
            double width = Math.Clamp(desiredLengthDip, 148, Math.Max(220, tbDip.Width * 0.34));
            double top = tbDip.Top + Math.Round((tbDip.Height - height) / 2.0);

            double left = mode switch
            {
                IslandPositionMode.StartEdge => tbDip.Left + (isWin11 ? 10 : 54),
                IslandPositionMode.Center => tbDip.Left + Math.Round((tbDip.Width - width) / 2.0),
                IslandPositionMode.NearTray => ComputeNearTrayX(tbDip, trayDip, width),
                IslandPositionMode.Manual => Math.Clamp(tbDip.Left + manualOffsetX, tbDip.Left + 4, tbDip.Right - width - 4),
                _ => // AutoWeatherSlot: matches Windows 11 Widgets (left when centered) & Windows 10 News/Weather (left of tray)
                    (isWin11 && geo.IsCenteredWin11)
                        ? tbDip.Left + 10
                        : ComputeNearTrayX(tbDip, trayDip, width)
            };

            left = Math.Clamp(left, tbDip.Left + 4, Math.Max(tbDip.Left + 4, tbDip.Right - width - 4));
            return new Rect(Math.Round(left), Math.Round(top), Math.Round(width), Math.Round(height));
        }
        else
        {
            double width = Math.Clamp(tbDip.Width - (pad * 2), 40, 88);
            double height = Math.Clamp(desiredLengthDip, 84, Math.Max(140, tbDip.Height * 0.25));
            double left = tbDip.Left + Math.Round((tbDip.Width - width) / 2.0);

            double top = mode switch
            {
                IslandPositionMode.StartEdge => tbDip.Top + 56,
                IslandPositionMode.Center => tbDip.Top + Math.Round((tbDip.Height - height) / 2.0),
                IslandPositionMode.Manual => Math.Clamp(tbDip.Top + manualOffsetY, tbDip.Top + 4, tbDip.Bottom - height - 4),
                _ => ComputeAboveTrayY(tbDip, trayDip, height)
            };

            top = Math.Clamp(top, tbDip.Top + 4, Math.Max(tbDip.Top + 4, tbDip.Bottom - height - 4));
            return new Rect(Math.Round(left), Math.Round(top), Math.Round(width), Math.Round(height));
        }
    }

    public Rect ComputeFlyoutBoundsDip(TaskbarGeometry geo, Rect islandBoundsDip, double flyoutWidthDip, double flyoutHeightDip)
    {
        double scale = geo.DpiScale > 0 ? geo.DpiScale : 1.0;
        var monDip = geo.MonitorBoundsPx.Width > 0
            ? ScaleToDip(geo.MonitorBoundsPx, scale)
            : new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var tbDip = ScaleToDip(geo.TaskbarRectPx, scale);

        const double gap = 10.0;
        const double edgeMargin = 10.0;

        double left, top;

        switch (geo.Edge)
        {
            case TaskbarEdge.Top:
                left = islandBoundsDip.Left + (islandBoundsDip.Width - flyoutWidthDip) / 2.0;
                top = tbDip.Bottom + gap;
                break;

            case TaskbarEdge.Left:
                left = tbDip.Right + gap;
                top = islandBoundsDip.Top + (islandBoundsDip.Height - flyoutHeightDip) / 2.0;
                break;

            case TaskbarEdge.Right:
                left = tbDip.Left - flyoutWidthDip - gap;
                top = islandBoundsDip.Top + (islandBoundsDip.Height - flyoutHeightDip) / 2.0;
                break;

            default: // Bottom
                left = islandBoundsDip.Left + (islandBoundsDip.Width - flyoutWidthDip) / 2.0;
                top = tbDip.Top - flyoutHeightDip - gap;
                break;
        }

        left = Math.Clamp(left, monDip.Left + edgeMargin, Math.Max(monDip.Left + edgeMargin, monDip.Right - flyoutWidthDip - edgeMargin));
        top = Math.Clamp(top, monDip.Top + edgeMargin, Math.Max(monDip.Top + edgeMargin, monDip.Bottom - flyoutHeightDip - edgeMargin));

        return new Rect(Math.Round(left), Math.Round(top), Math.Round(flyoutWidthDip), Math.Round(flyoutHeightDip));
    }

    /// <summary>
    /// Ensures our Island stays cleanly above Shell_TrayWnd without causing flicker.
    /// </summary>
    public void EnsureAboveTaskbar(nint islandHwnd, nint taskbarHwnd)
    {
        if (islandHwnd == nint.Zero) return;

        if (taskbarHwnd == nint.Zero)
        {
            Win32Native.SetWindowPos(
                islandHwnd,
                Win32Native.HWND_TOPMOST,
                0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE);
            return;
        }

        // Walk upward from islandHwnd to see if Shell_TrayWnd slipped above us.
        bool taskbarIsAboveUs = false;
        nint walker = Win32Native.GetWindow(islandHwnd, Win32Native.GW_HWNDPREV);
        int safety = 0;
        while (walker != nint.Zero && safety++ < 64)
        {
            if (walker == taskbarHwnd)
            {
                taskbarIsAboveUs = true;
                break;
            }
            walker = Win32Native.GetWindow(walker, Win32Native.GW_HWNDPREV);
        }

        if (taskbarIsAboveUs)
        {
            Win32Native.SetWindowPos(
                islandHwnd,
                Win32Native.HWND_TOPMOST,
                0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE);
        }
    }

    private static double ComputeNearTrayX(Rect tbDip, Rect trayDip, double width)
    {
        if (!trayDip.IsEmpty && trayDip.Left > tbDip.Left + width + 16)
            return trayDip.Left - width - 8;
        return tbDip.Right - width - 210;
    }

    private static double ComputeAboveTrayY(Rect tbDip, Rect trayDip, double height)
    {
        if (!trayDip.IsEmpty && trayDip.Top > tbDip.Top + height + 16)
            return trayDip.Top - height - 8;
        return tbDip.Bottom - height - 150;
    }

    private static bool IsWin11TaskbarCentered()
    {
        if (Environment.OSVersion.Version.Build < 22000) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", false);
            if (key?.GetValue("TaskbarAl") is int al)
                return al == 1;
        }
        catch { }
        return true; // Windows 11 defaults to centered when key is absent
    }

    private bool DetectFullscreenApp(Rect monitorBoundsPx, nint taskbarHwnd)
    {
        try
        {
            if (Win32Native.SHQueryUserNotificationState(out var qState) == 0)
            {
                if (qState is Win32Native.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                    or Win32Native.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY)
                    return true;
            }

            var fg = Win32Native.GetForegroundWindow();
            if (fg == nint.Zero || fg == taskbarHwnd) return false;

            Win32Native.GetWindowThreadProcessId(fg, out uint pid);
            if ((int)pid == _ownPid) return false;

            var cls = Win32Native.GetWindowClass(fg);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
                return false;

            if (Win32Native.GetWindowRect(fg, out var r) && monitorBoundsPx.Width > 0)
            {
                return r.Left <= monitorBoundsPx.Left + 1
                    && r.Top <= monitorBoundsPx.Top + 1
                    && r.Right >= monitorBoundsPx.Right - 1
                    && r.Bottom >= monitorBoundsPx.Bottom - 1;
            }
        }
        catch { }
        return false;
    }

    private static TaskbarEdge InferEdgeFromRect(Win32Native.RECT r)
    {
        if (r.Height > r.Width)
            return r.Left <= 10 ? TaskbarEdge.Left : TaskbarEdge.Right;
        return r.Top <= 10 ? TaskbarEdge.Top : TaskbarEdge.Bottom;
    }

    private static Rect ToRect(Win32Native.RECT r) => new(r.Left, r.Top, Math.Max(0, r.Width), Math.Max(0, r.Height));

    private static Rect ScaleToDip(Rect px, double scale) => new(px.X / scale, px.Y / scale, px.Width / scale, px.Height / scale);
}
