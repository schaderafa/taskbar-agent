using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaskbarAgent.Controls;
using TaskbarAgent.Models;
using TaskbarAgent.Native;
using TaskbarAgent.Services;
using Forms = System.Windows.Forms;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using MediaSize = System.Windows.Size;
using Orientation = System.Windows.Controls.Orientation;
using WpfButton = System.Windows.Controls.Button;
using WpfClipboard = System.Windows.Clipboard;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfPath = System.Windows.Shapes.Path;
using WpfRadioButton = System.Windows.Controls.RadioButton;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace TaskbarAgent.Windows;

public partial class FlyoutWindow : Window
{
    private enum ToastKind { Success, Info, Error }

    private readonly SettingsService _settings;
    private readonly ThemeService _theme;
    private readonly TaskbarAnchorService _anchor;
    private readonly SessionMonitorService _sessions;
    private readonly ToolLauncherService _launcher;
    private readonly ChatRunnerService _chat;
    private readonly HookManagerService _hooks;
    private readonly NotificationReplacementService _notifications;
    private readonly UpdateService _updates;
    private bool _updateCheckInFlight;

    private readonly DispatcherTimer _hoverCloseTimer;
    private readonly DispatcherTimer _toastTimer;

    private ChatThread? _activeThread;
    private ShellThemeSnapshot? _themeOverride;
    private TaskbarGeometry? _lastGeo;
    private Rect _lastIslandRectDip;
    private bool _suppressSelectionEvents;
    private bool _suppressAutoHide;
    private bool _isOpen;
    private bool _openedByHover;
    private int _activeViewIndex; // 0 = Main feed, 1 = Chat, 2 = Ferramentas, 3 = Configurações
    private nint _hwnd;
    private long _lastDeactivatedHideTickMs;
    private string _lastRenderedSessionsSig = string.Empty;
    private bool _toolsRefreshInFlight;
    private bool _isSnapshotPreview;

    // In-place streaming tracking (eliminates full-tree rebuild flicker during streaming)
    private string? _streamingMessageId;
    private WpfTextBox? _streamingBodyBox;
    private TextBlock? _streamingHeaderText;

    // Inline toast action callback (e.g., Undo thread/project removal)
    private Action? _toastAction;

    private ShellThemeSnapshot ActiveTheme => _themeOverride ?? _theme.Current;

    public event Action<bool>? OpenStateChanged;
    public event Action? RealignRequested;
    public event Action? RestartForUpdateRequested;
    public Func<bool>? IsTriggerHovered { get; set; }

    public bool IsFlyoutOpen => _isOpen;
    public bool IsOpenedByHover => _openedByHover;
    public bool IsSettingsOpen => _activeViewIndex == 3;
    public bool IsChatTabVisible => ChatToggleBtn.Visibility == Visibility.Visible;

    public bool WasJustDismissedByDeactivation(int cooldownMs = 320)
        => (Environment.TickCount64 - _lastDeactivatedHideTickMs) <= cooldownMs;

    public FlyoutWindow(
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions,
        ToolLauncherService launcher,
        ChatRunnerService chat,
        HookManagerService hooks,
        NotificationReplacementService? notifications = null,
        UpdateService? updates = null)
    {
        InitializeComponent();
        _settings = settings;
        _theme = theme;
        _anchor = anchor;
        _sessions = sessions;
        _launcher = launcher;
        _chat = chat;
        _hooks = hooks;
        _notifications = notifications ?? new NotificationReplacementService(settings.DataDirectory);
        _updates = updates ?? new UpdateService(settings);
        _updates.UpdateAvailabilityChanged += _ => Dispatcher.BeginInvoke(() =>
        {
            UpdateSettingsHookIndicator();
            if (_isOpen && _activeViewIndex == 3) RefreshUpdateStatusUi();
        });

        // NN/g hover-exit grace period (380ms) so hover-opened previews never stick open
        _hoverCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _hoverCloseTimer.Tick += (_, _) =>
        {
            _hoverCloseTimer.Stop();
            if (_isOpen && _openedByHover && !IsMouseOver && !(IsTriggerHovered?.Invoke() ?? false))
                HideFlyout();
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _toastTimer.Tick += (_, _) => HideToast();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.ApplyToolWindowStyles(_hwnd, noActivate: false);
            ApplyDwm(ActiveTheme);
        };

        Deactivated += (_, _) =>
        {
            if (_isOpen && !_suppressAutoHide)
            {
                _lastDeactivatedHideTickMs = Environment.TickCount64;
                HideFlyout();
            }
        };

        MouseEnter += (_, _) => _hoverCloseTimer.Stop();
        MouseLeave += (_, _) =>
        {
            if (_isOpen && _openedByHover)
                _hoverCloseTimer.Start();
        };
        PreviewMouseDown += (_, _) =>
        {
            // Interacting inside a hover-preview promotes it to interactive pinned flyout
            if (_openedByHover)
            {
                _openedByHover = false;
                _hoverCloseTimer.Stop();
                Activate();
            }
        };

        PreviewKeyDown += OnFlyoutPreviewKeyDown;

        _theme.ThemeChanged += t => Dispatcher.BeginInvoke(() =>
        {
            ApplyDwm(t);
            if (_isOpen)
            {
                RefreshCurrentVisibleTab(force: true);
                UpdateAdaptiveSizeAndPosition();
            }
        });
        _sessions.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (!_isOpen) return;
            RefreshProjectPicker();
            RefreshLiveViews(force: false);
        });
        _chat.ThreadsChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isOpen && ChatView.Visibility == Visibility.Visible)
                RefreshChatView();
        });
    }

    public void HandleEscapeKey()
    {
        if (InlineToastBorder.Visibility == Visibility.Visible)
        {
            HideToast();
            return;
        }

        if (_activeViewIndex != 0)
        {
            SelectTab(0, refreshNow: true);
        }
        else
        {
            HideFlyout();
        }
    }

    public void NotifyTriggerHoverExited()
    {
        if (_isOpen && _openedByHover && !IsMouseOver)
        {
            _hoverCloseTimer.Stop();
            _hoverCloseTimer.Start();
        }
    }

    /// <summary>
    /// Pre-creates the Win32 HWND + DWM backdrop off-screen at idle startup so even the
    /// very first user click opens the flyout instantaneously (&lt; 40ms).
    /// </summary>
    public void PrewarmHandle()
    {
        if (_hwnd != nint.Zero) return;
        try
        {
            _ = new WindowInteropHelper(this).EnsureHandle();
            SyncChatTabVisibility();
            RefreshProjectPicker();
            RefreshCurrentVisibleTab(force: false);
        }
        catch { }
    }

    /// <summary>
    /// Simulates deactivation hide (used by automated E2E tests to verify bounce resistance).
    /// </summary>
    public void SimulateDeactivatedHide()
    {
        if (_isOpen && !_suppressAutoHide)
        {
            _lastDeactivatedHideTickMs = Environment.TickCount64;
            HideFlyout();
        }
    }

    public void ShowAnchored(TaskbarGeometry geo, Rect islandRectDip, int? selectTab = null, bool openedByHover = false)
    {
        _lastGeo = geo;
        _lastIslandRectDip = islandRectDip;
        _hoverCloseTimer.Stop();

        bool wasAlreadyOpen = _isOpen;
        _openedByHover = openedByHover && !wasAlreadyOpen;

        SyncChatTabVisibility();

        if (selectTab.HasValue)
            SelectTab(selectTab.Value, refreshNow: false);

        // Fast lazy refresh: ONLY refresh the visible tab + lightweight project picker (<15ms, zero UI freeze!)
        RefreshProjectPicker();
        RefreshCurrentVisibleTab(force: false);
        UpdateAdaptiveSizeAndPosition();

        _isOpen = true;
        OpenStateChanged?.Invoke(true);

        if (wasAlreadyOpen)
        {
            if (!openedByHover) Activate();
            if (ChatView.Visibility == Visibility.Visible) ChatInputBox.Focus();
            return;
        }

        // Fluent 2 Motion: 175ms Fast-Out Slow-In enter, FillBehavior.Stop (zero HoldEnd lock & zero 1-frame flash!)
        double startX = geo.Edge == TaskbarEdge.Left ? -10 : (geo.Edge == TaskbarEdge.Right ? 10 : 0);
        double startY = geo.Edge == TaskbarEdge.Top ? -10 : (geo.Edge == TaskbarEdge.Bottom ? 10 : 0);

        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        OuterShell.BeginAnimation(OpacityProperty, null);

        SlideTransform.X = 0;
        SlideTransform.Y = 0;
        OuterShell.Opacity = 1.0;

        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(175));
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startX, 0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        OuterShell.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });

        // Honor non-focus-stealing hover preview
        ShowActivated = !openedByHover;
        Show();
        if (!openedByHover)
        {
            Activate();
            if (ChatView.Visibility == Visibility.Visible)
                ChatInputBox.Focus();
        }
    }

    public void HideFlyout()
    {
        _hoverCloseTimer.Stop();
        if (!_isOpen) return;
        _isOpen = false;
        _openedByHover = false;

        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        OuterShell.BeginAnimation(OpacityProperty, null);

        Hide();
        OpenStateChanged?.Invoke(false);
    }

    public void SelectTab(int tabIndex, bool refreshNow = true)
    {
        SyncChatTabVisibility();
        if (tabIndex == 1 && !IsChatTabVisible)
            tabIndex = 0;

        _activeViewIndex = Math.Clamp(tabIndex, 0, 3);
        UpdateVisibleTab(refreshNow);
    }

    public void PrepareForSnapshot(
        int tabIndex,
        ShellThemeSnapshot theme,
        ChatThread? previewThread = null,
        string? toastText = null)
    {
        _isSnapshotPreview = true;
        _themeOverride = theme;
        _lastGeo = new TaskbarGeometry
        {
            Edge = TaskbarEdge.Bottom,
            TaskbarRectPx = new Rect(0, 1032, 1920, 48),
            MonitorBoundsPx = new Rect(0, 0, 1920, 1080),
            DpiScale = 1.0
        };
        _lastIslandRectDip = new Rect(1500, 1032, 220, 40);

        ApplyDwm(theme);
        if (previewThread is not null)
            _activeThread = previewThread;

        RefreshProjectPicker();
        SelectTab(tabIndex, refreshNow: true);

        if (previewThread is not null && tabIndex == 1)
        {
            _activeThread = previewThread;
            RenderChatMessages(forceFullRebuild: true);
        }

        if (!string.IsNullOrWhiteSpace(toastText))
            ShowToast(toastText, ToastKind.Success, autoHide: false);

        UpdateAdaptiveSizeAndPosition(theme.IsWindows11);

        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        OuterShell.BeginAnimation(OpacityProperty, null);
        SlideTransform.X = 0;
        SlideTransform.Y = 0;
        OuterShell.Opacity = 1.0;
    }

    /// <summary>
    /// Content-adaptive flyout sizing (Fluent Design + Apple HIG): eliminates dead empty voids
    /// while keeping bottom/edge anchor rock-solid against the taskbar.
    /// </summary>
    public void UpdateAdaptiveSizeAndPosition(bool? isWin11Override = null)
    {
        bool isWin11 = isWin11Override ?? ActiveTheme.IsWindows11;
        double outerPad = isWin11 ? 12.0 : 0.0; // OuterShell Margin=6 on Win11, 0 on Win10

        double targetWidth = ChatView.Visibility == Visibility.Visible ? 388 : 368;
        if (isWin11) targetWidth += outerPad;

        double maxH = _lastGeo is not null
            ? _anchor.GetMaxFlyoutHeightDip(_lastGeo, isWin11)
            : 480;

        double contentWidth = targetWidth - outerPad - 2;
        double toastHeight = InlineToastBorder.Visibility == Visibility.Visible ? 42 : 0;
        double subHeaderHeight = SubViewHeaderBar.Visibility == Visibility.Visible ? 36 : 0;
        double chromeHeight = 50 + subHeaderHeight + toastHeight; // Single clean 48px top bar + optional sub-header + borders + toast

        double bodyHeight;
        if (AgentsView.Visibility == Visibility.Visible)
        {
            AgentsListPanel.Measure(new MediaSize(contentWidth - 24, double.PositiveInfinity));
            bodyHeight = Math.Max(58, AgentsListPanel.DesiredSize.Height + 18);
        }
        else if (ChatView.Visibility == Visibility.Visible)
        {
            bool hasMsgs = _activeThread is not null && _activeThread.Messages.Count > 0;
            if (!hasMsgs)
            {
                // Compact welcoming composer with starter chips (fits cleanly in 260..340px with zero scrollbar)
                bodyHeight = 220;
            }
            else
            {
                ChatMessagesPanel.Measure(new MediaSize(contentWidth - 24, double.PositiveInfinity));
                double msgsH = ChatMessagesPanel.DesiredSize.Height + 16;
                // Provider bar (~34) + ThreadBar (~36) + Composer (~74)
                bodyHeight = Math.Clamp(144 + msgsH, 270, maxH - chromeHeight - outerPad);
            }
        }
        else if (ToolsView.Visibility == Visibility.Visible)
        {
            if (ToolsView.Content is UIElement toolsContent)
            {
                toolsContent.Measure(new MediaSize(contentWidth - 24, double.PositiveInfinity));
                bodyHeight = Math.Max(120, toolsContent.DesiredSize.Height + 22);
            }
            else
            {
                bodyHeight = 220;
            }
        }
        else
        {
            // SettingsView
            if (SettingsView.Content is UIElement settingsContent)
            {
                settingsContent.Measure(new MediaSize(contentWidth - 24, double.PositiveInfinity));
                bodyHeight = Math.Max(240, settingsContent.DesiredSize.Height + 24);
            }
            else
            {
                bodyHeight = 360;
            }
        }

        double targetHeight = Math.Clamp(Math.Ceiling(chromeHeight + bodyHeight + outerPad), 112, maxH);

        Width = targetWidth;
        Height = targetHeight;

        if (_lastGeo is not null)
        {
            var bounds = _anchor.ComputeFlyoutBoundsDip(_lastGeo, _lastIslandRectDip, targetWidth, targetHeight, isWin11);
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
        }
    }

    private void OnFlyoutPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;

        if (e.Key == Key.Escape)
        {
            HandleEscapeKey();
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.D1:
                case Key.NumPad1:
                    SelectTab(0, refreshNow: true);
                    e.Handled = true;
                    break;
                case Key.D2:
                case Key.NumPad2:
                    SelectTab(1, refreshNow: true);
                    e.Handled = true;
                    break;
                case Key.D3:
                case Key.NumPad3:
                    SelectTab(2, refreshNow: true);
                    e.Handled = true;
                    break;
                case Key.OemComma:
                    SelectTab(_activeViewIndex == 3 ? 0 : 3, refreshNow: true);
                    e.Handled = true;
                    break;
                case Key.N:
                    SelectTab(1, refreshNow: true);
                    CreateNewThreadIfNeeded();
                    e.Handled = true;
                    break;
            }
        }
    }

    private void ApplyDwm(ShellThemeSnapshot theme)
    {
        if (_hwnd != nint.Zero)
            Win32Native.ApplyDwmShellChrome(_hwnd, theme.IsDark, theme.IsWindows11, useAcrylic: false, theme.FlyoutBorder);

        OuterShell.CornerRadius = theme.FlyoutCornerRadius;
        if (theme.IsWindows11)
        {
            OuterShell.Margin = new Thickness(6);
            OuterShell.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 10,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.24
            };
            ChatComposerBorder.CornerRadius = new CornerRadius(0, 0, theme.FlyoutCornerRadius.BottomRight, theme.FlyoutCornerRadius.BottomLeft);
        }
        else
        {
            // Crisp flush Windows 10 shell flyout (zero clipped shadow overhead, sharp corners)
            OuterShell.Margin = new Thickness(0);
            OuterShell.Effect = null;
            ChatComposerBorder.CornerRadius = new CornerRadius(0);
        }
    }

    private List<ProviderKind> GetAvailableChatProviders()
    {
        if (_isSnapshotPreview)
            return _launcher.GetInstalledChatProviders().ToList();

        var active = _launcher.GetActiveChatProviders(_sessions.GetSessions()).ToList();
        if (_chat.IsStreaming && _activeThread is not null && !active.Contains(_activeThread.Provider))
            active.Add(_activeThread.Provider);
        return active;
    }

    private void SyncChatTabVisibility()
    {
        bool hasActiveCli = GetAvailableChatProviders().Count > 0;
        ChatToggleBtn.Visibility = hasActiveCli ? Visibility.Visible : Visibility.Collapsed;

        if (!hasActiveCli && _activeViewIndex == 1)
        {
            _activeViewIndex = 0;
            UpdateVisibleTab(refreshNow: true);
        }
    }

    private List<HookStatusInfo> GetRelevantHookStatuses()
    {
        var allHooks = _hooks.GetHookStatuses(_launcher);
        if (_isSnapshotPreview) return allHooks;

        var runningProviders = _launcher.GetTools(forceRefresh: false)
            .Where(t => t.IsRunning)
            .Select(t => t.Provider)
            .ToHashSet();
        foreach (var s in _sessions.GetSessions())
            runningProviders.Add(s.Provider);

        // Show hooks ONLY for tools that are currently running/active OR already connected (so user can disconnect them)
        return allHooks
            .Where(h => h.IsInstalled || runningProviders.Contains(h.Provider))
            .ToList();
    }

    private void RefreshCurrentVisibleTab(bool force)
    {
        SyncChatTabVisibility();
        UpdateSettingsHookIndicator();

        if (_activeViewIndex == 3 || SettingsView.Visibility == Visibility.Visible)
            RefreshSettingsView();
        else if (AgentsView.Visibility == Visibility.Visible)
            RefreshLiveViews(force);
        else if (ChatView.Visibility == Visibility.Visible)
            RefreshChatView();
        else if (ToolsView.Visibility == Visibility.Visible)
            RefreshToolsView(allowAsyncRefresh: true);
    }

    private void UpdateSettingsHookIndicator()
    {
        var runningProviders = _launcher.GetTools(forceRefresh: false)
            .Where(t => t.IsRunning)
            .Select(t => t.Provider)
            .ToHashSet();
        var hooks = _hooks.GetHookStatuses(_launcher);
        bool hasUnconnectedActive = !_settings.Current.OnboardingDismissed
            && hooks.Any(h => !h.IsInstalled && runningProviders.Contains(h.Provider));
        bool hasUpdate = _updates.LatestResult?.UpdateAvailable == true;

        SettingsHookDot.Visibility = (hasUnconnectedActive || hasUpdate)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RefreshProjectPicker()
    {
        _suppressSelectionEvents = true;
        try
        {
            var projects = _sessions.GetProjects();
            ProjectCombo.ItemsSource = projects;
            ProjectCombo.IsEnabled = projects.Count > 0;
            ProjectComboPlaceholder.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var active = projects.FirstOrDefault(p =>
                string.Equals(p.Path, _settings.Current.ActiveProjectPath, StringComparison.OrdinalIgnoreCase))
                ?? projects.FirstOrDefault();

            if (active is not null)
                ProjectCombo.SelectedItem = active;
            else
                ProjectCombo.SelectedItem = null;
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
        UpdateComposerProjectHint();
    }

    private void RefreshLiveViews(bool force)
    {
        SyncChatTabVisibility();
        var sessions = _sessions.GetSessions();
        var primary = _sessions.GetPrimarySession();
        int unread = _sessions.GetUnreadNotificationCount();

        bool showNotifPrompt = ShouldShowNotificationReplacementPrompt();

        // Diff guard: NEVER clear/recreate visual buttons while unchanged (prevents swallowing clicks!)
        var sig = string.Join("|", sessions.Select(s =>
            $"{s.Id}:{(int)s.State}:{(int)s.EffectiveBrand}:{s.Headline}:{s.Detail}:{s.UnreadNotification}:{s.WindowHandle != nint.Zero}"))
            + $"#{primary.Id}#{(int)primary.EffectiveBrand}#{IsChatTabVisible}#{showNotifPrompt}#{unread}#{ActiveTheme.IsDark}#{ActiveTheme.IsWindows11}";
        if (!force && sig == _lastRenderedSessionsSig)
            return;
        _lastRenderedSessionsSig = sig;

        AgentsListPanel.Children.Clear();

        if (sessions.Count == 0)
        {
            AgentsListPanel.Children.Add(BuildEmptyAgentsState());
        }
        else
        {
            bool hasDismissable = sessions.Any(s => s.IsActionableAlert);
            if (hasDismissable)
            {
                var bar = new DockPanel { Margin = new Thickness(2, 0, 2, 5) };
                var clearBtn = new WpfButton
                {
                    Style = (Style)FindResource("GhostButtonStyle"),
                    Content = "Limpar",
                    FontSize = 11,
                    Foreground = (MediaBrush)FindResource("AccentTextBrush"),
                    Padding = new Thickness(6, 2, 6, 2)
                };
                AutomationProperties.SetName(clearBtn, "Limpar todos os avisos");
                clearBtn.Click += (_, _) => _sessions.DismissAllNotifications();
                DockPanel.SetDock(clearBtn, Dock.Right);
                bar.Children.Add(clearBtn);

                bar.Children.Add(new TextBlock
                {
                    Text = unread > 0 ? $"{unread} {(unread == 1 ? "aviso pendente" : "avisos pendentes")}" : "Em andamento",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (MediaBrush)FindResource("TextMutedBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                AgentsListPanel.Children.Add(bar);
            }

            foreach (var s in sessions)
            {
                bool isSelected = string.Equals(s.Id, primary.Id, StringComparison.OrdinalIgnoreCase);
                AgentsListPanel.Children.Add(BuildSessionRow(s, isSelected));
            }
        }

        if (showNotifPrompt)
            AgentsListPanel.Children.Add(BuildNotificationReplacementPromptCard());

        if (_isOpen && AgentsView.Visibility == Visibility.Visible)
            UpdateAdaptiveSizeAndPosition();
    }

    private bool ShouldShowNotificationReplacementPrompt()
        => !_isSnapshotPreview
            && !_settings.Current.NotificationReplacementPrompted
            && !_settings.Current.ReplaceWindowsNotifications
            && _notifications.GetDetectedTargetAppIds().Count > 0;

    private UIElement BuildNotificationReplacementPromptCard()
    {
        var card = new Border
        {
            CornerRadius = ActiveTheme.ControlCornerRadius,
            Background = (MediaBrush)FindResource("FlyoutSurfaceSubtleBrush"),
            BorderBrush = (MediaBrush)FindResource("DividerBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 8, 10, 8),
            Margin = new Thickness(0, 6, 0, 0)
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = "Substituir popups do Windows?",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (MediaBrush)FindResource("TextPrimaryBrush")
        });
        stack.Children.Add(new TextBlock
        {
            Text = "Silencia toasts nativos de IDEs e agentes (reversível).",
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (MediaBrush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 2, 0, 7)
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var enableBtn = new WpfButton
        {
            Style = (Style)FindResource("FlatButtonStyle"),
            Content = "Substituir",
            FontSize = 11,
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 6, 0)
        };
        enableBtn.Click += (_, _) =>
        {
            var (ok, _, msg) = _notifications.Enable();
            _settings.Update(s =>
            {
                s.NotificationReplacementPrompted = true;
                s.ReplaceWindowsNotifications = ok;
            });
            RefreshLiveViews(force: true);
            ShowToast(msg, ok ? ToastKind.Success : ToastKind.Error, ok ? "Desfazer" : null, ok ? () =>
            {
                _notifications.Disable();
                _settings.Update(s => s.ReplaceWindowsNotifications = false);
                ShowToast("Notificações originais do Windows restauradas.", ToastKind.Info);
            } : null);
        };
        actions.Children.Add(enableBtn);

        var dismissBtn = new WpfButton
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "Agora não",
            FontSize = 11,
            Foreground = (MediaBrush)FindResource("TextMutedBrush"),
            Padding = new Thickness(7, 3, 7, 3)
        };
        dismissBtn.Click += (_, _) =>
        {
            _settings.Update(s => s.NotificationReplacementPrompted = true);
            RefreshLiveViews(force: true);
        };
        actions.Children.Add(dismissBtn);

        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private UIElement BuildEmptyAgentsState()
    {
        var relevantHooks = GetRelevantHookStatuses();
        bool hasUnconnectedHooks = relevantHooks.Any(h => !h.IsInstalled);
        var primary = _sessions.GetPrimarySession();

        // Ultra-minimalist Touch Bar calm row — zero redundant labels or tutorial paragraphs
        var emptyBox = new Border
        {
            CornerRadius = ActiveTheme.ControlCornerRadius,
            Background = (MediaBrush)FindResource("FlyoutElevatedBrush"),
            BorderBrush = (MediaBrush)FindResource("FlyoutBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 10, 10),
            Margin = new Thickness(0, 1, 0, 0)
        };

        var dock = new DockPanel();

        var rightAction = new WpfButton
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = hasUnconnectedHooks ? "Conectar" : "Testar",
            FontSize = 11,
            Foreground = hasUnconnectedHooks
                ? (MediaBrush)FindResource("AccentTextBrush")
                : (MediaBrush)FindResource("TextMutedBrush"),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (hasUnconnectedHooks)
        {
            rightAction.Click += (_, _) =>
            {
                _settings.Update(s => s.OnboardingDismissed = true);
                SelectTab(3, refreshNow: true);
            };
        }
        else
        {
            rightAction.Click += (_, _) =>
            {
                var proj = GetSelectedProject();
                var cur = _sessions.GetPrimarySession();
                _sessions.TriggerDemoPulse(cur.Provider, proj.Name, cur.EffectiveBrand);
                RefreshLiveViews(force: true);
            };
        }
        DockPanel.SetDock(rightAction, Dock.Right);
        dock.Children.Add(rightAction);

        var leftRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = new MascotView
        {
            Provider = primary.Provider,
            Brand = primary.EffectiveBrand,
            AgentState = AgentState.Ready,
            Animate = false,
            ShowStatusDot = false,
            Width = 18,
            Height = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        icon.ApplyTheme(ActiveTheme.IsDark, ActiveTheme.AccentColor);
        leftRow.Children.Add(icon);

        leftRow.Children.Add(new TextBlock
        {
            Text = "Tudo tranquilo",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = (MediaBrush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        dock.Children.Add(leftRow);

        emptyBox.Child = dock;
        return emptyBox;
    }

    private UIElement BuildSessionRow(AgentSession session, bool isPrimary)
    {
        var brand = session.EffectiveBrand;
        var isDark = ActiveTheme.IsDark;
        var brandColor = ThemeService.GetBrandColor(brand, isDark);

        MediaColor semanticAccent = session.State switch
        {
            AgentState.WaitingInput => isDark ? MediaColor.FromRgb(0xF5, 0xB0, 0x41) : MediaColor.FromRgb(0xB4, 0x5D, 0x00),
            AgentState.Error => isDark ? MediaColor.FromRgb(0xF2, 0x6B, 0x6B) : MediaColor.FromRgb(0xC4, 0x2B, 0x1C),
            AgentState.Done => isDark ? MediaColor.FromRgb(0x3B, 0xC9, 0x83) : MediaColor.FromRgb(0x0E, 0x7A, 0x45),
            _ => brandColor
        };

        var readableSemantic = ThemeService.EnsureReadableBrandText(semanticAccent, isDark);
        bool emphasized = isPrimary || session.IsActionableAlert;

        MediaBrush rowBg = emphasized
            ? CreateFrozenBrush(BlendColor(ActiveTheme.FlyoutElevated, semanticAccent, isDark ? 0.09 : 0.05))
            : MediaBrushes.Transparent;
        MediaBrush rowBorder = emphasized
            ? CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x62 : (byte)0x4A, semanticAccent.R, semanticAccent.G, semanticAccent.B))
            : MediaBrushes.Transparent;

        var rowBtn = new WpfButton
        {
            Style = (Style)FindResource("InteractiveRowButtonStyle"),
            Background = rowBg,
            BorderBrush = rowBorder,
            Padding = new Thickness(9, 7, 7, 7),
            Margin = new Thickness(0, 0, 0, 5)
        };
        AutomationProperties.SetName(rowBtn, $"{session.SourceName}, {session.Headline}");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mascot = new MascotView
        {
            Provider = session.Provider,
            Brand = brand,
            AgentState = session.State,
            Animate = session.IsUrgentAlert,
            Width = 22,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0)
        };
        mascot.ApplyTheme(isDark, ActiveTheme.AccentColor);
        Grid.SetColumn(mascot, 0);
        grid.Children.Add(mascot);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var topLine = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        topLine.Children.Add(new TextBlock
        {
            Text = session.SourceName,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (MediaBrush)FindResource("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });

        topLine.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(ActiveTheme.IsWindows11 ? 4 : 2),
            Background = CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x26 : (byte)0x18, semanticAccent.R, semanticAccent.G, semanticAccent.B)),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(session.Headline) ? session.ShortStateLabel : session.Headline,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateFrozenBrush(readableSemantic)
            }
        });
        textStack.Children.Add(topLine);

        var sub = string.IsNullOrWhiteSpace(session.Detail) ? session.ProjectName : session.Detail;
        if (!string.IsNullOrWhiteSpace(sub))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11.2,
                Foreground = (MediaBrush)FindResource("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 30,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 4, 0)
            });
        }

        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };

        if (session.WindowHandle != nint.Zero)
        {
            var focusBtn = new WpfButton
            {
                Style = (Style)FindResource("FlatButtonStyle"),
                Content = "Focar",
                FontSize = 11,
                MinHeight = 26,
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(focusBtn, $"Focar janela de {session.SourceName}");
            focusBtn.Click += (_, e) =>
            {
                e.Handled = true;
                Win32Native.FocusWindow(session.WindowHandle);
                _sessions.MarkSessionFocused(session.Id);
                HideFlyout();
            };
            actions.Children.Add(focusBtn);
        }

        if (session.IsActionableAlert)
        {
            // Minimum 26x26 hit target per WCAG 2.2 SC 2.5.8
            var dismissBtn = new WpfButton
            {
                Style = (Style)FindResource("GhostButtonStyle"),
                Content = "✕",
                FontSize = 11,
                MinWidth = 26,
                MinHeight = 26,
                Foreground = (MediaBrush)FindResource("TextSecondaryBrush"),
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(3, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(dismissBtn, $"Dispensar aviso de {session.SourceName}");
            dismissBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _sessions.DismissSession(session.Id);
            };
            actions.Children.Add(dismissBtn);
        }

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        rowBtn.Content = grid;
        rowBtn.Click += (_, _) =>
        {
            _sessions.SelectSessionById(session.Id);
            if (!string.IsNullOrWhiteSpace(session.ProjectPath))
                _sessions.SetActiveProject(session.ProjectPath);
            if (session.WindowHandle != nint.Zero)
            {
                Win32Native.FocusWindow(session.WindowHandle);
                _sessions.MarkSessionFocused(session.Id);
                HideFlyout();
            }
        };

        return rowBtn;
    }

    private void RefreshChatView()
    {
        _suppressSelectionEvents = true;
        try
        {
            var installedProviders = GetAvailableChatProviders();
            var hasCli = installedProviders.Count > 0;
            var defaultProv = installedProviders.Contains(_settings.Current.DefaultChatProvider)
                ? _settings.Current.DefaultChatProvider
                : (hasCli ? installedProviders[0] : ProviderKind.Claude);

            var threads = _chat.GetThreads();
            if (threads.Count == 0)
            {
                var proj = GetSelectedProject();
                _activeThread = _chat.CreateThread(defaultProv, proj.Path, proj.Name);
                threads = _chat.GetThreads();
            }
            else if (_activeThread is null || !threads.Any(t => t.Id == _activeThread.Id))
            {
                _activeThread = threads[0];
            }
            else
            {
                _activeThread = threads.First(t => t.Id == _activeThread.Id);
            }

            if (_activeThread.Messages.Count == 0 && hasCli && !installedProviders.Contains(_activeThread.Provider))
                _activeThread.Provider = defaultProv;

            // Dynamically build brand-identity provider pills ONLY for installed CLIs
            InstalledProvidersPanel.Children.Clear();
            var isDark = ActiveTheme.IsDark;
            foreach (var prov in installedProviders)
            {
                var provBrand = BrandCatalog.FromCliProvider(prov);
                var profile = BrandCatalog.Get(provBrand);
                var provColor = profile.GetPrimary(isDark);
                bool selected = _activeThread.Provider == prov;

                var pillContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var miniIcon = new MascotView
                {
                    Provider = prov,
                    Brand = provBrand,
                    Animate = false,
                    ShowStatusDot = false,
                    Width = 15,
                    Height = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0)
                };
                miniIcon.ApplyTheme(isDark, ActiveTheme.AccentColor);
                pillContent.Children.Add(miniIcon);
                pillContent.Children.Add(new TextBlock
                {
                    Text = profile.ShortName,
                    VerticalAlignment = VerticalAlignment.Center
                });

                var rb = new WpfRadioButton
                {
                    Style = (Style)FindResource("BrandPillRadioStyle"),
                    GroupName = "ChatProv",
                    Content = pillContent,
                    Tag = prov,
                    Margin = new Thickness(0, 0, 4, 0),
                    IsChecked = selected,
                    Background = selected
                        ? CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x26 : (byte)0x18, provColor.R, provColor.G, provColor.B))
                        : MediaBrushes.Transparent,
                    BorderBrush = selected
                        ? CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x70 : (byte)0x58, provColor.R, provColor.G, provColor.B))
                        : MediaBrushes.Transparent
                };
                AutomationProperties.SetName(rb, $"Usar {profile.DisplayName} no chat");
                rb.Checked += OnDynamicChatProviderChecked;
                InstalledProvidersPanel.Children.Add(rb);
            }

            OpenProviderBtn.Visibility = hasCli ? Visibility.Visible : Visibility.Collapsed;
            NewThreadBtn.IsEnabled = hasCli && _activeThread.Messages.Count > 0;

            bool showThreadBar = hasCli && (threads.Count > 1 || _activeThread.Messages.Count > 0);
            ThreadBar.Visibility = showThreadBar ? Visibility.Visible : Visibility.Collapsed;
            ThreadCombo.ItemsSource = threads;
            ThreadCombo.SelectedItem = _activeThread;

            ChatInputBox.IsEnabled = hasCli;
            UpdateChatPlaceholder(hasCli);
            UpdateSendButtonState(hasCli);
            UpdateComposerProjectHint();
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        RenderChatMessages(forceFullRebuild: true);
    }

    private void UpdateSendButtonState(bool? hasInstalledCli = null)
    {
        bool hasCli = hasInstalledCli ?? GetAvailableChatProviders().Count > 0;
        var prov = _activeThread?.Provider ?? ProviderKind.Claude;
        var brand = BrandCatalog.FromCliProvider(prov);
        var isDark = ActiveTheme.IsDark;

        if (_chat.IsStreaming)
        {
            SendChatBtn.Content = "Parar";
            SendChatBtn.IsEnabled = true;
            var errColor = isDark ? MediaColor.FromRgb(0xF2, 0x6B, 0x6B) : MediaColor.FromRgb(0xC4, 0x2B, 0x1C);
            SendChatBtn.Background = CreateFrozenBrush(errColor);
            SendChatBtn.Foreground = CreateFrozenBrush(ThemeService.GetReadableForeground(errColor));
            AutomationProperties.SetName(SendChatBtn, "Parar geração da resposta");
            return;
        }

        SendChatBtn.Content = "Enviar";
        bool canSend = hasCli && !string.IsNullOrWhiteSpace(ChatInputBox.Text);
        SendChatBtn.IsEnabled = canSend;
        if (canSend)
        {
            var brandColor = ThemeService.GetBrandColor(brand, isDark);
            SendChatBtn.Background = CreateFrozenBrush(brandColor);
            SendChatBtn.Foreground = CreateFrozenBrush(ThemeService.GetReadableForeground(brandColor));
        }
        else
        {
            SendChatBtn.Background = (MediaBrush)FindResource("FlyoutControlBrush");
            SendChatBtn.Foreground = (MediaBrush)FindResource("TextMutedBrush");
        }
        AutomationProperties.SetName(SendChatBtn, "Enviar mensagem");
    }

    private void UpdateStreamingMessageInPlace()
    {
        if (_activeThread is null || _activeThread.Messages.Count == 0)
        {
            RenderChatMessages(forceFullRebuild: true);
            return;
        }

        var last = _activeThread.Messages[^1];
        if (!string.Equals(last.Id, _streamingMessageId, StringComparison.Ordinal) || _streamingBodyBox is null)
        {
            RenderChatMessages(forceFullRebuild: true);
            return;
        }

        var activeProv = _activeThread.Provider;
        var activeProfile = BrandCatalog.Get(BrandCatalog.FromCliProvider(activeProv));

        bool nearBottom = ChatScroll.ScrollableHeight <= 1 || (ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset) < 44;
        _streamingBodyBox.Text = string.IsNullOrEmpty(last.Content) && last.IsStreaming ? "Pensando..." : last.Content;
        if (_streamingHeaderText is not null)
            _streamingHeaderText.Text = last.IsStreaming ? $"{activeProfile.ShortName} · respondendo..." : activeProfile.ShortName;

        UpdateSendButtonState();

        if (!last.IsStreaming)
        {
            // Streaming finished — rebuild cleanly once so Copy / Retry controls appear
            RenderChatMessages(forceFullRebuild: true);
            return;
        }

        if (nearBottom)
            ChatScroll.ScrollToEnd();
    }

    private void RenderChatMessages(bool forceFullRebuild = true)
    {
        if (!forceFullRebuild && _chat.IsStreaming && _streamingBodyBox is not null)
        {
            UpdateStreamingMessageInPlace();
            return;
        }

        ChatMessagesPanel.Children.Clear();
        _streamingMessageId = null;
        _streamingBodyBox = null;
        _streamingHeaderText = null;

        var installedProviders = _launcher.GetInstalledChatProviders();
        bool hasCli = installedProviders.Count > 0;
        UpdateSendButtonState(hasCli);

        if (!hasCli)
        {
            ChatMessagesPanel.Children.Add(BuildNoCliEmptyState());
            if (_isOpen && ChatView.Visibility == Visibility.Visible)
                UpdateAdaptiveSizeAndPosition();
            return;
        }

        var activeProv = _activeThread?.Provider ?? installedProviders[0];
        var activeBrand = BrandCatalog.FromCliProvider(activeProv);
        var activeProfile = BrandCatalog.Get(activeBrand);
        var isDark = ActiveTheme.IsDark;
        var brandColor = activeProfile.GetPrimary(isDark);
        var readableBrand = ThemeService.EnsureReadableBrandText(brandColor, isDark);

        if (_activeThread is null || _activeThread.Messages.Count == 0)
        {
            ChatMessagesPanel.Children.Add(BuildChatStarterEmptyState(activeProv, activeBrand, activeProfile, readableBrand, brandColor, isDark));
            if (_isOpen && ChatView.Visibility == Visibility.Visible)
                UpdateAdaptiveSizeAndPosition();
            return;
        }

        string? lastUserPrompt = null;
        for (int i = 0; i < _activeThread.Messages.Count; i++)
        {
            var msg = _activeThread.Messages[i];
            bool isUser = msg.Role == "user";
            if (isUser) lastUserPrompt = msg.Content;

            var bubble = new Border
            {
                CornerRadius = ActiveTheme.ControlCornerRadius,
                Background = isUser
                    ? CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x26 : (byte)0x16, brandColor.R, brandColor.G, brandColor.B))
                    : (msg.IsError
                        ? (MediaBrush)FindResource("ErrorSubtleBrush")
                        : (MediaBrush)FindResource("FlyoutElevatedBrush")),
                BorderBrush = msg.IsError
                    ? (MediaBrush)FindResource("ErrorAccentBrush")
                    : (isUser
                        ? CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x4C : (byte)0x38, brandColor.R, brandColor.G, brandColor.B))
                        : (msg.IsStreaming
                            ? CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x6C : (byte)0x54, brandColor.R, brandColor.G, brandColor.B))
                            : (MediaBrush)FindResource("FlyoutBorderBrush"))),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = isUser ? new Thickness(42, 0, 0, 8) : new Thickness(0, 0, 14, 8),
                HorizontalAlignment = isUser ? WpfHorizontalAlignment.Right : WpfHorizontalAlignment.Stretch
            };

            var stack = new StackPanel();
            TextBlock? headerLabel = null;

            if (!isUser)
            {
                var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };

                if (!msg.IsStreaming && !string.IsNullOrWhiteSpace(msg.Content))
                {
                    var copyBtn = new WpfButton
                    {
                        Style = (Style)FindResource("GhostButtonStyle"),
                        Content = "Copiar",
                        FontSize = 10.5,
                        Foreground = (MediaBrush)FindResource("TextMutedBrush"),
                        Padding = new Thickness(6, 2, 6, 2)
                    };
                    AutomationProperties.SetName(copyBtn, "Copiar resposta");
                    var textToCopy = msg.Content;
                    copyBtn.Click += async (_, _) =>
                    {
                        try
                        {
                            WpfClipboard.SetText(textToCopy);
                            copyBtn.Content = "Copiado";
                            await Task.Delay(1400);
                            copyBtn.Content = "Copiar";
                        }
                        catch
                        {
                            ShowToast("Não foi possível acessar a área de transferência.", ToastKind.Error);
                        }
                    };
                    DockPanel.SetDock(copyBtn, Dock.Right);
                    headerDock.Children.Add(copyBtn);
                }

                var leftHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var msgIcon = new MascotView
                {
                    Provider = activeProv,
                    Brand = activeBrand,
                    AgentState = msg.IsError ? AgentState.Error : (msg.IsStreaming ? AgentState.Working : AgentState.Ready),
                    Animate = msg.IsStreaming,
                    ShowStatusDot = false,
                    Width = 14,
                    Height = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0)
                };
                msgIcon.ApplyTheme(isDark, ActiveTheme.AccentColor);
                leftHeader.Children.Add(msgIcon);

                headerLabel = new TextBlock
                {
                    Text = msg.IsStreaming ? $"{activeProfile.ShortName} · respondendo..." : activeProfile.ShortName,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = msg.IsError ? (MediaBrush)FindResource("ErrorAccentBrush") : CreateFrozenBrush(readableBrand),
                    VerticalAlignment = VerticalAlignment.Center
                };
                leftHeader.Children.Add(headerLabel);

                leftHeader.Children.Add(new TextBlock
                {
                    Text = $" · {msg.Timestamp.ToLocalTime():HH:mm}",
                    FontSize = 10,
                    Foreground = (MediaBrush)FindResource("TextMutedBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });

                headerDock.Children.Add(leftHeader);
                stack.Children.Add(headerDock);
            }

            var bodyBox = new WpfTextBox
            {
                Text = string.IsNullOrEmpty(msg.Content) && msg.IsStreaming ? "Pensando..." : msg.Content,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = MediaBrushes.Transparent,
                Foreground = (MediaBrush)FindResource("TextPrimaryBrush"),
                FontFamily = (MediaFontFamily)FindResource("UiFontFamily"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0)
            };
            stack.Children.Add(bodyBox);

            // Actionable error recovery controls (Retry + Open in Terminal)
            if (!isUser && msg.IsError && !msg.IsStreaming)
            {
                var recoveryRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 7, 0, 0)
                };

                if (!string.IsNullOrWhiteSpace(lastUserPrompt))
                {
                    var retryPrompt = lastUserPrompt;
                    var retryBtn = new WpfButton
                    {
                        Style = (Style)FindResource("FlatButtonStyle"),
                        Content = "Tentar novamente",
                        FontSize = 11,
                        Padding = new Thickness(9, 4, 9, 4),
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    retryBtn.Click += (_, _) => _ = SendPromptTextAsync(retryPrompt);
                    recoveryRow.Children.Add(retryBtn);
                }

                var termBtn = new WpfButton
                {
                    Style = (Style)FindResource("GhostButtonStyle"),
                    Content = "Abrir no terminal",
                    FontSize = 11,
                    Padding = new Thickness(8, 4, 8, 4)
                };
                termBtn.Click += OnOpenActiveProviderClick;
                recoveryRow.Children.Add(termBtn);

                stack.Children.Add(recoveryRow);
            }

            if (msg.IsStreaming)
            {
                _streamingMessageId = msg.Id;
                _streamingBodyBox = bodyBox;
                _streamingHeaderText = headerLabel;
            }

            bubble.Child = stack;
            ChatMessagesPanel.Children.Add(bubble);
        }

        ChatScroll.ScrollToEnd();

        if (_isOpen && ChatView.Visibility == Visibility.Visible)
            UpdateAdaptiveSizeAndPosition();
    }

    private UIElement BuildNoCliEmptyState()
    {
        var card = new Border
        {
            CornerRadius = ActiveTheme.ControlCornerRadius,
            Background = (MediaBrush)FindResource("FlyoutSurfaceSubtleBrush"),
            BorderBrush = (MediaBrush)FindResource("DividerBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 12, 12, 12),
            Margin = new Thickness(0, 4, 0, 4)
        };

        var stack = new StackPanel { HorizontalAlignment = WpfHorizontalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = "Nenhum CLI de IA detectado",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (MediaBrush)FindResource("TextPrimaryBrush"),
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        });

        stack.Children.Add(new TextBlock
        {
            Text = "Instale Claude Code, Gemini CLI ou Codex CLI no PATH para conversar diretamente na pasta do projeto.",
            FontSize = 11,
            Foreground = (MediaBrush)FindResource("TextMutedBrush"),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 310,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = WpfHorizontalAlignment.Center
        };

        var rescanBtn = new WpfButton
        {
            Style = (Style)FindResource("FlatButtonStyle"),
            Content = "Verificar novamente",
            FontSize = 11,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 6, 0)
        };
        rescanBtn.Click += (_, _) =>
        {
            _launcher.GetTools(forceRefresh: true);
            RefreshChatView();
            ShowToast("Ferramentas verificadas novamente.", ToastKind.Info);
        };
        actions.Children.Add(rescanBtn);

        var toolsBtn = new WpfButton
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Content = "Ver ferramentas",
            FontSize = 11,
            Padding = new Thickness(10, 5, 10, 5)
        };
        toolsBtn.Click += (_, _) => SelectTab(2, refreshNow: true);
        actions.Children.Add(toolsBtn);

        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private UIElement BuildChatStarterEmptyState(
        ProviderKind activeProv,
        BrandKind activeBrand,
        BrandProfile activeProfile,
        MediaColor readableBrand,
        MediaColor brandColor,
        bool isDark)
    {
        var proj = GetSelectedProject();
        var empty = new StackPanel
        {
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 2)
        };

        var mascot = new MascotView
        {
            Provider = activeProv,
            Brand = activeBrand,
            AgentState = AgentState.Ready,
            Animate = true,
            ShowStatusDot = false,
            Width = 24,
            Height = 20,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 3)
        };
        mascot.ApplyTheme(isDark, ActiveTheme.AccentColor);
        empty.Children.Add(mascot);

        empty.Children.Add(new TextBlock
        {
            Text = activeProfile.DisplayName,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = CreateFrozenBrush(readableBrand),
            Margin = new Thickness(0, 0, 0, 2)
        });

        empty.Children.Add(new TextBlock
        {
            Text = $"Executa localmente em {proj.Name}",
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            FontSize = 11,
            Foreground = (MediaBrush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 0, 0, 7)
        });

        var startersWrap = new WrapPanel
        {
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            MaxWidth = 340
        };

        var suggestions = new[]
        {
            ("Resumir projeto", "Resuma a estrutura e os arquivos principais deste projeto."),
            ("Revisar git", "Analise as alterações atuais no git e aponte possíveis problemas."),
            ("Explicar erro", "Me ajude a diagnosticar o erro mais recente neste projeto: ")
        };

        foreach (var (label, promptText) in suggestions)
        {
            var chip = new WpfButton
            {
                Style = (Style)FindResource("FlatButtonStyle"),
                Content = label,
                FontSize = 11,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(3, 0, 3, 4),
                BorderBrush = CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x44 : (byte)0x30, brandColor.R, brandColor.G, brandColor.B))
            };
            chip.Click += (_, _) =>
            {
                ChatInputBox.Text = promptText;
                ChatInputBox.CaretIndex = promptText.Length;
                ChatInputBox.Focus();
            };
            startersWrap.Children.Add(chip);
        }

        empty.Children.Add(startersWrap);
        return empty;
    }

    private void RefreshToolsView(bool allowAsyncRefresh = false)
    {
        // Use cached tools immediately on UI thread (0ms freeze!) and optionally refresh in background
        var tools = _launcher.GetTools(forceRefresh: false).Where(t => t.IsInstalled).ToList();
        PopulateToolsUi(tools);

        if (allowAsyncRefresh && !_toolsRefreshInFlight)
        {
            _toolsRefreshInFlight = true;
            _ = Task.Run(() =>
            {
                try
                {
                    var fresh = _launcher.GetTools(forceRefresh: true).Where(t => t.IsInstalled).ToList();
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_isOpen && ToolsView.Visibility == Visibility.Visible)
                        {
                            PopulateToolsUi(fresh);
                            UpdateAdaptiveSizeAndPosition();
                        }
                    });
                }
                finally
                {
                    _toolsRefreshInFlight = false;
                }
            });
        }
    }

    private void PopulateToolsUi(List<DetectedTool> tools)
    {
        // Strictly show ONLY currently running/active tools (never clutter with inactive/closed apps or CLIs)
        var visibleTools = _isSnapshotPreview ? tools : tools.Where(x => x.IsRunning).ToList();

        var clis = visibleTools.Where(x => x.Category == ToolCategory.Cli).ToList();
        var apps = visibleTools.Where(x => x.Category == ToolCategory.App).ToList();
        var ides = visibleTools.Where(x => x.Category == ToolCategory.Ide).ToList();

        CliSection.Visibility = clis.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AppSection.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IdeSection.Visibility = ides.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoActiveToolsText.Visibility = (clis.Count == 0 && apps.Count == 0 && ides.Count == 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

        CliLaunchersPanel.Children.Clear();
        AppLaunchersPanel.Children.Clear();
        IdeLaunchersPanel.Children.Clear();
        ProjectsListPanel.Children.Clear();

        var activeProj = GetSelectedProject();
        foreach (var t in clis) CliLaunchersPanel.Children.Add(BuildToolChip(t, activeProj.Name));
        foreach (var t in apps) AppLaunchersPanel.Children.Add(BuildToolChip(t, activeProj.Name));
        foreach (var t in ides) IdeLaunchersPanel.Children.Add(BuildToolChip(t, activeProj.Name));

        var projects = _sessions.GetProjects();
        if (projects.Count == 0)
        {
            ProjectsListPanel.Children.Add(new TextBlock
            {
                Text = "Nenhum projeto aberto no momento. Abra uma pasta ou clique em \"+ Pasta\".",
                FontSize = 11.5,
                Foreground = (MediaBrush)FindResource("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 2, 6)
            });
            return;
        }

        foreach (var p in projects)
        {
            bool isCurrent = string.Equals(p.Path, activeProj.Path, StringComparison.OrdinalIgnoreCase);
            ProjectsListPanel.Children.Add(BuildProjectRow(p, isCurrent));
        }
    }

    private UIElement BuildProjectRow(ProjectWorkspace p, bool isCurrent)
    {
        var rowBtn = new WpfButton
        {
            Style = (Style)FindResource("InteractiveRowButtonStyle"),
            Background = isCurrent ? (MediaBrush)FindResource("FlyoutElevatedBrush") : MediaBrushes.Transparent,
            BorderBrush = isCurrent ? (MediaBrush)FindResource("FlyoutBorderBrush") : MediaBrushes.Transparent,
            Padding = new Thickness(9, 6, 7, 6),
            Margin = new Thickness(0, 0, 0, 4)
        };
        AutomationProperties.SetName(rowBtn, $"Projeto {p.Name}{(p.IsOpenNow ? ", aberto agora" : isCurrent ? ", ativo" : "")}");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = p.Name,
            FontSize = 12,
            FontWeight = (p.IsOpenNow || isCurrent) ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = (MediaBrush)FindResource("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = ShortenFolderPath(p.Path),
            FontSize = 10.5,
            Foreground = (MediaBrush)FindResource("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 8, 0)
        });
        Grid.SetColumn(infoStack, 0);
        grid.Children.Add(infoStack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (p.IsOpenNow || isCurrent)
        {
            actions.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(ActiveTheme.IsWindows11 ? 4 : 2),
                Background = p.IsOpenNow
                    ? (MediaBrush)FindResource("SuccessSubtleBrush")
                    : (MediaBrush)FindResource("AccentSubtleBrush"),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = p.IsOpenNow ? "Aberto" : "Ativo",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = p.IsOpenNow
                        ? (MediaBrush)FindResource("SuccessAccentBrush")
                        : (MediaBrush)FindResource("AccentTextBrush")
                }
            });
        }

        var openFolderBtn = new WpfButton
        {
            Style = (Style)FindResource("GhostButtonStyle"),
            Padding = new Thickness(6, 4, 6, 4),
            Content = new WpfPath
            {
                Data = Geometry.Parse("M 1,3 L 1,10.5 L 11.5,10.5 L 11.5,4.2 L 6,4.2 L 4.8,3 Z"),
                Stroke = (MediaBrush)FindResource("TextSecondaryBrush"),
                StrokeThickness = 1.2,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = MediaBrushes.Transparent
            }
        };
        AutomationProperties.SetName(openFolderBtn, $"Abrir pasta {p.Name} no Explorador");
        openFolderBtn.Click += (_, e) =>
        {
            e.Handled = true;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{p.Path}\"") { UseShellExecute = true });
                HideFlyout();
            }
            catch
            {
                ShowToast($"Não foi possível abrir a pasta {p.Name}.", ToastKind.Error);
            }
        };
        actions.Children.Add(openFolderBtn);

        if (p.IsPinned)
        {
            var removeBtn = new WpfButton
            {
                Style = (Style)FindResource("GhostButtonStyle"),
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(2, 0, 0, 0),
                Content = new WpfPath
                {
                    Data = Geometry.Parse("M 1.5,1.5 L 7.5,7.5 M 7.5,1.5 L 1.5,7.5"),
                    Stroke = (MediaBrush)FindResource("TextMutedBrush"),
                    StrokeThickness = 1.25,
                    StrokeStartLineCap = PenLineCap.Round
                }
            };
            AutomationProperties.SetName(removeBtn, $"Remover projeto fixado {p.Name}");
            removeBtn.Click += (_, e) =>
            {
                e.Handled = true;
                var removed = _sessions.RemoveSavedProject(p.Path);
                RefreshProjectPicker();
                RefreshToolsView(allowAsyncRefresh: false);
                if (removed is not null)
                {
                    ShowToast($"Projeto \"{removed.Name}\" removido.", ToastKind.Info, "Desfazer", () =>
                    {
                        _sessions.AddOrPinProject(removed.Path);
                        RefreshProjectPicker();
                        RefreshToolsView(allowAsyncRefresh: false);
                    });
                }
            };
            actions.Children.Add(removeBtn);
        }

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        rowBtn.Content = grid;
        rowBtn.Click += (_, _) =>
        {
            _sessions.SetActiveProject(p.Path);
            RefreshProjectPicker();
            RefreshToolsView(allowAsyncRefresh: false);
            UpdateChatPlaceholder();
            ShowToast($"Pasta ativa alterada para \"{p.Name}\".", ToastKind.Info);
        };

        return rowBtn;
    }

    private UIElement BuildToolChip(DetectedTool tool, string activeProjectName)
    {
        var brand = tool.EffectiveBrand;
        var isDark = ActiveTheme.IsDark;
        var brandColor = ThemeService.GetBrandColor(brand, isDark);

        var btn = new WpfButton
        {
            Style = (Style)FindResource("ChipButtonStyle")
        };
        AutomationProperties.SetName(btn, tool.IsRunning ? $"{tool.Name} (aberto, focar)" : $"Abrir {tool.Name}");

        if (tool.IsRunning)
        {
            btn.BorderBrush = CreateFrozenBrush(MediaColor.FromArgb(isDark ? (byte)0x76 : (byte)0x60, brandColor.R, brandColor.G, brandColor.B));
            btn.Background = CreateFrozenBrush(BlendColor(ActiveTheme.FlyoutControl, brandColor, isDark ? 0.11 : 0.06));
        }

        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var icon = new MascotView
        {
            Provider = tool.Provider,
            Brand = brand,
            Animate = false,
            ShowStatusDot = false,
            Width = 16,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        icon.ApplyTheme(isDark, ActiveTheme.AccentColor);
        stack.Children.Add(icon);

        stack.Children.Add(new TextBlock
        {
            Text = tool.Name,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (MediaBrush)FindResource("TextPrimaryBrush")
        });

        if (tool.IsRunning)
        {
            stack.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = (MediaBrush)FindResource("SuccessAccentBrush")
            });
        }

        btn.Content = stack;
        btn.Click += (_, _) =>
        {
            var proj = GetSelectedProject();
            bool ok = _launcher.LaunchTool(tool, proj.Path);
            if (ok)
                HideFlyout();
            else
                ShowToast($"Não foi possível abrir {tool.Name}. Verifique se o executável ainda existe.", ToastKind.Error);
        };
        return btn;
    }

    private void RefreshSettingsView()
    {
        _suppressSelectionEvents = true;
        try
        {
            SelectComboByTag(ThemeCombo, _settings.Current.Theme.ToString());
            SelectComboByTag(ShellStyleCombo, _settings.Current.ShellStyle.ToString());
            SelectComboByTag(PositionCombo, _settings.Current.PositionMode.ToString());
            SelectComboByTag(PresenceCombo, _settings.Current.PresenceMode.ToString());
            ReplaceNotificationsCheck.IsChecked = _settings.Current.ReplaceWindowsNotifications;
            AutoWakeCheck.IsChecked = _settings.Current.AutoLaunchWithAgent;
            SilentModeCheck.IsChecked = _settings.Current.SilentMode;
            HoverOpenCheck.IsChecked = _settings.Current.OpenOnHover;
            CoverWeatherCheck.IsChecked = _settings.Current.CoverWeatherWidget;
            SubtleSoundsCheck.IsChecked = _settings.Current.EnableSubtleSounds;
            FullscreenCheck.IsChecked = _settings.Current.HideInFullscreen;
            StartupCheck.IsChecked = _settings.Current.StartWithWindows;
            AutoCheckUpdatesCheck.IsChecked = _settings.Current.AutoCheckUpdates;
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        RefreshUpdateStatusUi();

        var installedHooks = GetRelevantHookStatuses();
        HooksSection.Visibility = Visibility.Visible;
        HooksListPanel.Children.Clear();

        if (installedHooks.Count == 0)
        {
            var bridgeCard = new Border
            {
                CornerRadius = ActiveTheme.ControlCornerRadius,
                Background = (MediaBrush)FindResource("FlyoutElevatedBrush"),
                BorderBrush = (MediaBrush)FindResource("FlyoutBorderBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8)
            };
            var dock = new DockPanel();
            var copySnippetBtn = new WpfButton
            {
                Style = (Style)FindResource("FlatButtonStyle"),
                Content = "Copiar comando",
                FontSize = 11,
                Padding = new Thickness(9, 4, 9, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            copySnippetBtn.Click += (_, _) =>
            {
                try
                {
                    WpfClipboard.SetText(_hooks.GetGenericWebhookSnippet(_settings.Current.BridgePort));
                    ShowToast("Comando PowerShell copiado para a área de transferência.", ToastKind.Success);
                }
                catch
                {
                    ShowToast("Não foi possível copiar o comando.", ToastKind.Error);
                }
            };
            DockPanel.SetDock(copySnippetBtn, Dock.Right);
            dock.Children.Add(copySnippetBtn);

            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            txt.Children.Add(new TextBlock
            {
                Text = "Ponte HTTP local ativa",
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = (MediaBrush)FindResource("TextPrimaryBrush")
            });
            txt.Children.Add(new TextBlock
            {
                Text = $"127.0.0.1:{_settings.Current.BridgePort}/event",
                FontSize = 10.5,
                Foreground = (MediaBrush)FindResource("TextMutedBrush")
            });
            dock.Children.Add(txt);

            bridgeCard.Child = dock;
            HooksListPanel.Children.Add(bridgeCard);
            return;
        }

        foreach (var h in installedHooks)
        {
            var row = new Border
            {
                CornerRadius = ActiveTheme.ControlCornerRadius,
                Background = (MediaBrush)FindResource("FlyoutElevatedBrush"),
                BorderBrush = (MediaBrush)FindResource("FlyoutBorderBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var dock = new DockPanel();
            var btn = new WpfButton
            {
                Style = (Style)FindResource(h.IsInstalled ? "GhostButtonStyle" : "FlatButtonStyle"),
                Content = h.IsInstalled ? "Desconectar" : "Conectar",
                FontSize = 11,
                Padding = new Thickness(10, 4, 10, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(btn, $"{(h.IsInstalled ? "Desconectar" : "Conectar")} hooks de {h.DisplayName}");
            btn.Click += (_, _) =>
            {
                var (ok, msg) = h.IsInstalled
                    ? _hooks.UninstallHook(h.Provider)
                    : _hooks.InstallHook(h.Provider);
                RefreshSettingsView();
                UpdateSettingsHookIndicator();
                ShowToast(msg, ok ? ToastKind.Success : ToastKind.Error);
            };
            DockPanel.SetDock(btn, Dock.Right);
            dock.Children.Add(btn);

            var leftGrid = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var hookIcon = new MascotView
            {
                Provider = h.Provider,
                Brand = h.Brand,
                Animate = false,
                ShowStatusDot = false,
                Width = 18,
                Height = 15,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            hookIcon.ApplyTheme(ActiveTheme.IsDark, ActiveTheme.AccentColor);
            leftGrid.Children.Add(hookIcon);

            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock
            {
                Text = h.DisplayName,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = (MediaBrush)FindResource("TextPrimaryBrush")
            });

            var statusLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
            statusLine.Children.Add(new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = h.IsInstalled
                    ? (MediaBrush)FindResource("SuccessAccentBrush")
                    : (MediaBrush)FindResource("TextMutedBrush")
            });
            statusLine.Children.Add(new TextBlock
            {
                Text = h.IsInstalled ? "Conectado" : "Desconectado",
                FontSize = 10.5,
                Foreground = h.IsInstalled
                    ? (MediaBrush)FindResource("SuccessAccentBrush")
                    : (MediaBrush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            nameStack.Children.Add(statusLine);

            leftGrid.Children.Add(nameStack);
            dock.Children.Add(leftGrid);
            row.Child = dock;
            HooksListPanel.Children.Add(row);
        }
    }

    private void ShowToast(string message, ToastKind kind, string? actionLabel = null, Action? action = null, bool autoHide = true)
    {
        _toastTimer.Stop();
        _toastAction = action;
        ToastMessageText.Text = message;

        ToastStatusDot.Fill = kind switch
        {
            ToastKind.Error => (MediaBrush)FindResource("ErrorAccentBrush"),
            ToastKind.Info => (MediaBrush)FindResource("AccentBrush"),
            _ => (MediaBrush)FindResource("SuccessAccentBrush")
        };

        InlineToastBorder.Background = kind switch
        {
            ToastKind.Error => (MediaBrush)FindResource("ErrorSubtleBrush"),
            ToastKind.Success => (MediaBrush)FindResource("SuccessSubtleBrush"),
            _ => (MediaBrush)FindResource("FlyoutElevatedBrush")
        };

        InlineToastBorder.BorderBrush = kind switch
        {
            ToastKind.Error => (MediaBrush)FindResource("ErrorAccentBrush"),
            ToastKind.Success => (MediaBrush)FindResource("SuccessAccentBrush"),
            _ => (MediaBrush)FindResource("FlyoutBorderBrush")
        };

        if (!string.IsNullOrWhiteSpace(actionLabel) && action is not null)
        {
            ToastActionBtn.Content = actionLabel;
            ToastActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ToastActionBtn.Visibility = Visibility.Collapsed;
        }

        InlineToastBorder.Visibility = Visibility.Visible;
        if (_isOpen)
            UpdateAdaptiveSizeAndPosition();

        if (autoHide)
            _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        _toastAction = null;
        if (InlineToastBorder.Visibility == Visibility.Collapsed) return;
        InlineToastBorder.Visibility = Visibility.Collapsed;
        if (_isOpen)
            UpdateAdaptiveSizeAndPosition();
    }

    private void OnToastActionClick(object sender, RoutedEventArgs e)
    {
        var act = _toastAction;
        HideToast();
        act?.Invoke();
    }

    private void OnToastDismissClick(object sender, RoutedEventArgs e) => HideToast();

    private ProjectWorkspace GetSelectedProject()
    {
        if (ProjectCombo.SelectedItem is ProjectWorkspace pw) return pw;
        var all = _sessions.GetProjects();
        return all.FirstOrDefault() ?? new ProjectWorkspace
        {
            Name = "Workspace",
            Path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
    }

    private void UpdateVisibleTab(bool refreshNow = true)
    {
        if (ChatView is null) return;

        bool isSubView = _activeViewIndex != 0;
        SubViewHeaderBar.Visibility = isSubView ? Visibility.Visible : Visibility.Collapsed;
        SubViewTitleText.Text = _activeViewIndex switch
        {
            1 => "Chat",
            2 => "Ferramentas",
            3 => "Configurações",
            _ => string.Empty
        };
        RealignBtn.Visibility = _activeViewIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        AgentsView.Visibility = _activeViewIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatView.Visibility = _activeViewIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        ToolsView.Visibility = _activeViewIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = _activeViewIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = (MediaBrush)FindResource("FlyoutControlHoverBrush");
        var accentStroke = (MediaBrush)FindResource("AccentBrush");
        var mutedStroke = (MediaBrush)FindResource("TextSecondaryBrush");

        ChatToggleBtn.Background = _activeViewIndex == 1 ? activeBg : MediaBrushes.Transparent;
        ChatToggleIcon.Stroke = _activeViewIndex == 1 ? accentStroke : mutedStroke;

        ToolsToggleBtn.Background = _activeViewIndex == 2 ? activeBg : MediaBrushes.Transparent;
        ToolsToggleIcon.Stroke = _activeViewIndex == 2 ? accentStroke : mutedStroke;

        SettingsToggleBtn.Background = _activeViewIndex == 3 ? activeBg : MediaBrushes.Transparent;
        SettingsToggleIcon.Stroke = _activeViewIndex == 3 ? accentStroke : mutedStroke;

        if (refreshNow)
        {
            RefreshCurrentVisibleTab(force: true);
            if (_isOpen)
                UpdateAdaptiveSizeAndPosition();
        }

        if (_isOpen && !_openedByHover && ChatView.Visibility == Visibility.Visible)
            ChatInputBox.Focus();
    }

    private void OnToggleChatClick(object sender, RoutedEventArgs e)
        => SelectTab(_activeViewIndex == 1 ? 0 : 1, refreshNow: true);

    private void OnToggleToolsClick(object sender, RoutedEventArgs e)
        => SelectTab(_activeViewIndex == 2 ? 0 : 2, refreshNow: true);

    private void OnToggleSettingsClick(object sender, RoutedEventArgs e)
        => SelectTab(_activeViewIndex == 3 ? 0 : 3, refreshNow: true);

    private void OnSubViewBackClick(object sender, RoutedEventArgs e)
        => SelectTab(0, refreshNow: true);

    private void OnRealignClick(object sender, RoutedEventArgs e)
    {
        RealignRequested?.Invoke();
        ShowToast("Posição da Ilha atualizada na barra de tarefas.", ToastKind.Info);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => HideFlyout();

    private void OnProjectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (ProjectCombo.SelectedItem is ProjectWorkspace proj)
        {
            _sessions.SetActiveProject(proj.Path);
            if (_activeThread is not null)
            {
                _activeThread.ProjectPath = proj.Path;
                _activeThread.ProjectName = proj.Name;
            }
            UpdateComposerProjectHint();
            if (ToolsView.Visibility == Visibility.Visible)
                RefreshToolsView(allowAsyncRefresh: false);
            if (ChatView.Visibility == Visibility.Visible)
            {
                RenderChatMessages(forceFullRebuild: true);
                UpdateChatPlaceholder();
            }
        }
    }

    private void OnAddProjectClick(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Selecione a pasta do projeto",
            UseDescriptionForTitle = true
        };

        _suppressAutoHide = true;
        try
        {
            if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                _sessions.AddOrPinProject(dlg.SelectedPath);
                var folderName = System.IO.Path.GetFileName(dlg.SelectedPath.TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(folderName)) folderName = dlg.SelectedPath;
                RefreshProjectPicker();
                if (ToolsView.Visibility == Visibility.Visible)
                    RefreshToolsView(allowAsyncRefresh: false);
                UpdateChatPlaceholder();
                ShowToast($"Pasta \"{folderName}\" adicionada e ativada.", ToastKind.Success);
            }
        }
        finally
        {
            _suppressAutoHide = false;
            if (_isOpen) Activate();
        }
    }

    private void OnThreadSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (ThreadCombo.SelectedItem is ChatThread t)
        {
            _activeThread = t;
            RefreshChatView();
        }
    }

    private void OnNewThreadClick(object sender, RoutedEventArgs e) => CreateNewThreadIfNeeded();

    private void CreateNewThreadIfNeeded()
    {
        if (_activeThread is not null && _activeThread.Messages.Count == 0)
        {
            ChatInputBox.Focus();
            return;
        }
        var proj = GetSelectedProject();
        var prov = _activeThread?.Provider ?? _settings.Current.DefaultChatProvider;
        _activeThread = _chat.CreateThread(prov, proj.Path, proj.Name);
        RefreshChatView();
        ChatInputBox.Focus();
    }

    private void OnDeleteThreadClick(object sender, RoutedEventArgs e)
    {
        if (_activeThread is null) return;
        var deleted = _chat.DeleteThread(_activeThread.Id);
        _activeThread = null;
        RefreshChatView();

        if (deleted is not null && deleted.Messages.Count > 0)
        {
            ShowToast($"Conversa \"{deleted.Title}\" excluída.", ToastKind.Info, "Desfazer", () =>
            {
                _chat.RestoreThread(deleted);
                _activeThread = deleted;
                RefreshChatView();
            });
        }
    }

    private void OnDynamicChatProviderChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressSelectionEvents || _activeThread is null) return;
        if (sender is WpfRadioButton rb && rb.Tag is ProviderKind next)
        {
            if (_activeThread.Provider != next)
            {
                _activeThread.Provider = next;
                _activeThread.ProviderSessionId = null;
            }
            _settings.Update(s => s.DefaultChatProvider = next);
            RefreshChatView();
            ChatInputBox.Focus();
        }
    }

    private void UpdateChatPlaceholder(bool? hasInstalledCli = null)
    {
        if (ChatPlaceholderText is null) return;
        bool hasCli = hasInstalledCli ?? GetAvailableChatProviders().Count > 0;
        if (!hasCli)
        {
            ChatPlaceholderText.Text = "Nenhum CLI instalado no PATH...";
        }
        else
        {
            var prov = _activeThread?.Provider ?? ProviderKind.Claude;
            var profile = BrandCatalog.Get(BrandCatalog.FromCliProvider(prov));
            bool hasMemory = !string.IsNullOrWhiteSpace(_activeThread?.ProviderSessionId);
            ChatPlaceholderText.Text = hasMemory
                ? $"Continuar conversa com {profile.ShortName}..."
                : $"Pergunte ao {profile.ShortName}...";
        }
        ChatPlaceholderText.Visibility = string.IsNullOrEmpty(ChatInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateComposerProjectHint()
    {
        if (ComposerProjectHint is null) return;
        var proj = GetSelectedProject();
        ComposerProjectHint.Text = $"pasta: {proj.Name}";
    }

    private void OnChatInputFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ChatInputBorder is null) return;
        if (ChatInputBox.IsKeyboardFocused)
        {
            var prov = _activeThread?.Provider ?? ProviderKind.Claude;
            var brandColor = ThemeService.GetBrandColor(BrandCatalog.FromCliProvider(prov), ActiveTheme.IsDark);
            ChatInputBorder.BorderBrush = CreateFrozenBrush(brandColor);
        }
        else
        {
            ChatInputBorder.BorderBrush = (MediaBrush)FindResource("FlyoutBorderBrush");
        }
    }

    private void OnChatInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ChatPlaceholderText is not null)
            ChatPlaceholderText.Visibility = string.IsNullOrEmpty(ChatInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateSendButtonState();
    }

    private void OnOpenActiveProviderClick(object sender, RoutedEventArgs e)
    {
        var prov = _activeThread?.Provider ?? ProviderKind.Claude;
        var proj = GetSelectedProject();
        bool ok = _launcher.LaunchInteractiveCli(prov, proj.Path);
        if (ok)
            HideFlyout();
        else
            ShowToast("Não foi possível abrir o CLI no terminal.", ToastKind.Error);
    }

    private void OnChatInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            _ = SendCurrentPromptAsync();
        }
    }

    private void OnSendChatClick(object sender, RoutedEventArgs e)
    {
        if (_chat.IsStreaming)
        {
            _chat.CancelActiveTurn();
            return;
        }
        _ = SendCurrentPromptAsync();
    }

    private async Task SendCurrentPromptAsync()
    {
        var text = ChatInputBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        ChatInputBox.Text = string.Empty;
        await SendPromptTextAsync(text);
    }

    private async Task SendPromptTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_launcher.GetInstalledChatProviders().Count == 0)
        {
            ShowToast("Nenhum CLI de IA instalado no PATH.", ToastKind.Error);
            return;
        }

        var proj = GetSelectedProject();
        _activeThread ??= _chat.CreateThread(_settings.Current.DefaultChatProvider, proj.Path, proj.Name);
        _activeThread.ProjectPath = proj.Path;
        _activeThread.ProjectName = proj.Name;

        await _chat.SendMessageAsync(_activeThread, text, () => Dispatcher.BeginInvoke(() => RenderChatMessages(forceFullRebuild: false)));
    }

    private void RefreshUpdateStatusUi()
    {
        VersionTitleText.Text = $"Taskbar Agent v{UpdateService.CurrentVersionString}";
        var res = _updates.LatestResult;
        if (_updateCheckInFlight)
        {
            VersionStatusText.Text = "Verificando...";
            VersionStatusText.Foreground = (MediaBrush)FindResource("TextMutedBrush");
            UpdateActionBtn.IsEnabled = false;
            UpdateActionBtn.Content = "Verificando";
            return;
        }

        UpdateActionBtn.IsEnabled = true;
        if (res is { UpdateAvailable: true })
        {
            VersionStatusText.Text = res.Summary ?? $"Nova versão v{res.LatestVersion} disponível";
            VersionStatusText.Foreground = (MediaBrush)FindResource("AccentTextBrush");
            UpdateActionBtn.Style = (Style)FindResource("AccentButtonStyle");
            UpdateActionBtn.Content = "Atualizar";
        }
        else
        {
            VersionStatusText.Text = res?.Summary ?? "Atualizado";
            VersionStatusText.Foreground = (MediaBrush)FindResource("TextMutedBrush");
            UpdateActionBtn.Style = (Style)FindResource("FlatButtonStyle");
            UpdateActionBtn.Content = "Verificar";
        }
    }

    private async void OnUpdateActionClick(object sender, RoutedEventArgs e)
    {
        if (_updateCheckInFlight) return;

        var currentRes = _updates.LatestResult;
        if (currentRes is { UpdateAvailable: true })
        {
            _updateCheckInFlight = true;
            RefreshUpdateStatusUi();
            var (started, msg) = await _updates.ApplyUpdateAndRestartAsync(currentRes);
            _updateCheckInFlight = false;
            RefreshUpdateStatusUi();
            ShowToast(msg, started ? ToastKind.Success : ToastKind.Error);
            if (started && (!string.IsNullOrWhiteSpace(currentRes.DownloadUrl) || currentRes.IsGitRepoUpdate))
            {
                await Task.Delay(700);
                RestartForUpdateRequested?.Invoke();
            }
            return;
        }

        _updateCheckInFlight = true;
        RefreshUpdateStatusUi();
        var next = await _updates.CheckForUpdatesAsync(force: true);
        _updateCheckInFlight = false;
        RefreshUpdateStatusUi();
        ShowToast(next.Summary ?? "Verificação concluída.", next.UpdateAvailable ? ToastKind.Info : ToastKind.Success);
    }

    private void OnReplaceNotificationsToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        bool wantReplace = ReplaceNotificationsCheck.IsChecked == true;
        if (wantReplace)
        {
            var (ok, _, msg) = _notifications.Enable();
            _settings.Update(s =>
            {
                s.NotificationReplacementPrompted = true;
                s.ReplaceWindowsNotifications = ok;
            });
            _suppressSelectionEvents = true;
            ReplaceNotificationsCheck.IsChecked = ok;
            _suppressSelectionEvents = false;
            ShowToast(msg, ok ? ToastKind.Success : ToastKind.Error);
        }
        else
        {
            var (ok, _, msg) = _notifications.Disable();
            _settings.Update(s => s.ReplaceWindowsNotifications = false);
            ShowToast(msg, ok ? ToastKind.Info : ToastKind.Error);
        }
    }

    private void OnSettingComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        _settings.Update(s =>
        {
            if (ThemeCombo.SelectedItem is ComboBoxItem ti && Enum.TryParse<AppThemeMode>(ti.Tag?.ToString(), out var tm))
                s.Theme = tm;
            if (ShellStyleCombo.SelectedItem is ComboBoxItem si && Enum.TryParse<ShellStyleMode>(si.Tag?.ToString(), out var sm))
                s.ShellStyle = sm;
            if (PositionCombo.SelectedItem is ComboBoxItem pi && Enum.TryParse<IslandPositionMode>(pi.Tag?.ToString(), out var pm))
                s.PositionMode = pm;
            if (PresenceCombo.SelectedItem is ComboBoxItem pri && Enum.TryParse<IslandPresenceMode>(pri.Tag?.ToString(), out var prm))
                s.PresenceMode = prm;
        });
    }

    private void OnToggleSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        _settings.Update(s =>
        {
            s.AutoLaunchWithAgent = AutoWakeCheck.IsChecked == true;
            s.SilentMode = SilentModeCheck.IsChecked == true;
            s.OpenOnHover = HoverOpenCheck.IsChecked == true;
            s.CoverWeatherWidget = CoverWeatherCheck.IsChecked == true;
            s.EnableSubtleSounds = SubtleSoundsCheck.IsChecked == true;
            s.HideInFullscreen = FullscreenCheck.IsChecked == true;
            s.StartWithWindows = StartupCheck.IsChecked == true;
            s.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;
        });
    }

    private static string ShortenFolderPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return string.Empty;
        try
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile) && fullPath.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
            {
                var rel = fullPath[userProfile.Length..].TrimStart('\\', '/');
                return string.IsNullOrWhiteSpace(rel) ? "~" : $"~\\{rel}";
            }
        }
        catch { }
        return fullPath;
    }

    private static void SelectComboByTag(WpfComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private static SolidColorBrush CreateFrozenBrush(MediaColor color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static MediaColor BlendColor(MediaColor a, MediaColor b, double ratio)
    {
        byte r = (byte)Math.Clamp(a.R + (b.R - a.R) * ratio, 0, 255);
        byte g = (byte)Math.Clamp(a.G + (b.G - a.G) * ratio, 0, 255);
        byte bl = (byte)Math.Clamp(a.B + (b.B - a.B) * ratio, 0, 255);
        return MediaColor.FromRgb(r, g, bl);
    }
}
