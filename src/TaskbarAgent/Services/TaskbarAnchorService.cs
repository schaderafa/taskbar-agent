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
    private System.Windows.Media.Color? _cachedTaskbarColor;
    private DateTimeOffset _lastColorSampleUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRegistryCheckUtc = DateTimeOffset.MinValue;
    private bool _cachedWin11Centered;
    private int _cachedFeedsMode = 2;

    public void InvalidateThemeCache()
    {
        _lastColorSampleUtc = DateTimeOffset.MinValue;
        _lastRegistryCheckUtc = DateTimeOffset.MinValue;
    }

    public TaskbarGeometry QueryTaskbarGeometry()
    {
        var geo = new TaskbarGeometry();
        var tbHwnd = Win32Native.FindWindowW("Shell_TrayWnd", null);
        geo.TaskbarHandle = tbHwnd;

        if (DateTimeOffset.UtcNow - _lastRegistryCheckUtc > TimeSpan.FromSeconds(20))
        {
            _cachedWin11Centered = IsWin11TaskbarCentered();
            _cachedFeedsMode = ReadWindowsFeedsViewMode();
            _lastRegistryCheckUtc = DateTimeOffset.UtcNow;
        }
        geo.IsCenteredWin11 = _cachedWin11Centered;
        geo.FeedsViewMode = _cachedFeedsMode;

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

                // Only treat Windows 10 News & Interests as visible when registry says it's actually enabled (0=Icon+Text, 1=Icon)
                // Never false-positive solely from empty taskbar space between ReBarWindow32 and TrayNotifyWnd!
                geo.IsFeedsWidgetVisible = !geo.IsVertical && _cachedFeedsMode is 0 or 1;
                if (_cachedFeedsMode == 0)
                {
                    var rebarHwnd = Win32Native.FindWindowExW(tbHwnd, nint.Zero, "ReBarWindow32", null);
                    int gapPx = 0;
                    if (rebarHwnd != nint.Zero && Win32Native.GetWindowRect(rebarHwnd, out var rebarRect))
                        gapPx = Math.Max(0, trayRect.Left - rebarRect.Right);
                    // Windows 10 Weather ("22°C Pred ensolarado") is ~148-190px wide
                    geo.FeedsSlotWidthDip = gapPx > 0 ? Math.Clamp(gapPx / geo.DpiScale, 140, 196) : 176;
                }
                else if (_cachedFeedsMode == 1)
                {
                    geo.FeedsSlotWidthDip = 48;
                }
            }

            // Sample taskbar color only on startup or theme/display invalidation (avoids periodic DWM GPU readback stalls)
            if (_lastColorSampleUtc == DateTimeOffset.MinValue)
            {
                _cachedTaskbarColor = SampleTaskbarPixelColor(tbRect);
                _lastColorSampleUtc = DateTimeOffset.UtcNow;
            }
            geo.SampledTaskbarColor = _cachedTaskbarColor;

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
        double manualOffsetY,
        bool coverWeatherWidget = true)
    {
        double scale = geo.DpiScale > 0 ? geo.DpiScale : 1.0;
        var tbDip = ScaleToDip(geo.TaskbarRectPx, scale);
        var trayDip = geo.TrayRectPx.Width > 0 ? ScaleToDip(geo.TrayRectPx, scale) : Rect.Empty;

        // Windows 10 taskbar tiles sit flush across the full 40px taskbar height; Windows 11 floats inside with 4px padding
        double pad = isWin11 ? 4.0 : 0.0;

        if (!geo.IsVertical)
        {
            double height = isWin11
                ? Math.Clamp(tbDip.Height - (pad * 2), 28, 44)
                : Math.Clamp(tbDip.Height, 32, 48);

            double effectiveLen = desiredLengthDip;
            if (!isWin11 && coverWeatherWidget && geo.IsFeedsWidgetVisible &&
                mode is IslandPositionMode.AutoWeatherSlot or IslandPositionMode.NearTray)
            {
                double minWeatherCover = geo.FeedsViewMode == 0
                    ? Math.Clamp(geo.FeedsSlotWidthDip, 148, 196)
                    : 48;
                effectiveLen = Math.Max(effectiveLen, minWeatherCover);
            }

            double width = Math.Clamp(effectiveLen, 104, Math.Max(240, tbDip.Width * 0.34));
            double top = tbDip.Top + Math.Round((tbDip.Height - height) / 2.0);

            double left = mode switch
            {
                IslandPositionMode.StartEdge => tbDip.Left + (isWin11 ? 10 : 54),
                IslandPositionMode.Center => tbDip.Left + Math.Round((tbDip.Width - width) / 2.0),
                IslandPositionMode.NearTray => ComputeNearTrayX(tbDip, trayDip, width, isWin11),
                IslandPositionMode.Manual => Math.Clamp(tbDip.Left + manualOffsetX, tbDip.Left + 4, tbDip.Right - width - 4),
                _ => // AutoWeatherSlot: matches Windows 11 Widgets (left when centered) & Windows 10 News/Weather (flush left of tray)
                    (isWin11 && geo.IsCenteredWin11)
                        ? tbDip.Left + 10
                        : ComputeNearTrayX(tbDip, trayDip, width, isWin11)
            };

            left = Math.Clamp(left, tbDip.Left + 2, Math.Max(tbDip.Left + 2, tbDip.Right - width - 2));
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

    public double GetMaxFlyoutHeightDip(TaskbarGeometry geo, bool isWin11)
    {
        double scale = geo.DpiScale > 0 ? geo.DpiScale : 1.0;
        var monDip = geo.MonitorBoundsPx.Width > 0
            ? ScaleToDip(geo.MonitorBoundsPx, scale)
            : new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var tbDip = ScaleToDip(geo.TaskbarRectPx, scale);
        double available = geo.IsVertical ? monDip.Height - 24 : Math.Max(240, monDip.Height - tbDip.Height - (isWin11 ? 24 : 12));
        return Math.Clamp(Math.Min(520, available * 0.72), 240, available);
    }

    public Rect ComputeFlyoutBoundsDip(
        TaskbarGeometry geo,
        Rect islandBoundsDip,
        double flyoutWidthDip,
        double flyoutHeightDip,
        bool isWin11 = true)
    {
        double scale = geo.DpiScale > 0 ? geo.DpiScale : 1.0;
        var monDip = geo.MonitorBoundsPx.Width > 0
            ? ScaleToDip(geo.MonitorBoundsPx, scale)
            : new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var tbDip = ScaleToDip(geo.TaskbarRectPx, scale);

        double maxH = GetMaxFlyoutHeightDip(geo, isWin11);
        flyoutHeightDip = Math.Clamp(flyoutHeightDip, 104, maxH);

        // Windows 10 flyouts dock flush against the taskbar; Windows 11 floats cleanly with a 10px gap
        double gap = isWin11 ? 4.0 : 0.0;
        double edgeMargin = isWin11 ? 8.0 : 0.0;

        double left, top;

        switch (geo.Edge)
        {
            case TaskbarEdge.Top:
                left = isWin11
                    ? islandBoundsDip.Left + (islandBoundsDip.Width - flyoutWidthDip) / 2.0
                    : islandBoundsDip.Right - flyoutWidthDip;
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
                left = isWin11
                    ? islandBoundsDip.Left + (islandBoundsDip.Width - flyoutWidthDip) / 2.0
                    : islandBoundsDip.Right - flyoutWidthDip;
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

        // Do not fight Windows Start Menu / Action Center / Search flyouts
        var fg = Win32Native.GetForegroundWindow();
        if (fg != nint.Zero)
        {
            var fgCls = Win32Native.GetWindowClass(fg);
            if (fgCls is "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow")
                return;
        }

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

    private static double ComputeNearTrayX(Rect tbDip, Rect trayDip, double width, bool isWin11)
    {
        double rightGap = isWin11 ? 8.0 : 2.0;
        if (!trayDip.IsEmpty && trayDip.Left > tbDip.Left + width + 12)
            return trayDip.Left - width - rightGap;
        return tbDip.Right - width - 210;
    }

    private static int ReadWindowsFeedsViewMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Feeds", false);
            if (key?.GetValue("ShellFeedsTaskbarViewMode") is int mode)
                return mode;
        }
        catch { }
        return 2; // Off when absent (e.g. Windows 11 or Feeds disabled)
    }

    /// <summary>
    /// Rejects accidental taskbar icon / flashing orange button / weather sun pixels so the idle island
    /// can NEVER turn brown, amber, or brightly colored on a dark/light taskbar.
    /// </summary>
    public static System.Windows.Media.Color? ValidateSampledTaskbarColor(
        System.Windows.Media.Color candidate,
        bool isDark,
        bool allowColoredTaskbar)
    {
        int maxC = Math.Max(candidate.R, Math.Max(candidate.G, candidate.B));
        int minC = Math.Min(candidate.R, Math.Min(candidate.G, candidate.B));
        int spread = maxC - minC;

        // When Windows "Show accent color on taskbar" is OFF, taskbar MUST be neutral/achromatic
        if (!allowColoredTaskbar && spread > 18)
            return null;

        // Dark taskbar cannot be brighter than dark charcoal; Light taskbar cannot be dark
        if (isDark && maxC > 62)
            return null;
        if (!isDark && minC < 175)
            return null;

        return candidate;
    }

    private static System.Windows.Media.Color? SampleTaskbarPixelColor(Win32Native.RECT tbRect)
    {
        try
        {
            if (tbRect.Width < 120 || tbRect.Height < 12) return null;
            bool systemLight = ReadRegistryDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) != 0;
            bool allowColored = ReadRegistryDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "ColorPrevalence", 0) != 0;
            bool isDark = !systemLight;

            nint hdc = Win32Native.GetDC(nint.Zero);
            if (hdc == nint.Zero) return null;
            try
            {
                // Sample 5 bottom-edge points (avoids flashing app buttons, weather sun icons & top highlight lines)
                int sy = Math.Max(tbRect.Top + 2, tbRect.Bottom - 2);
                int[] xs =
                [
                    tbRect.Left + 8,
                    tbRect.Left + Math.Max(48, tbRect.Width / 4),
                    tbRect.Left + tbRect.Width / 2,
                    tbRect.Right - Math.Min(260, tbRect.Width / 4),
                    tbRect.Right - 6
                ];

                var valid = new List<System.Windows.Media.Color>(5);
                foreach (int rawX in xs)
                {
                    int sx = Math.Clamp(rawX, tbRect.Left + 2, tbRect.Right - 2);
                    uint px = Win32Native.GetPixel(hdc, sx, sy);
                    if (px == 0xFFFFFFFF) continue;
                    var c = System.Windows.Media.Color.FromRgb((byte)(px & 0xFF), (byte)((px >> 8) & 0xFF), (byte)((px >> 16) & 0xFF));
                    var ok = ValidateSampledTaskbarColor(c, isDark, allowColored);
                    if (ok.HasValue) valid.Add(ok.Value);
                }

                if (valid.Count == 0) return null;
                valid.Sort((a, b) => (a.R + a.G + a.B).CompareTo(b.R + b.G + b.B));
                return valid[valid.Count / 2]; // Median safe taskbar surface color
            }
            finally
            {
                Win32Native.ReleaseDC(nint.Zero, hdc);
            }
        }
        catch
        {
            return null;
        }
    }

    private static uint ReadRegistryDword(string subKey, string valueName, uint fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, false);
            var val = key?.GetValue(valueName);
            if (val is int iv) return unchecked((uint)iv);
            if (val is uint uv) return uv;
        }
        catch { }
        return fallback;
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
                // QUNS_BUSY fires for many non-fullscreen situations (causing blinking) — only true D3D fullscreen counts.
                if (qState is Win32Native.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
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
