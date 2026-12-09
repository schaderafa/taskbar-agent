using System.Windows;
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
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using MediaSize = System.Windows.Size;
using Orientation = System.Windows.Controls.Orientation;

namespace TaskbarAgent.Windows;

public partial class FlyoutWindow : Window
{
    private readonly SettingsService _settings;
    private readonly ThemeService _theme;
    private readonly TaskbarAnchorService _anchor;
    private readonly SessionMonitorService _sessions;
    private readonly ToolLauncherService _launcher;
    private readonly ChatRunnerService _chat;
    private readonly HookManagerService _hooks;

    private readonly DispatcherTimer _hoverCloseTimer;

    private ChatThread? _activeThread;
    private TaskbarGeometry? _lastGeo;
    private Rect _lastIslandRectDip;
    private bool _suppressSelectionEvents;
    private bool _suppressAutoHide;
    private bool _isOpen;
    private bool _openedByHover;
    private bool _settingsOpen;
    private nint _hwnd;
    private long _lastDeactivatedHideTickMs;
    private string _lastRenderedSessionsSig = string.Empty;
    private bool _toolsRefreshInFlight;

    public event Action<bool>? OpenStateChanged;
    public Func<bool>? IsTriggerHovered { get; set; }

    public bool IsFlyoutOpen => _isOpen;
    public bool IsOpenedByHover => _openedByHover;
    public bool IsSettingsOpen => _settingsOpen;

    public bool WasJustDismissedByDeactivation(int cooldownMs = 320)
        => (Environment.TickCount64 - _lastDeactivatedHideTickMs) <= cooldownMs;

    public FlyoutWindow(
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions,
        ToolLauncherService launcher,
        ChatRunnerService chat,
        HookManagerService hooks)
    {
        InitializeComponent();
        _settings = settings;
        _theme = theme;
        _anchor = anchor;
        _sessions = sessions;
        _launcher = launcher;
        _chat = chat;
        _hooks = hooks;

        // NN/g hover-exit grace period (380ms) so hover-opened previews never stick open
        _hoverCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _hoverCloseTimer.Tick += (_, _) =>
        {
            _hoverCloseTimer.Stop();
            if (_isOpen && _openedByHover && !IsMouseOver && !(IsTriggerHovered?.Invoke() ?? false))
                HideFlyout();
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.ApplyToolWindowStyles(_hwnd, noActivate: false);
            ApplyDwm(_theme.Current);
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

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                HandleEscapeKey();
                e.Handled = true;
            }
        };

        _theme.ThemeChanged += t => Dispatcher.BeginInvoke(() =>
        {
            ApplyDwm(t);
            if (_isOpen) UpdateAdaptiveSizeAndPosition();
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
        if (_settingsOpen)
        {
            _settingsOpen = false;
            _suppressSelectionEvents = true;
            TabAgents.IsChecked = true;
            _suppressSelectionEvents = false;
            UpdateVisibleTab();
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

        if (selectTab.HasValue)
            SelectTab(selectTab.Value, refreshNow: false);

        // Fast lazy refresh: ONLY refresh the visible tab + lightweight project picker (<15ms, zero UI freeze!)
        RefreshProjectPicker();
        RefreshCurrentVisibleTab(force: true);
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
        _suppressSelectionEvents = true;
        try
        {
            _settingsOpen = tabIndex == 3;
            if (_settingsOpen)
            {
                TabAgents.IsChecked = false;
                TabChat.IsChecked = false;
                TabTools.IsChecked = false;
            }
            else
            {
                TabAgents.IsChecked = tabIndex == 0;
                TabChat.IsChecked = tabIndex == 1;
                TabTools.IsChecked = tabIndex == 2;
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        UpdateVisibleTab(refreshNow);
    }

    public void PrepareForSnapshot(int tabIndex, ShellThemeSnapshot theme)
    {
        _lastGeo = new TaskbarGeometry
        {
            Edge = TaskbarEdge.Bottom,
            TaskbarRectPx = new Rect(0, 1032, 1920, 48),
            MonitorBoundsPx = new Rect(0, 0, 1920, 1080),
            DpiScale = 1.0
        };
        _lastIslandRectDip = new Rect(1500, 1032, 220, 40);

        ApplyDwm(theme);
        RefreshProjectPicker();
        SelectTab(tabIndex, refreshNow: true);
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
        bool isWin11 = isWin11Override ?? _theme.Current.IsWindows11;
        double outerPad = isWin11 ? 12.0 : 0.0; // OuterShell Margin=6 on Win11, 0 on Win10

        double targetWidth = ChatView.Visibility == Visibility.Visible ? 380 : 360;
        if (isWin11) targetWidth += outerPad;

        double maxH = _lastGeo is not null
            ? _anchor.GetMaxFlyoutHeightDip(_lastGeo, isWin11)
            : 480;

        double contentWidth = targetWidth - outerPad - 2;
        double chromeHeight = 90; // Top bar (~44) + 3-tab bar (~40) + borders

        double bodyHeight;
        if (AgentsView.Visibility == Visibility.Visible)
        {
            AgentsListPanel.Measure(new MediaSize(contentWidth - 28, double.PositiveInfinity));
            bodyHeight = Math.Max(82, AgentsListPanel.DesiredSize.Height + 22);
        }
        else if (ChatView.Visibility == Visibility.Visible)
        {
            bool hasMsgs = _activeThread is not null && _activeThread.Messages.Count > 0;
            if (!hasMsgs)
            {
                bodyHeight = 198; // Compact welcoming composer (no 480px empty void!)
            }
            else
            {
                ChatMessagesPanel.Measure(new MediaSize(contentWidth - 28, double.PositiveInfinity));
                double msgsH = ChatMessagesPanel.DesiredSize.Height + 16;
                // Provider bar (~38) + ThreadBar (~34) + Composer (~58)
                bodyHeight = Math.Clamp(132 + msgsH, 270, maxH - chromeHeight - outerPad);
            }
        }
        else if (ToolsView.Visibility == Visibility.Visible)
        {
            if (ToolsView.Content is UIElement toolsContent)
            {
                toolsContent.Measure(new MediaSize(contentWidth - 28, double.PositiveInfinity));
                bodyHeight = Math.Max(150, toolsContent.DesiredSize.Height + 24);
            }
            else
            {
                bodyHeight = 260;
            }
        }
        else
        {
            // SettingsView
            if (SettingsView.Content is UIElement settingsContent)
            {
                settingsContent.Measure(new MediaSize(contentWidth - 28, double.PositiveInfinity));
                bodyHeight = Math.Max(220, settingsContent.DesiredSize.Height + 26);
            }
            else
            {
                bodyHeight = 320;
            }
        }

        double targetHeight = Math.Clamp(Math.Ceiling(chromeHeight + bodyHeight + outerPad), 174, maxH);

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
        }
        else
        {
            // Crisp flush Windows 10 shell flyout (no clipped shadow overhead!)
            OuterShell.Margin = new Thickness(0);
            OuterShell.Effect = null;
        }
    }

    private void RefreshCurrentVisibleTab(bool force)
    {
        if (_settingsOpen || SettingsView.Visibility == Visibility.Visible)
            RefreshSettingsView();
        else if (AgentsView.Visibility == Visibility.Visible)
            RefreshLiveViews(force);
        else if (ChatView.Visibility == Visibility.Visible)
            RefreshChatView();
        else if (ToolsView.Visibility == Visibility.Visible)
            RefreshToolsView(allowAsyncRefresh: true);
    }

    private void RefreshProjectPicker()
    {
        _suppressSelectionEvents = true;
        try
        {
            var projects = _sessions.GetProjects();
            ProjectCombo.ItemsSource = projects;

            var active = projects.FirstOrDefault(p =>
                string.Equals(p.Path, _settings.Current.ActiveProjectPath, StringComparison.OrdinalIgnoreCase))
                ?? projects.FirstOrDefault();

            if (active is not null)
                ProjectCombo.SelectedItem = active;
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void RefreshLiveViews(bool force)
    {
        var sessions = _sessions.GetSessions();
        var primary = _sessions.GetPrimarySession();
        int unread = _sessions.GetUnreadNotificationCount();
        TabAgents.Content = unread > 0 ? $"Avisos ({unread})" : "Avisos";

        // Diff guard: NEVER clear/recreate visual buttons while unchanged (prevents swallowing clicks!)
        var sig = string.Join("|", sessions.Select(s =>
            $"{s.Id}:{(int)s.State}:{s.Headline}:{s.Detail}:{s.UnreadNotification}:{s.WindowHandle != nint.Zero}"))
            + $"#{primary.Id}#{unread}";
        if (!force && sig == _lastRenderedSessionsSig)
            return;
        _lastRenderedSessionsSig = sig;

        AgentsListPanel.Children.Clear();

        if (sessions.Count == 0)
        {
            var emptyBox = new Border
            {
                CornerRadius = _theme.Current.ControlCornerRadius,
                Background = (System.Windows.Media.Brush)FindResource("FlyoutElevatedBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("FlyoutBorderBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 12, 12, 12),
                Margin = new Thickness(0, 2, 0, 0)
            };
            var emptyStack = new StackPanel();
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Tudo tranquilo",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Avisos de conclusão, erro e aprovação aparecem aqui no lugar de popups.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            emptyBox.Child = emptyStack;
            AgentsListPanel.Children.Add(emptyBox);
        }
        else
        {
            bool hasDismissable = sessions.Any(s => s.IsActionableAlert);
            if (hasDismissable)
            {
                var bar = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
                var clearBtn = new System.Windows.Controls.Button
                {
                    Style = (Style)FindResource("GhostButtonStyle"),
                    Content = "Limpar avisos",
                    FontSize = 11,
                    Foreground = (System.Windows.Media.Brush)FindResource("AccentTextBrush"),
                    Padding = new Thickness(6, 2, 6, 2)
                };
                clearBtn.Click += (_, _) => _sessions.DismissAllNotifications();
                DockPanel.SetDock(clearBtn, Dock.Right);
                bar.Children.Add(clearBtn);

                bar.Children.Add(new TextBlock
                {
                    Text = unread > 0 ? $"{unread} aviso(s) pendente(s)" : "Em andamento",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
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

        if (_isOpen && AgentsView.Visibility == Visibility.Visible)
            UpdateAdaptiveSizeAndPosition();
    }

    private UIElement BuildSessionRow(AgentSession session, bool isPrimary)
    {
        var stripeColor = session.State switch
        {
            AgentState.WaitingInput => MediaColor.FromRgb(0xFF, 0xB9, 0x00),
            AgentState.Error => MediaColor.FromRgb(0xE8, 0x11, 0x23),
            AgentState.Done => MediaColor.FromRgb(0x16, 0xC6, 0x0C),
            _ => ThemeService.GetProviderColor(session.Provider, _theme.Current.IsDark)
        };

        var rowBorder = new Border
        {
            CornerRadius = _theme.Current.ControlCornerRadius,
            Background = (isPrimary || session.IsActionableAlert)
                ? (System.Windows.Media.Brush)FindResource("FlyoutElevatedBrush")
                : System.Windows.Media.Brushes.Transparent,
            BorderBrush = (isPrimary || session.IsActionableAlert)
                ? (System.Windows.Media.Brush)FindResource("FlyoutBorderBrush")
                : System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var stripe = new Border { Background = new SolidColorBrush(stripeColor) };
        Grid.SetColumn(stripe, 0);
        grid.Children.Add(stripe);

        var mascot = new MascotView
        {
            Provider = session.Provider,
            AgentState = session.State,
            Animate = true,
            Width = 22,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 8, 9, 8)
        };
        mascot.ApplyTheme(_theme.Current.IsDark, _theme.Current.AccentColor);
        Grid.SetColumn(mascot, 1);
        grid.Children.Add(mascot);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7, 6, 7) };

        var titleText = session.SourceName;
        var stateSuffix = $" · {session.Headline}";

        var topLine = new DockPanel();
        topLine.Children.Add(new TextBlock
        {
            Text = titleText,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        });
        topLine.Children.Add(new TextBlock
        {
            Text = stateSuffix,
            FontSize = 11.5,
            FontWeight = session.IsActionableAlert ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = session.IsActionableAlert
                ? new SolidColorBrush(stripeColor)
                : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush")
        });
        textStack.Children.Add(topLine);

        var sub = string.IsNullOrWhiteSpace(session.Detail) ? session.ProjectName : session.Detail;
        if (!string.IsNullOrWhiteSpace(sub))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11.2,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 32,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 4, 0)
            });
        }

        Grid.SetColumn(textStack, 2);
        grid.Children.Add(textStack);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };

        if (session.WindowHandle != nint.Zero)
        {
            var focusBtn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("FlatButtonStyle"),
                Content = "Focar",
                FontSize = 11,
                MinHeight = 26,
                Padding = new Thickness(9, 3, 9, 3),
                VerticalAlignment = VerticalAlignment.Center
            };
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
            var dismissBtn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("GhostButtonStyle"),
                Content = "✕",
                FontSize = 11,
                MinWidth = 26,
                MinHeight = 26,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(3, 0, 0, 0),
                ToolTip = "Dispensar aviso",
                VerticalAlignment = VerticalAlignment.Center
            };
            dismissBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _sessions.DismissSession(session.Id);
            };
            actions.Children.Add(dismissBtn);
        }

        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        rowBorder.Child = grid;
        rowBorder.MouseLeftButtonUp += (_, _) =>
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

        return rowBorder;
    }

    private void RefreshChatView()
    {
        _suppressSelectionEvents = true;
        try
        {
            var installedProviders = _launcher.GetInstalledChatProviders();
            var defaultProv = installedProviders.Contains(_settings.Current.DefaultChatProvider)
                ? _settings.Current.DefaultChatProvider
                : (installedProviders.Count > 0 ? installedProviders[0] : ProviderKind.Claude);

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

            if (_activeThread.Messages.Count == 0 && installedProviders.Count > 0 && !installedProviders.Contains(_activeThread.Provider))
                _activeThread.Provider = defaultProv;

            InstalledProvidersPanel.Children.Clear();
            foreach (var prov in installedProviders)
            {
                var rb = new System.Windows.Controls.RadioButton
                {
                    Style = (Style)FindResource("NavTabStyle"),
                    GroupName = "ChatProv",
                    Content = prov.ToString(),
                    Tag = prov,
                    Padding = new Thickness(9, 4, 9, 4),
                    IsChecked = _activeThread.Provider == prov
                };
                rb.Checked += OnDynamicChatProviderChecked;
                InstalledProvidersPanel.Children.Add(rb);
            }

            OpenProviderBtn.Visibility = installedProviders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            bool showThreadBar = threads.Count > 1 || _activeThread.Messages.Count > 0;
            ThreadBar.Visibility = showThreadBar ? Visibility.Visible : Visibility.Collapsed;
            ThreadCombo.ItemsSource = threads;
            ThreadCombo.SelectedItem = _activeThread;

            UpdateChatPlaceholder();
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        RenderChatMessages();
    }

    private void RenderChatMessages()
    {
        ChatMessagesPanel.Children.Clear();
        SendChatBtn.Content = _chat.IsStreaming ? "Parar" : "Enviar";

        if (_activeThread is null || _activeThread.Messages.Count == 0)
        {
            var prov = _activeThread?.Provider ?? ProviderKind.Claude;
            var proj = GetSelectedProject();
            var empty = new StackPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 18, 0, 14)
            };

            var mascot = new MascotView
            {
                Provider = prov,
                AgentState = AgentState.Ready,
                Animate = true,
                Width = 26,
                Height = 22,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6)
            };
            mascot.ApplyTheme(_theme.Current.IsDark, _theme.Current.AccentColor);
            empty.Children.Add(mascot);

            empty.Children.Add(new TextBlock
            {
                Text = proj.Name,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush")
            });

            ChatMessagesPanel.Children.Add(empty);
        }
        else
        {
            foreach (var msg in _activeThread.Messages)
            {
                bool isUser = msg.Role == "user";
                var bubble = new Border
                {
                    CornerRadius = _theme.Current.ControlCornerRadius,
                    Background = isUser
                        ? (System.Windows.Media.Brush)FindResource("AccentSubtleBrush")
                        : (System.Windows.Media.Brush)FindResource("FlyoutElevatedBrush"),
                    BorderBrush = msg.IsError
                        ? (System.Windows.Media.Brush)FindResource("ErrorAccentBrush")
                        : (isUser ? System.Windows.Media.Brushes.Transparent : (System.Windows.Media.Brush)FindResource("FlyoutBorderBrush")),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = isUser ? new Thickness(42, 0, 0, 8) : new Thickness(0, 0, 20, 8),
                    HorizontalAlignment = isUser ? System.Windows.HorizontalAlignment.Right : System.Windows.HorizontalAlignment.Stretch
                };

                var stack = new StackPanel();
                if (!isUser)
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = msg.IsStreaming ? $"{_activeThread.Provider}..." : _activeThread.Provider.ToString(),
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(ThemeService.GetProviderColor(_activeThread.Provider, _theme.Current.IsDark)),
                        Margin = new Thickness(0, 0, 0, 3)
                    });
                }

                stack.Children.Add(new System.Windows.Controls.TextBox
                {
                    Text = string.IsNullOrEmpty(msg.Content) && msg.IsStreaming ? "Pensando..." : msg.Content,
                    IsReadOnly = true,
                    BorderThickness = new Thickness(0),
                    Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = msg.IsError
                        ? (System.Windows.Media.Brush)FindResource("ErrorAccentBrush")
                        : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                    FontFamily = (MediaFontFamily)FindResource("UiFontFamily"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Padding = new Thickness(0)
                });

                bubble.Child = stack;
                ChatMessagesPanel.Children.Add(bubble);
            }

            ChatScroll.ScrollToEnd();
        }

        if (_isOpen && ChatView.Visibility == Visibility.Visible)
            UpdateAdaptiveSizeAndPosition();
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
        var clis = tools.Where(x => x.Category == ToolCategory.Cli).OrderByDescending(x => x.IsRunning).ToList();
        var apps = tools.Where(x => x.Category == ToolCategory.App).OrderByDescending(x => x.IsRunning).ToList();
        var ides = tools.Where(x => x.Category == ToolCategory.Ide).OrderByDescending(x => x.IsRunning).ToList();

        CliSection.Visibility = clis.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AppSection.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IdeSection.Visibility = ides.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        CliLaunchersPanel.Children.Clear();
        AppLaunchersPanel.Children.Clear();
        IdeLaunchersPanel.Children.Clear();
        ProjectsListPanel.Children.Clear();

        foreach (var t in clis) CliLaunchersPanel.Children.Add(BuildToolChip(t));
        foreach (var t in apps) AppLaunchersPanel.Children.Add(BuildToolChip(t));
        foreach (var t in ides) IdeLaunchersPanel.Children.Add(BuildToolChip(t));

        var activeProj = GetSelectedProject();
        foreach (var p in _sessions.GetProjects())
        {
            bool isCurrent = string.Equals(p.Path, activeProj.Path, StringComparison.OrdinalIgnoreCase);
            var row = new Border
            {
                CornerRadius = _theme.Current.ControlCornerRadius,
                Background = isCurrent
                    ? (System.Windows.Media.Brush)FindResource("FlyoutElevatedBrush")
                    : System.Windows.Media.Brushes.Transparent,
                BorderBrush = isCurrent
                    ? (System.Windows.Media.Brush)FindResource("FlyoutBorderBrush")
                    : System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = p.Path
            };

            var dock = new DockPanel();
            if (p.IsOpenNow || isCurrent)
            {
                var rightTag = new TextBlock
                {
                    Text = p.IsOpenNow ? "Aberto" : "Ativo",
                    FontSize = 10.5,
                    FontWeight = p.IsOpenNow ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = p.IsOpenNow
                        ? new SolidColorBrush(MediaColor.FromRgb(0x3B, 0xC9, 0x83))
                        : (System.Windows.Media.Brush)FindResource("AccentTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(rightTag, Dock.Right);
                dock.Children.Add(rightTag);
            }

            dock.Children.Add(new TextBlock
            {
                Text = p.DisplayName,
                FontSize = 12,
                FontWeight = (p.IsOpenNow || isCurrent) ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });

            row.Child = dock;
            row.MouseLeftButtonUp += (_, _) =>
            {
                _sessions.SetActiveProject(p.Path);
                RefreshProjectPicker();
                RefreshToolsView(allowAsyncRefresh: false);
                UpdateChatPlaceholder();
            };
            ProjectsListPanel.Children.Add(row);
        }
    }

    private UIElement BuildToolChip(DetectedTool tool)
    {
        var btn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("FlatButtonStyle"),
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(10, 6, 10, 6),
            ToolTip = tool.IsRunning ? "Aberto — clicar para focar" : "Abrir"
        };

        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        if (tool.IsRunning)
        {
            stack.Children.Add(new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(MediaColor.FromRgb(0x3B, 0xC9, 0x83))
            });
        }
        stack.Children.Add(new TextBlock
        {
            Text = tool.Name,
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        });

        btn.Content = stack;
        btn.Click += (_, _) =>
        {
            var proj = GetSelectedProject();
            _launcher.LaunchTool(tool, proj.Path);
            HideFlyout();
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
            HoverOpenCheck.IsChecked = _settings.Current.OpenOnHover;
            CoverWeatherCheck.IsChecked = _settings.Current.CoverWeatherWidget;
            SubtleSoundsCheck.IsChecked = _settings.Current.EnableSubtleSounds;
            FullscreenCheck.IsChecked = _settings.Current.HideInFullscreen;
            StartupCheck.IsChecked = _settings.Current.StartWithWindows;
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        var installedHooks = _hooks.GetHookStatuses(_launcher);
        HooksSection.Visibility = installedHooks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HooksListPanel.Children.Clear();

        foreach (var h in installedHooks)
        {
            var row = new Border
            {
                CornerRadius = _theme.Current.ControlCornerRadius,
                Background = (System.Windows.Media.Brush)FindResource("FlyoutElevatedBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("FlyoutBorderBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var dock = new DockPanel();
            var btn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource(h.IsInstalled ? "GhostButtonStyle" : "FlatButtonStyle"),
                Content = h.IsInstalled ? "Desconectar" : "Conectar",
                FontSize = 11,
                Padding = new Thickness(10, 4, 10, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            btn.Click += (_, _) =>
            {
                _ = h.IsInstalled ? _hooks.UninstallHook(h.Provider) : _hooks.InstallHook(h.Provider);
                RefreshSettingsView();
            };
            DockPanel.SetDock(btn, Dock.Right);
            dock.Children.Add(btn);

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                Margin = new Thickness(0, 0, 8, 0),
                Fill = new SolidColorBrush(h.IsInstalled
                    ? MediaColor.FromRgb(0x3B, 0xC9, 0x83)
                    : ThemeService.GetProviderColor(h.Provider, _theme.Current.IsDark))
            });
            titleRow.Children.Add(new TextBlock
            {
                Text = h.DisplayName,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });

            dock.Children.Add(titleRow);
            row.Child = dock;
            HooksListPanel.Children.Add(row);
        }
    }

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
        SettingsView.Visibility = _settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        AgentsView.Visibility = !_settingsOpen && TabAgents.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ChatView.Visibility = !_settingsOpen && TabChat.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ToolsView.Visibility = !_settingsOpen && TabTools.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        SettingsToggleBtn.Background = _settingsOpen
            ? (System.Windows.Media.Brush)FindResource("FlyoutControlHoverBrush")
            : System.Windows.Media.Brushes.Transparent;

        if (refreshNow)
        {
            RefreshCurrentVisibleTab(force: true);
            if (_isOpen)
                UpdateAdaptiveSizeAndPosition();
        }

        if (_isOpen && !_openedByHover && ChatView.Visibility == Visibility.Visible)
            ChatInputBox.Focus();
    }

    private void OnNavTabChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        _settingsOpen = false;
        UpdateVisibleTab(refreshNow: true);
    }

    private void OnToggleSettingsClick(object sender, RoutedEventArgs e)
    {
        _settingsOpen = !_settingsOpen;
        _suppressSelectionEvents = true;
        try
        {
            if (_settingsOpen)
            {
                TabAgents.IsChecked = false;
                TabChat.IsChecked = false;
                TabTools.IsChecked = false;
            }
            else if (TabAgents.IsChecked != true && TabChat.IsChecked != true && TabTools.IsChecked != true)
            {
                TabAgents.IsChecked = true;
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
        UpdateVisibleTab(refreshNow: true);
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
            if (ToolsView.Visibility == Visibility.Visible)
                RefreshToolsView(allowAsyncRefresh: false);
            if (ChatView.Visibility == Visibility.Visible)
            {
                RenderChatMessages();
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
                RefreshProjectPicker();
                if (ToolsView.Visibility == Visibility.Visible)
                    RefreshToolsView(allowAsyncRefresh: false);
                UpdateChatPlaceholder();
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

    private void OnNewThreadClick(object sender, RoutedEventArgs e)
    {
        var proj = GetSelectedProject();
        var prov = _activeThread?.Provider ?? _settings.Current.DefaultChatProvider;
        _activeThread = _chat.CreateThread(prov, proj.Path, proj.Name);
        RefreshChatView();
    }

    private void OnDeleteThreadClick(object sender, RoutedEventArgs e)
    {
        if (_activeThread is null) return;
        _chat.DeleteThread(_activeThread.Id);
        _activeThread = null;
        RefreshChatView();
    }

    private void OnDynamicChatProviderChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressSelectionEvents || _activeThread is null) return;
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is ProviderKind next)
        {
            if (_activeThread.Provider != next)
            {
                _activeThread.Provider = next;
                _activeThread.ProviderSessionId = null;
            }
            _settings.Update(s => s.DefaultChatProvider = next);
            UpdateChatPlaceholder();
            RenderChatMessages();
        }
    }

    private void UpdateChatPlaceholder()
    {
        if (ChatPlaceholderText is null) return;
        var prov = _activeThread?.Provider ?? ProviderKind.Claude;
        bool hasMemory = !string.IsNullOrWhiteSpace(_activeThread?.ProviderSessionId);
        ChatPlaceholderText.Text = hasMemory
            ? $"Continuar conversa com {prov}..."
            : $"Pergunte ao {prov}...";
        ChatPlaceholderText.Visibility = string.IsNullOrEmpty(ChatInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnChatInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ChatPlaceholderText is not null)
            ChatPlaceholderText.Visibility = string.IsNullOrEmpty(ChatInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenActiveProviderClick(object sender, RoutedEventArgs e)
    {
        var prov = _activeThread?.Provider ?? ProviderKind.Claude;
        var proj = GetSelectedProject();
        _launcher.LaunchInteractiveCli(prov, proj.Path);
        HideFlyout();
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

        var proj = GetSelectedProject();
        _activeThread ??= _chat.CreateThread(_settings.Current.DefaultChatProvider, proj.Path, proj.Name);
        _activeThread.ProjectPath = proj.Path;
        _activeThread.ProjectName = proj.Name;

        ChatInputBox.Text = string.Empty;
        await _chat.SendMessageAsync(_activeThread, text, () => Dispatcher.BeginInvoke(RenderChatMessages));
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
        });
    }

    private void OnToggleSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        _settings.Update(s =>
        {
            s.OpenOnHover = HoverOpenCheck.IsChecked == true;
            s.CoverWeatherWidget = CoverWeatherCheck.IsChecked == true;
            s.EnableSubtleSounds = SubtleSoundsCheck.IsChecked == true;
            s.HideInFullscreen = FullscreenCheck.IsChecked == true;
            s.StartWithWindows = StartupCheck.IsChecked == true;
        });
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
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
}
