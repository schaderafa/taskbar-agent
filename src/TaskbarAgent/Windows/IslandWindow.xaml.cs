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
    private readonly DispatcherTimer _shimmerTimer;
    private readonly DispatcherTimer _anchorGuardianTimer;

    private nint _hwnd;
    private nint _winEventHook;
    private Win32Native.WinEventDelegate? _winEventDelegate;

    private TaskbarGeometry _currentGeometry = new();
    private AgentSession _currentSession = new();
    private int _sessionCount = 1;
    private bool _isHovered;
    private bool _isFlyoutOpen;
    private bool _isDraggingManual;
    private MediaPoint _dragStartScreenPx;
    private double _dragStartOffsetX;
    private double _dragStartOffsetY;
    private double _shimmerPos = -70;
    private bool _userHidden;

    public event Action? IslandClicked;
    public event Action? IslandHoverTriggered;
    public event Action? ContextMenuRequested;

    public TaskbarGeometry CurrentGeometry => _currentGeometry;
    public Rect CurrentIslandRectDip => new(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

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

        _hoverOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _hoverOpenTimer.Tick += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            if (_isHovered && !_isFlyoutOpen && _settings.Current.OpenOnHover && !_isDraggingManual)
                IslandHoverTriggered?.Invoke();
        };

        _shimmerTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(28) };
        _shimmerTimer.Tick += OnShimmerTick;

        _anchorGuardianTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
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
        MouseLeftButtonDown += OnIslandMouseLeftDown;
        MouseMove += OnIslandMouseMove;
        MouseLeftButtonUp += OnIslandMouseLeftUp;
        MouseRightButtonUp += (_, _) => ContextMenuRequested?.Invoke();
        MouseDown += OnIslandMouseDown;
        MouseWheel += OnIslandMouseWheel;

        _theme.ThemeChanged += t => Dispatcher.BeginInvoke(() => ApplyTheme(t));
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
        UpdateSurfaceAppearance();
    }

    public void ToggleVisibility()
    {
        _userHidden = !_userHidden;
        Visibility = _userHidden ? Visibility.Hidden : Visibility.Visible;
        if (!_userHidden) RepositionImmediately();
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

        double targetLen = ComputeDesiredLength(session, vertical);
        if (!vertical)
        {
            Width = targetLen;
            Height = theme.IsWindows11 ? 40 : 40;
        }
        else
        {
            Width = theme.IsWindows11 ? 58 : 62;
            Height = targetLen;
        }

        if (session.State is AgentState.Working or AgentState.Thinking or AgentState.RunningTool)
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
        _currentGeometry = _anchor.QueryTaskbarGeometry();
        ApplyOrientationLayout(_currentGeometry.IsVertical);
        ApplyBounds(animate: false);
        if (_hwnd != nint.Zero && !_userHidden && Visibility == Visibility.Visible)
            _anchor.EnsureAboveTaskbar(_hwnd, _currentGeometry.TaskbarHandle);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.ApplyToolWindowStyles(_hwnd, noActivate: true);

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
                Visibility = Visibility.Hidden;
            return;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

        bool orientationChanged = geo.IsVertical != _currentGeometry.IsVertical
            || geo.Edge != _currentGeometry.Edge
            || Math.Abs(geo.TaskbarRectPx.Width - _currentGeometry.TaskbarRectPx.Width) > 2
            || Math.Abs(geo.TaskbarRectPx.Height - _currentGeometry.TaskbarRectPx.Height) > 2
            || Math.Abs(geo.TaskbarRectPx.Left - _currentGeometry.TaskbarRectPx.Left) > 2
            || Math.Abs(geo.TaskbarRectPx.Top - _currentGeometry.TaskbarRectPx.Top) > 2
            || Math.Abs(geo.TrayRectPx.Left - _currentGeometry.TrayRectPx.Left) > 4
            || Math.Abs(geo.TrayRectPx.Top - _currentGeometry.TrayRectPx.Top) > 4;

        _currentGeometry = geo;

        if (orientationChanged && !_isDraggingManual)
        {
            ApplyOrientationLayout(geo.IsVertical);
            ApplyBounds(animate: false);
        }

        if (_hwnd != nint.Zero)
            _anchor.EnsureAboveTaskbar(_hwnd, geo.TaskbarHandle);
    }

    private void UpdateFromSessions()
    {
        var all = _sessions.GetSessions();
        int unreadAlerts = _sessions.GetUnreadNotificationCount();
        _sessionCount = unreadAlerts > 0 ? unreadAlerts : all.Count;
        _currentSession = _sessions.GetPrimarySession();

        RenderSessionText(_currentSession, _sessionCount);
        UpdateSurfaceAppearance();
        ApplyBounds(animate: true);

        bool isWorking = _currentSession.State is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
        if (isWorking)
        {
            UpdateElapsedLabel();
            AnimateOpacity(ProgressTrack, 0.95, 180);
            if (!_shimmerTimer.IsEnabled) _shimmerTimer.Start();
        }
        else
        {
            HElapsedText.Visibility = Visibility.Collapsed;
            AnimateOpacity(ProgressTrack, 0.0, 220);
            _shimmerTimer.Stop();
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
        HElapsedText.Text = elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:D2}s"
            : $"{Math.Max(1, (int)elapsed.TotalSeconds)}s";
        HElapsedText.Visibility = Visibility.Visible;
    }

    private void RenderSessionText(AgentSession session, int totalCount, bool? isWin11Override = null)
    {
        bool isWin11 = isWin11Override ?? _theme.Current.IsWindows11;

        HorizontalMascot.Provider = session.Provider;
        HorizontalMascot.AgentState = session.State;
        HorizontalMascot.BadgeCount = !isWin11 && totalCount > 1 ? totalCount : 0;

        VerticalMascot.Provider = session.Provider;
        VerticalMascot.AgentState = session.State;
        VerticalMascot.BadgeCount = !isWin11 && totalCount > 1 ? totalCount : 0;

        HHeadlineText.Text = string.IsNullOrWhiteSpace(session.Headline) ? session.ShortStateLabel : session.Headline;

        var detail = string.IsNullOrWhiteSpace(session.Detail) ? session.ProjectName : session.Detail;
        if (string.IsNullOrWhiteSpace(detail)) detail = "Aguardando prompt";
        HDetailText.Text = detail;

        VStateText.Text = session.ShortStateLabel;
        VProjectText.Text = string.IsNullOrWhiteSpace(session.ProjectName) ? session.ProviderLabel : session.ProjectName;

        // On Windows 10 the circular corner badge on the mascot shows the count; on Win11 show the subtle +N chip
        bool showCount = totalCount > 1 && isWin11;
        HCountBadge.Visibility = showCount ? Visibility.Visible : Visibility.Collapsed;
        VCountBadge.Visibility = showCount ? Visibility.Visible : Visibility.Collapsed;
        if (showCount)
        {
            var badge = $"+{totalCount - 1}";
            HCountText.Text = badge;
            VCountText.Text = badge;
        }
    }

    private void ApplyOrientationLayout(bool vertical)
    {
        HorizontalLayout.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        VerticalLayout.Visibility = vertical ? Visibility.Visible : Visibility.Collapsed;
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

        ProgressBar.Background = new SolidColorBrush(indicatorColor);
        ProgressTrack.Margin = isWin10 ? new Thickness(0) : new Thickness(8, 0, 8, 0.5);
        ProgressBar.CornerRadius = isWin10 ? new CornerRadius(0) : new CornerRadius(1);

        bool isWorking = _currentSession.State is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
        bool isAttention = _currentSession.State is AgentState.WaitingInput or AgentState.Error;
        bool isDone = _currentSession.State == AgentState.Done;

        // Opaque sampled taskbar backdrop on Windows 10 cleanly hides News & Interests behind the widget
        bool opaqueWin10Cover = isWin10 && _settings.Current.CoverWeatherWidget;
        var baseTaskbar = _currentGeometry.SampledTaskbarColor ?? theme.TaskbarSurface;

        if (_isHovered || _isFlyoutOpen)
        {
            IslandSurface.Background = new SolidColorBrush(theme.IslandHoverBackground);
            IslandSurface.BorderBrush = isWin10 ? System.Windows.Media.Brushes.Transparent : new SolidColorBrush(theme.IslandBorder);
        }
        else if (isAttention)
        {
            var tintColor = _currentSession.State == AgentState.Error
                ? MediaColor.FromRgb(0xE8, 0x11, 0x23)
                : MediaColor.FromRgb(0xFF, 0xB9, 0x00);
            if (opaqueWin10Cover)
            {
                var blended = BlendColor(baseTaskbar, tintColor, theme.IsDark ? 0.24 : 0.18);
                IslandSurface.Background = new SolidColorBrush(blended);
                IslandSurface.BorderBrush = System.Windows.Media.Brushes.Transparent;
            }
            else
            {
                var tintAlpha = theme.IsDark ? (byte)0x26 : (byte)0x1A;
                IslandSurface.Background = new SolidColorBrush(MediaColor.FromArgb(tintAlpha, tintColor.R, tintColor.G, tintColor.B));
                IslandSurface.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x88 : (byte)0x66, tintColor.R, tintColor.G, tintColor.B));
            }
        }
        else if (isWorking || isDone)
        {
            IslandSurface.Background = new SolidColorBrush(opaqueWin10Cover
                ? BlendColor(baseTaskbar, theme.IsDark ? MediaColor.FromRgb(0xFF, 0xFF, 0xFF) : MediaColor.FromRgb(0x00, 0x00, 0x00), 0.06)
                : theme.IslandActiveBackground);
            IslandSurface.BorderBrush = isWin10 ? System.Windows.Media.Brushes.Transparent : new SolidColorBrush(theme.IslandBorder);
        }
        else
        {
            IslandSurface.Background = new SolidColorBrush(opaqueWin10Cover ? baseTaskbar : theme.IslandIdleBackground);
            IslandSurface.BorderBrush = System.Windows.Media.Brushes.Transparent;
        }

        // Signature Windows 10 taskbar bottom accent indicator line
        if (isWin10 && !_currentGeometry.IsVertical && !isWorking)
        {
            Win10BottomBar.Visibility = Visibility.Visible;
            Win10BottomBar.Background = new SolidColorBrush(indicatorColor);
            if (_isHovered || _isFlyoutOpen || isAttention)
            {
                Win10BottomBar.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
                Win10BottomBar.Width = double.NaN;
            }
            else
            {
                Win10BottomBar.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                Win10BottomBar.Width = isDone ? 112 : 44;
            }
        }
        else
        {
            Win10BottomBar.Visibility = Visibility.Collapsed;
        }
    }

    private static MediaColor BlendColor(MediaColor a, MediaColor b, double ratio) => MediaColor.FromRgb(
        (byte)Math.Clamp(a.R + (b.R - a.R) * ratio, 0, 255),
        (byte)Math.Clamp(a.G + (b.G - a.G) * ratio, 0, 255),
        (byte)Math.Clamp(a.B + (b.B - a.B) * ratio, 0, 255));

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

        if (!animate || !IsLoaded)
        {
            BeginAnimation(LeftProperty, null);
            BeginAnimation(TopProperty, null);
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
            return;
        }

        // Smooth Dynamic Island spring-like ease-out morph
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(250);

        AnimateDouble(LeftProperty, bounds.Left, dur, ease);
        AnimateDouble(TopProperty, bounds.Top, dur, ease);
        AnimateDouble(WidthProperty, bounds.Width, dur, ease);
        AnimateDouble(HeightProperty, bounds.Height, dur, ease);
    }

    private double ComputeDesiredLength(AgentSession session, bool vertical)
    {
        bool expanded = session.State is AgentState.Working or AgentState.Thinking or AgentState.RunningTool or AgentState.WaitingInput or AgentState.Error or AgentState.Done;

        if (!vertical)
        {
            if (expanded) return _sessionCount > 1 ? 286 : 264;
            return _sessionCount > 1 ? 236 : 216;
        }
        else
        {
            if (expanded) return _sessionCount > 1 ? 104 : 92;
            return _sessionCount > 1 ? 92 : 78;
        }
    }

    private void AnimateDouble(DependencyProperty prop, double target, TimeSpan duration, IEasingFunction ease)
    {
        var current = (double)GetValue(prop);
        if (double.IsNaN(current) || Math.Abs(current - target) < 0.5)
        {
            BeginAnimation(prop, null);
            SetValue(prop, target);
            return;
        }

        var anim = new DoubleAnimation(current, target, new Duration(duration))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) => SetValue(prop, target);
        BeginAnimation(prop, anim);
    }

    private static void AnimateOpacity(UIElement el, double target, int ms)
    {
        var anim = new DoubleAnimation(target, new Duration(TimeSpan.FromMilliseconds(ms)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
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
        if (_settings.Current.OpenOnHover && !_isFlyoutOpen)
            _hoverOpenTimer.Start();
    }

    private void OnIslandMouseLeave(object sender, MouseEventArgs e)
    {
        _isHovered = false;
        _hoverOpenTimer.Stop();
        UpdateSurfaceAppearance();
    }

    private void OnIslandMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        _hoverOpenTimer.Stop();

        bool manualAllowed = _settings.Current.PositionMode == IslandPositionMode.Manual
            || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        if (manualAllowed)
        {
            _isDraggingManual = true;
            Win32Native.GetCursorPos(out var pt);
            _dragStartScreenPx = new MediaPoint(pt.X, pt.Y);
            _dragStartOffsetX = Left - (_currentGeometry.TaskbarRectPx.Left / Math.Max(1.0, _currentGeometry.DpiScale));
            _dragStartOffsetY = Top - (_currentGeometry.TaskbarRectPx.Top / Math.Max(1.0, _currentGeometry.DpiScale));
            CaptureMouse();
            return;
        }

        if (e.ClickCount == 2 && _currentSession.WindowHandle != nint.Zero)
        {
            Win32Native.FocusWindow(_currentSession.WindowHandle);
            _sessions.MarkSessionFocused(_currentSession.Id);
            return;
        }

        IslandClicked?.Invoke();
    }

    private void OnIslandMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Middle-click quickly dismisses a completed/error alert right from the taskbar
        if (e.ChangedButton == MouseButton.Middle && _currentSession.IsActionableAlert)
        {
            _sessions.DismissSession(_currentSession.Id);
            e.Handled = true;
        }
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

    private void OnIslandMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _sessions.CycleSelection(e.Delta > 0 ? -1 : 1);
    }

    private void CleanupHooks()
    {
        _anchorGuardianTimer.Stop();
        _shimmerTimer.Stop();
        _hoverOpenTimer.Stop();
        if (_winEventHook != nint.Zero)
        {
            Win32Native.UnhookWinEvent(_winEventHook);
            _winEventHook = nint.Zero;
        }
    }
}
