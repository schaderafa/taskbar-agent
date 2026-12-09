using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TaskbarAgent.Models;
using TaskbarAgent.Native;
using TaskbarAgent.Services;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace TaskbarAgent.Windows;

public partial class IslandWindow : Window
{
    private readonly SettingsService _settings;
    private readonly ThemeService _theme;
    private readonly TaskbarAnchorService _anchor;
    private readonly SessionMonitorService _sessions;

    private readonly DispatcherTimer _hoverOpenTimer;
    private readonly DispatcherTimer _hoverVelocityTimer;
    private readonly DispatcherTimer _shimmerTimer;
    private readonly DispatcherTimer _anchorGuardianTimer;
    private readonly DispatcherTimer _peekCollapseTimer;

    private nint _hwnd;
    private HwndSource? _hwndSource;
    private nint _winEventHook;
    private Win32Native.WinEventDelegate? _winEventDelegate;

    private TaskbarGeometry _currentGeometry = new();
    private AgentSession _currentSession = new();
    private int _sessionCount;
    private bool _isHovered;
    private bool _isFlyoutOpen;
    private bool _isDraggingManual;
    private bool _userHidden;
    private bool _lastIsWorking;
    private int _lastElapsedSeconds = -1;
    private string _lastVisualSignature = string.Empty;

    // WCAG 1.4.13 & NN/g hover-intent + post-dismiss hover suppression
    private bool _requireMouseExitBeforeHoverOpen;
    private long _suppressHoverUntilMs;
    private Win32Native.POINT _hoverAnchorCursor;
    private double _shimmerPos = -70;

    // Atomic jitter-free bounds morph state (eliminates Left/Width SetWindowPos split & snap-back!)
    private Rect _targetBoundsDip = new(0, 0, 136, 40);
    private Rect _morphStartDip;
    private long _morphStartTicks;
    private bool _isMorphing;
    private const double MorphDurationMs = 210.0;

    // Manual drag state
    private MediaPoint _dragStartScreenPx;
    private double _dragStartOffsetX;
    private double _dragStartOffsetY;

    public event Action? IslandClicked;
    public event Action? IslandHoverTriggered;
    public event Action? IslandHoverExited;
    public event Action? ContextMenuRequested;

    public TaskbarGeometry CurrentGeometry => _currentGeometry;
    public Rect CurrentIslandRectDip => _targetBoundsDip.Width > 0 ? _targetBoundsDip : new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
    public bool IsPointerInsideIsland => _isHovered;
    public string CurrentDetailText => HDetailText.Text;

    public IslandWindow(
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions)
    {
        InitializeComponent();
        _settings = settings;
        _theme = theme;
        _anchor = anchor;
        _sessions = sessions;

        _hoverVelocityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };

        // 420ms stationary dwell filter (NN/g hover-intent) prevents accidental taskbar sweep opens
        _hoverOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _hoverOpenTimer.Tick += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            _hoverVelocityTimer.Stop();
            if (_isHovered && !_isFlyoutOpen && _settings.Current.OpenOnHover && !_isDraggingManual
                && !_requireMouseExitBeforeHoverOpen && Environment.TickCount64 >= _suppressHoverUntilMs)
            {
                IslandHoverTriggered?.Invoke();
            }
        };

        _hoverVelocityTimer.Tick += (_, _) =>
        {
            if (!_isHovered) { _hoverVelocityTimer.Stop(); return; }
            Win32Native.GetCursorPos(out var cur);
            int delta = Math.Abs(cur.X - _hoverAnchorCursor.X) + Math.Abs(cur.Y - _hoverAnchorCursor.Y);
            if (delta > 6)
            {
                // User is still sweeping across taskbar — reset stationary dwell timer
                _hoverAnchorCursor = cur;
                _hoverOpenTimer.Stop();
                _hoverOpenTimer.Start();
            }
        };

        _shimmerTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _shimmerTimer.Tick += OnShimmerTick;

        // Auto-collapse Tier 1 completion peeks back to compact pill after 3.5s (pauses if hovered per WCAG 1.4.13)
        _peekCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _peekCollapseTimer.Tick += (_, _) =>
        {
            if (_isHovered || _isFlyoutOpen) return;
            if (!_currentSession.PeekUntilUtc.HasValue || DateTimeOffset.UtcNow >= _currentSession.PeekUntilUtc.Value)
            {
                _peekCollapseTimer.Stop();
                RenderSessionText(_currentSession, _sessionCount);
                ApplyBounds(animate: true);
                UpdateSurfaceAppearance();
            }
        };

        // Relaxed guardian interval (850ms) + EVENT_SYSTEM_FOREGROUND for instant Z-order without UI stalls
        _anchorGuardianTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(850) };
        _anchorGuardianTimer.Tick += (_, _) => MaintainAnchorAndZOrder();

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            ApplyTheme(_theme.Current);
            UpdateFromSessions();
            RepositionImmediately();
            _anchorGuardianTimer.Start();
        };
        Closed += (_, _) => CleanupHooks();

        MouseEnter += OnIslandMouseEnter;
        MouseLeave += OnIslandMouseLeave;
        PreviewMouseLeftButtonDown += OnIslandMouseLeftDown;
        MouseMove += OnIslandMouseMove;
        PreviewMouseLeftButtonUp += OnIslandMouseLeftUp;
        PreviewMouseRightButtonDown += (_, _) => SuppressHoverTemporarily();
        MouseRightButtonUp += (_, _) => ContextMenuRequested?.Invoke();
        MouseDown += OnIslandMouseDown;
        MouseWheel += OnIslandMouseWheel;

        _theme.ThemeChanged += t => Dispatcher.BeginInvoke(() =>
        {
            _anchor.InvalidateThemeCache();
            ApplyTheme(t);
            RepositionImmediately();
        });
        _sessions.StateChanged += () => Dispatcher.BeginInvoke(UpdateFromSessions);
        _settings.SettingsChanged += _ => Dispatcher.BeginInvoke(() =>
        {
            ApplyTheme(_theme.Current);
            RepositionImmediately();
        });
    }

    public void SetFlyoutOpenState(bool isOpen)
    {
        _isFlyoutOpen = isOpen;
        _hoverOpenTimer.Stop();
        _hoverVelocityTimer.Stop();

        if (!isOpen)
        {
            // WCAG 1.4.13 post-dismiss latch: never pop back up until pointer leaves & cooldown elapses
            _requireMouseExitBeforeHoverOpen = true;
            _suppressHoverUntilMs = Environment.TickCount64 + 600;
            VerifyHoverStateFromCursor();
        }

        UpdateSurfaceAppearance();
    }

    public void SuppressHoverTemporarily(int cooldownMs = 600)
    {
        _hoverOpenTimer.Stop();
        _hoverVelocityTimer.Stop();
        _requireMouseExitBeforeHoverOpen = true;
        _suppressHoverUntilMs = Environment.TickCount64 + cooldownMs;
    }

    /// <summary>
    /// Simulates a real user left-click on the island (used by automated E2E tests).
    /// </summary>
    public void SimulateUserClick()
    {
        SuppressHoverTemporarily();
        IslandClicked?.Invoke();
    }

    public void SimulateHoverEnter()
    {
        _isHovered = true;
        UpdateSurfaceAppearance();
        if (_settings.Current.OpenOnHover && !_isFlyoutOpen && !_requireMouseExitBeforeHoverOpen
            && Environment.TickCount64 >= _suppressHoverUntilMs)
        {
            Win32Native.GetCursorPos(out _hoverAnchorCursor);
            _hoverOpenTimer.Stop();
            _hoverOpenTimer.Start();
            _hoverVelocityTimer.Start();
        }
    }

    public void SimulateHoverLeave()
    {
        _isHovered = false;
        _requireMouseExitBeforeHoverOpen = false;
        _hoverOpenTimer.Stop();
        _hoverVelocityTimer.Stop();
        UpdateSurfaceAppearance();
        IslandHoverExited?.Invoke();
    }

    public void ToggleVisibility()
    {
        _userHidden = !_userHidden;
        Visibility = _userHidden ? Visibility.Hidden : Visibility.Visible;
        if (_userHidden)
        {
            _isHovered = false;
            _hoverOpenTimer.Stop();
        }
        else
        {
            RepositionImmediately();
        }
    }

    public void ApplyPreviewState(
        AgentSession session,
        int totalSessions,
        bool vertical,
        ShellThemeSnapshot theme)
    {
        _currentSession = session;
        _sessionCount = totalSessions;
        _currentGeometry = new TaskbarGeometry
        {
            Edge = vertical ? TaskbarEdge.Left : TaskbarEdge.Bottom,
            TaskbarRectPx = vertical ? new Rect(0, 0, 66, 1080) : new Rect(0, 1032, 1920, 48),
            DpiScale = 1.0
        };

        ApplyOrientationLayout(vertical);
        ApplyTheme(theme);
        RenderSessionText(session, totalSessions, theme.IsWindows11);
        UpdateSurfaceAppearance(themeOverride: theme);

        double targetLen = ComputeDesiredLength(session, vertical, forcePeekPreview: session.State == AgentState.Done);
        if (!vertical)
        {
            Width = targetLen;
            Height = 40;
        }
        else
        {
            Width = theme.IsWindows11 ? 58 : 62;
            Height = targetLen;
        }
        _targetBoundsDip = new Rect(Left, Top, Width, Height);

        if (session.IsActiveWork)
        {
            double trackW = Math.Max(34, Width - (theme.IsWindows11 ? 16 : 0));
            ProgressBar.Width = Math.Clamp(trackW * 0.42, 18, 68);
            ProgressTrack.Opacity = 0.95;
            ProgressTransform.X = Math.Round((trackW - ProgressBar.Width) * 0.45);
            HElapsedText.Text = "12s";
            HElapsedText.Visibility = Visibility.Visible;
        }
        else
        {
            ProgressTrack.Opacity = 0;
            HElapsedText.Visibility = Visibility.Collapsed;
        }
    }

    public void RepositionImmediately()
    {
        var prevColor = _currentGeometry.SampledTaskbarColor;
        _currentGeometry = _anchor.QueryTaskbarGeometry();
        ApplyOrientationLayout(_currentGeometry.IsVertical);
        ApplyBounds(animate: false);
        if (prevColor != _currentGeometry.SampledTaskbarColor)
            UpdateSurfaceAppearance();

        if (_hwnd != nint.Zero && !_userHidden && Visibility == Visibility.Visible && !_isFlyoutOpen)
            _anchor.EnsureAboveTaskbar(_hwnd, _currentGeometry.TaskbarHandle);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.ApplyToolWindowStyles(_hwnd, noActivate: true);

        // Critical: WM_MOUSEACTIVATE -> MA_NOACTIVATE guarantees clicking the taskbar island
        // NEVER steals focus and NEVER fires FlyoutWindow.Deactivated ahead of ToggleFlyout()!
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        // Position cleanly on taskbar before first rendered frame (zero top-left flash!)
        _currentGeometry = _anchor.QueryTaskbarGeometry();
        ApplyBounds(animate: false);

        _winEventDelegate = OnForegroundWindowChanged;
        _winEventHook = Win32Native.SetWinEventHook(
            Win32Native.EVENT_SYSTEM_FOREGROUND,
            Win32Native.EVENT_SYSTEM_FOREGROUND,
            nint.Zero,
            _winEventDelegate,
            0,
            0,
            Win32Native.WINEVENT_OUTOFCONTEXT | Win32Native.WINEVENT_SKIPOWNPROCESS);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_MOUSEACTIVATE)
        {
            handled = true;
            return Win32Native.MA_NOACTIVATE;
        }
        return nint.Zero;
    }

    private void OnForegroundWindowChanged(nint hook, uint eventType, nint hwnd, int idObj, int idChild, uint thread, uint time)
    {
        Dispatcher.BeginInvoke(MaintainAnchorAndZOrder);
    }

    private void MaintainAnchorAndZOrder()
    {
        if (_userHidden) return;

        var geo = _anchor.QueryTaskbarGeometry();
        bool shouldHide = (_settings.Current.HideInFullscreen && geo.IsFullscreenActive) || geo.IsHiddenByAutoHide;

        if (shouldHide)
        {
            if (Visibility == Visibility.Visible)
            {
                _isHovered = false;
                _hoverOpenTimer.Stop();
                _hoverVelocityTimer.Stop();
                Visibility = Visibility.Hidden;
            }
            return;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

        bool geometryChanged = geo.IsVertical != _currentGeometry.IsVertical
            || geo.Edge != _currentGeometry.Edge
            || Math.Abs(geo.TaskbarRectPx.Width - _currentGeometry.TaskbarRectPx.Width) > 2
            || Math.Abs(geo.TaskbarRectPx.Height - _currentGeometry.TaskbarRectPx.Height) > 2
            || Math.Abs(geo.TaskbarRectPx.Left - _currentGeometry.TaskbarRectPx.Left) > 2
            || Math.Abs(geo.TaskbarRectPx.Top - _currentGeometry.TaskbarRectPx.Top) > 2
            || Math.Abs(geo.TrayRectPx.Left - _currentGeometry.TrayRectPx.Left) > 4
            || Math.Abs(geo.TrayRectPx.Top - _currentGeometry.TrayRectPx.Top) > 4
            || geo.FeedsViewMode != _currentGeometry.FeedsViewMode;

        bool colorChanged = geo.SampledTaskbarColor != _currentGeometry.SampledTaskbarColor;
        _currentGeometry = geo;

        if (geometryChanged && !_isDraggingManual)
        {
            ApplyOrientationLayout(geo.IsVertical);
            ApplyBounds(animate: false);
        }

        if (colorChanged)
            UpdateSurfaceAppearance();

        if (_hwnd != nint.Zero && !_isFlyoutOpen)
            _anchor.EnsureAboveTaskbar(_hwnd, geo.TaskbarHandle);
    }

    private void UpdateFromSessions()
    {
        var all = _sessions.GetSessions();
        int unreadAlerts = _sessions.GetUnreadNotificationCount();
        _sessionCount = unreadAlerts > 0 ? unreadAlerts : (all.Count > 1 ? all.Count : 0);
        _currentSession = _sessions.GetPrimarySession();

        bool isWorking = _currentSession.IsActiveWork;
        bool isPeeking = IsCurrentlyPeeking(_currentSession);
        string sig = $"{_currentSession.Id}|{(int)_currentSession.Provider}|{(int)_currentSession.State}|{_currentSession.Headline}|{_currentSession.Detail}|{_sessionCount}|{isWorking}|{isPeeking}";
        if (sig == _lastVisualSignature)
            return;
        _lastVisualSignature = sig;

        RenderSessionText(_currentSession, _sessionCount);
        UpdateSurfaceAppearance();
        ApplyBounds(animate: true);

        if (isPeeking && !_peekCollapseTimer.IsEnabled)
            _peekCollapseTimer.Start();
        else if (!isPeeking && _peekCollapseTimer.IsEnabled)
            _peekCollapseTimer.Stop();

        if (isWorking != _lastIsWorking)
        {
            _lastIsWorking = isWorking;
            if (isWorking)
            {
                _lastElapsedSeconds = -1;
                UpdateElapsedLabel();
                AnimateOpacity(ProgressTrack, 0.95, 160);
                if (!_shimmerTimer.IsEnabled) _shimmerTimer.Start();
            }
            else
            {
                HElapsedText.Visibility = Visibility.Collapsed;
                AnimateOpacity(ProgressTrack, 0.0, 140);
                _shimmerTimer.Stop();
            }
        }
    }

    private void UpdateElapsedLabel()
    {
        if (!_currentSession.IsActiveWork || _currentGeometry.IsVertical)
        {
            HElapsedText.Visibility = Visibility.Collapsed;
            return;
        }

        var elapsed = DateTimeOffset.UtcNow - _currentSession.StartedWorkingAt;
        int sec = Math.Max(1, (int)elapsed.TotalSeconds);
        if (sec == _lastElapsedSeconds && HElapsedText.Visibility == Visibility.Visible)
            return;

        _lastElapsedSeconds = sec;
        HElapsedText.Text = elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:D2}s"
            : $"{sec}s";
        HElapsedText.Visibility = Visibility.Visible;
    }

    private void RenderSessionText(AgentSession session, int badgeCount, bool? isWin11Override = null)
    {
        bool isWin11 = isWin11Override ?? _theme.Current.IsWindows11;

        HorizontalMascot.Provider = session.Provider;
        HorizontalMascot.AgentState = session.State;
        HorizontalMascot.BadgeCount = !isWin11 && badgeCount > 1 ? badgeCount : 0;

        VerticalMascot.Provider = session.Provider;
        VerticalMascot.AgentState = session.State;
        VerticalMascot.BadgeCount = !isWin11 && badgeCount > 1 ? badgeCount : 0;

        bool isCompactIdle = !session.IsActiveWork && !session.IsUrgentAlert && !IsCurrentlyPeeking(session);

        HHeadlineText.Text = string.IsNullOrWhiteSpace(session.Headline) ? session.ShortStateLabel : session.Headline;

        string detail;
        if (isCompactIdle && session.State == AgentState.Done)
        {
            // Post-peek compact pill: concise summary avoids awkward mid-word ellipsis
            detail = badgeCount > 1 ? $"{badgeCount} avisos" : "1 aviso";
        }
        else
        {
            detail = string.IsNullOrWhiteSpace(session.Detail) ? session.ProjectName : session.Detail;
            if (string.IsNullOrWhiteSpace(detail)) detail = "Sem avisos";
        }
        HDetailText.Text = detail;
        HDetailText.Visibility = Visibility.Visible;

        VStateText.Text = session.ShortStateLabel;
        VProjectText.Text = string.IsNullOrWhiteSpace(session.ProjectName) ? session.ProviderLabel : session.ProjectName;

        bool showCount = badgeCount > 1 && isWin11;
        HCountBadge.Visibility = showCount ? Visibility.Visible : Visibility.Collapsed;
        VCountBadge.Visibility = showCount ? Visibility.Visible : Visibility.Collapsed;
        if (showCount)
        {
            var badge = $"+{badgeCount - 1}";
            HCountText.Text = badge;
            VCountText.Text = badge;
        }
    }

    private void ApplyOrientationLayout(bool vertical)
    {
        HorizontalLayout.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        VerticalLayout.Visibility = vertical ? Visibility.Visible : Visibility.Collapsed;
        HorizontalMascot.Animate = !vertical;
        VerticalMascot.Animate = vertical;
    }

    private void ApplyTheme(ShellThemeSnapshot theme)
    {
        HorizontalMascot.ApplyTheme(theme.IsDark, theme.AccentColor);
        VerticalMascot.ApplyTheme(theme.IsDark, theme.AccentColor);
        IslandSurface.CornerRadius = theme.IslandCornerRadius;
        UpdateSurfaceAppearance(theme);
    }

    private void UpdateSurfaceAppearance(ShellThemeSnapshot? themeOverride = null)
    {
        var theme = themeOverride ?? _theme.Current;
        var providerColor = ThemeService.GetProviderColor(_currentSession.Provider, theme.IsDark);
        bool isWin10 = !theme.IsWindows11;

        var indicatorColor = _currentSession.State switch
        {
            AgentState.WaitingInput => MediaColor.FromRgb(0xFF, 0xB9, 0x00),
            AgentState.Error => MediaColor.FromRgb(0xE8, 0x11, 0x23),
            AgentState.Done => MediaColor.FromRgb(0x16, 0xC6, 0x0C),
            _ => isWin10 && _currentSession.Provider == ProviderKind.Ide ? theme.AccentColor : providerColor
        };

        ProgressBar.Background = FrozenBrush(indicatorColor);
        ProgressTrack.Margin = isWin10 ? new Thickness(0) : new Thickness(8, 0, 8, 0.5);
        ProgressBar.CornerRadius = isWin10 ? new CornerRadius(0) : new CornerRadius(1);

        bool isWorking = _currentSession.IsActiveWork;
        bool isAttention = _currentSession.IsUrgentAlert;
        bool isDone = _currentSession.State == AgentState.Done;
        bool isPeeking = IsCurrentlyPeeking(_currentSession);

        bool opaqueWin10Cover = isWin10 && _settings.Current.CoverWeatherWidget;
        var baseTaskbar = _currentGeometry.SampledTaskbarColor ?? theme.TaskbarSurface;

        if (_isHovered || _isFlyoutOpen)
        {
            IslandSurface.Background = FrozenBrush(theme.IslandHoverBackground);
            IslandSurface.BorderBrush = isWin10 ? System.Windows.Media.Brushes.Transparent : FrozenBrush(theme.IslandBorder);
        }
        else if (isAttention)
        {
            var tintColor = _currentSession.State == AgentState.Error
                ? MediaColor.FromRgb(0xE8, 0x11, 0x23)
                : MediaColor.FromRgb(0xFF, 0xB9, 0x00);
            if (opaqueWin10Cover)
            {
                IslandSurface.Background = FrozenBrush(BlendColor(baseTaskbar, tintColor, theme.IsDark ? 0.24 : 0.18));
                IslandSurface.BorderBrush = System.Windows.Media.Brushes.Transparent;
            }
            else
            {
                var tintAlpha = theme.IsDark ? (byte)0x26 : (byte)0x1A;
                IslandSurface.Background = FrozenBrush(MediaColor.FromArgb(tintAlpha, tintColor.R, tintColor.G, tintColor.B));
                IslandSurface.BorderBrush = FrozenBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x88 : (byte)0x66, tintColor.R, tintColor.G, tintColor.B));
            }
        }
        else if (isWorking || isPeeking)
        {
            IslandSurface.Background = FrozenBrush(opaqueWin10Cover
                ? BlendColor(baseTaskbar, theme.IsDark ? MediaColor.FromRgb(0xFF, 0xFF, 0xFF) : MediaColor.FromRgb(0x00, 0x00, 0x00), 0.06)
                : theme.IslandActiveBackground);
            IslandSurface.BorderBrush = isWin10 ? System.Windows.Media.Brushes.Transparent : FrozenBrush(theme.IslandBorder);
        }
        else
        {
            IslandSurface.Background = FrozenBrush(opaqueWin10Cover ? baseTaskbar : theme.IslandIdleBackground);
            IslandSurface.BorderBrush = System.Windows.Media.Brushes.Transparent;
        }

        // Signature Windows 10 bottom taskbar accent indicator line
        if (isWin10 && !_currentGeometry.IsVertical && !isWorking)
        {
            Win10BottomBar.Visibility = Visibility.Visible;
            Win10BottomBar.Background = FrozenBrush(indicatorColor);
            if (_isHovered || _isFlyoutOpen || isAttention || isPeeking || isDone)
            {
                Win10BottomBar.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
                Win10BottomBar.Width = double.NaN;
            }
            else
            {
                Win10BottomBar.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                Win10BottomBar.Width = 34;
            }
        }
        else
        {
            Win10BottomBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyBounds(bool animate)
    {
        double desiredLength = ComputeDesiredLength(_currentSession, _currentGeometry.IsVertical);
        var bounds = _anchor.ComputeIslandBoundsDip(
            _currentGeometry,
            _settings.Current.PositionMode,
            _theme.Current.IsWindows11,
            desiredLength,
            _settings.Current.ManualOffsetX,
            _settings.Current.ManualOffsetY,
            _settings.Current.CoverWeatherWidget);

        _targetBoundsDip = bounds;

        if (!animate || !IsLoaded || _hwnd == nint.Zero)
        {
            StopMorph();
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
            return;
        }

        var current = new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
        if (Math.Abs(current.Left - bounds.Left) < 0.8 && Math.Abs(current.Top - bounds.Top) < 0.8
            && Math.Abs(current.Width - bounds.Width) < 0.8 && Math.Abs(current.Height - bounds.Height) < 0.8)
        {
            StopMorph();
            return;
        }

        // Atomic per-frame SetWindowPos morph: eliminates Left/Width right-edge jitter & WPF property locks!
        _morphStartDip = current;
        _morphStartTicks = Stopwatch.GetTimestamp();
        if (!_isMorphing)
        {
            _isMorphing = true;
            CompositionTarget.Rendering += OnMorphFrame;
        }
    }

    private void OnMorphFrame(object? sender, EventArgs e)
    {
        if (!_isMorphing || _hwnd == nint.Zero)
        {
            StopMorph();
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - _morphStartTicks) * 1000.0 / Stopwatch.Frequency;
        double rawT = Math.Clamp(elapsedMs / MorphDurationMs, 0.0, 1.0);
        // Fluent 2 Fast-Out Slow-In quartic ease
        double t = 1.0 - Math.Pow(1.0 - rawT, 4.0);

        double l = _morphStartDip.Left + (_targetBoundsDip.Left - _morphStartDip.Left) * t;
        double top = _morphStartDip.Top + (_targetBoundsDip.Top - _morphStartDip.Top) * t;
        double w = _morphStartDip.Width + (_targetBoundsDip.Width - _morphStartDip.Width) * t;
        double h = _morphStartDip.Height + (_targetBoundsDip.Height - _morphStartDip.Height) * t;

        double scale = _currentGeometry.DpiScale > 0 ? _currentGeometry.DpiScale : 1.0;
        Win32Native.SetWindowPos(
            _hwnd,
            nint.Zero,
            (int)Math.Round(l * scale),
            (int)Math.Round(top * scale),
            (int)Math.Round(w * scale),
            (int)Math.Round(h * scale),
            Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);

        if (rawT >= 1.0)
        {
            StopMorph();
            Left = _targetBoundsDip.Left;
            Top = _targetBoundsDip.Top;
            Width = _targetBoundsDip.Width;
            Height = _targetBoundsDip.Height;
        }
    }

    private void StopMorph()
    {
        if (_isMorphing)
        {
            _isMorphing = false;
            CompositionTarget.Rendering -= OnMorphFrame;
        }
    }

    private bool IsCurrentlyPeeking(AgentSession session)
        => session.State == AgentState.Done
           && session.PeekUntilUtc.HasValue
           && DateTimeOffset.UtcNow < session.PeekUntilUtc.Value;

    /// <summary>
    /// Apple Dynamic Island + Calm Technology 3-tier sizing:
    /// stays compact when quiet, expands ONLY during active work, urgent approval/error, or brief 3.5s completion peek.
    /// </summary>
    private double ComputeDesiredLength(AgentSession session, bool vertical, bool forcePeekPreview = false)
    {
        bool isUrgent = session.IsUrgentAlert;
        bool isWorking = session.IsActiveWork;
        bool isPeeking = forcePeekPreview || IsCurrentlyPeeking(session);

        if (!vertical)
        {
            if (isUrgent) return 268;
            if (isWorking) return _sessionCount > 1 ? 258 : 242;
            if (isPeeking) return 244;
            if (session.State == AgentState.Done) return 154; // Calm compact badged pill after peek collapses!
            return _sessionCount > 1 ? 156 : 136;             // Minimal calm idle footprint
        }
        else
        {
            if (isUrgent || isWorking) return 96;
            if (isPeeking) return 90;
            return 74;
        }
    }

    private static void AnimateOpacity(UIElement el, double target, int ms)
    {
        double from = el.Opacity;
        if (Math.Abs(from - target) < 0.01)
        {
            el.BeginAnimation(OpacityProperty, null);
            el.Opacity = target;
            return;
        }

        // Set base value first + FillBehavior.Stop so Opacity is never permanently locked!
        el.Opacity = target;
        var anim = new DoubleAnimation(from, target, new Duration(TimeSpan.FromMilliseconds(ms)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        el.BeginAnimation(OpacityProperty, anim);
    }

    private void OnShimmerTick(object? sender, EventArgs e)
    {
        double trackW = Math.Max(34, ActualWidth - (_theme.Current.IsWindows11 ? 16 : 0));
        double barW = Math.Clamp(trackW * 0.42, 18, 68);
        ProgressBar.Width = barW;
        _shimmerPos += Math.Max(2.2, trackW * 0.025);
        if (_shimmerPos > trackW + 10)
            _shimmerPos = -barW - 4;
        ProgressTransform.X = _shimmerPos;
        UpdateElapsedLabel();
    }

    private void OnIslandMouseEnter(object sender, MouseEventArgs e)
    {
        _isHovered = true;
        UpdateSurfaceAppearance();

        if (_settings.Current.OpenOnHover && !_isFlyoutOpen && !_requireMouseExitBeforeHoverOpen
            && Environment.TickCount64 >= _suppressHoverUntilMs)
        {
            Win32Native.GetCursorPos(out _hoverAnchorCursor);
            _hoverOpenTimer.Stop();
            _hoverOpenTimer.Start();
            _hoverVelocityTimer.Start();
        }
    }

    private void OnIslandMouseLeave(object sender, MouseEventArgs e)
    {
        _isHovered = false;
        _requireMouseExitBeforeHoverOpen = false;
        _hoverOpenTimer.Stop();
        _hoverVelocityTimer.Stop();
        UpdateSurfaceAppearance();
        IslandHoverExited?.Invoke();
    }

    private void VerifyHoverStateFromCursor()
    {
        if (_hwnd == nint.Zero) return;
        if (Win32Native.GetCursorPos(out var pt) && Win32Native.GetWindowRect(_hwnd, out var r))
        {
            _isHovered = pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
            if (!_isHovered) _requireMouseExitBeforeHoverOpen = false;
        }
    }

    private void OnIslandMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        SuppressHoverTemporarily();

        bool manualAllowed = _settings.Current.PositionMode == IslandPositionMode.Manual
            || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        if (manualAllowed)
        {
            StopMorph();
            _isDraggingManual = true;
            Win32Native.GetCursorPos(out var pt);
            _dragStartScreenPx = new MediaPoint(pt.X, pt.Y);
            _dragStartOffsetX = Left - (_currentGeometry.TaskbarRectPx.Left / Math.Max(1.0, _currentGeometry.DpiScale));
            _dragStartOffsetY = Top - (_currentGeometry.TaskbarRectPx.Top / Math.Max(1.0, _currentGeometry.DpiScale));
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2 && _currentSession.WindowHandle != nint.Zero)
        {
            Win32Native.FocusWindow(_currentSession.WindowHandle);
            _sessions.MarkSessionFocused(_currentSession.Id);
            if (_isFlyoutOpen) IslandClicked?.Invoke();
            e.Handled = true;
            return;
        }

        // Single click toggles immediately with zero bounce (protected by MA_NOACTIVATE + Flyout cooldown)
        e.Handled = true;
        IslandClicked?.Invoke();
    }

    private void OnIslandMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingManual) return;
        Win32Native.GetCursorPos(out var pt);
        double scale = Math.Max(1.0, _currentGeometry.DpiScale);
        double dx = (pt.X - _dragStartScreenPx.X) / scale;
        double dy = (pt.Y - _dragStartScreenPx.Y) / scale;

        if (!_currentGeometry.IsVertical)
        {
            _settings.Current.PositionMode = IslandPositionMode.Manual;
            _settings.Current.ManualOffsetX = Math.Max(4, _dragStartOffsetX + dx);
        }
        else
        {
            _settings.Current.PositionMode = IslandPositionMode.Manual;
            _settings.Current.ManualOffsetY = Math.Max(4, _dragStartOffsetY + dy);
        }
        ApplyBounds(animate: false);
    }

    private void OnIslandMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingManual) return;
        _isDraggingManual = false;
        ReleaseMouseCapture();

        Win32Native.GetCursorPos(out var pt);
        double moved = Math.Abs(pt.X - _dragStartScreenPx.X) + Math.Abs(pt.Y - _dragStartScreenPx.Y);
        if (moved < 5)
            IslandClicked?.Invoke();
        else
            _settings.Save(notify: false);
    }

    private void OnIslandMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _currentSession.IsActionableAlert)
        {
            _sessions.DismissSession(_currentSession.Id);
            e.Handled = true;
        }
    }

    private void OnIslandMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _sessions.CycleSelection(e.Delta > 0 ? -1 : 1);
    }

    private static SolidColorBrush FrozenBrush(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static MediaColor BlendColor(MediaColor a, MediaColor b, double ratio) => MediaColor.FromRgb(
        (byte)Math.Clamp(a.R + (b.R - a.R) * ratio, 0, 255),
        (byte)Math.Clamp(a.G + (b.G - a.G) * ratio, 0, 255),
        (byte)Math.Clamp(a.B + (b.B - a.B) * ratio, 0, 255));

    private void CleanupHooks()
    {
        StopMorph();
        _anchorGuardianTimer.Stop();
        _shimmerTimer.Stop();
        _hoverOpenTimer.Stop();
        _hoverVelocityTimer.Stop();
        _peekCollapseTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        if (_winEventHook != nint.Zero)
        {
            Win32Native.UnhookWinEvent(_winEventHook);
            _winEventHook = nint.Zero;
        }
    }
}
