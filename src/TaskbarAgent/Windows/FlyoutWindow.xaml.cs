using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using TaskbarAgent.Controls;
using TaskbarAgent.Models;
using TaskbarAgent.Native;
using TaskbarAgent.Services;
using Forms = System.Windows.Forms;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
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

    private ChatThread? _activeThread;
    private bool _suppressSelectionEvents;
    private bool _isOpen;
    private bool _settingsOpen;
    private nint _hwnd;

    public event Action<bool>? OpenStateChanged;
    public bool IsFlyoutOpen => _isOpen;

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

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.ApplyToolWindowStyles(_hwnd, noActivate: false);
            ApplyDwm(_theme.Current);
        };

        Deactivated += (_, _) =>
        {
            if (_isOpen) HideFlyout();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (_settingsOpen)
                {
                    _settingsOpen = false;
                    TabAgents.IsChecked = true;
                    UpdateVisibleTab();
                }
                else
                {
                    HideFlyout();
                }
                e.Handled = true;
            }
        };

        _theme.ThemeChanged += t => Dispatcher.BeginInvoke(() => ApplyDwm(t));
        _sessions.StateChanged += () => Dispatcher.BeginInvoke(RefreshLiveViews);
        _chat.ThreadsChanged += () => Dispatcher.BeginInvoke(RefreshChatView);
    }

    public void ShowAnchored(TaskbarGeometry geo, Rect islandRectDip, int? selectTab = null)
    {
        if (selectTab.HasValue)
            SelectTab(selectTab.Value);

        RefreshAll();

        var bounds = _anchor.ComputeFlyoutBoundsDip(geo, islandRectDip, Width, Height, _theme.Current.IsWindows11);
        Left = bounds.Left;
        Top = bounds.Top;

        _isOpen = true;
        OpenStateChanged?.Invoke(true);

        Show();
        Activate();

        double startX = geo.Edge == TaskbarEdge.Left ? -10 : (geo.Edge == TaskbarEdge.Right ? 10 : 0);
        double startY = geo.Edge == TaskbarEdge.Top ? -10 : (geo.Edge == TaskbarEdge.Bottom ? 10 : 0);

        SlideTransform.X = startX;
        SlideTransform.Y = startY;
        OuterShell.Opacity = 0.0;

        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startX, 0, dur) { EasingFunction = ease });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0, dur) { EasingFunction = ease });
        OuterShell.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
    }

    public void HideFlyout()
    {
        if (!_isOpen) return;
        _isOpen = false;
        Hide();
        OpenStateChanged?.Invoke(false);
    }

    public void SelectTab(int tabIndex)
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
            switch (tabIndex)
            {
                case 0: TabAgents.IsChecked = true; break;
                case 1: TabChat.IsChecked = true; break;
                case 2: TabTools.IsChecked = true; break;
            }
        }
        UpdateVisibleTab();
    }

    public void PrepareForSnapshot(int tabIndex, ShellThemeSnapshot theme)
    {
        ApplyDwm(theme);
        RefreshAll();
        SelectTab(tabIndex);
        SlideTransform.X = 0;
        SlideTransform.Y = 0;
        OuterShell.Opacity = 1.0;
    }

    private void ApplyDwm(ShellThemeSnapshot theme)
    {
        if (_hwnd != nint.Zero)
            Win32Native.ApplyDwmShellChrome(_hwnd, theme.IsDark, theme.IsWindows11, useAcrylic: false, theme.FlyoutBorder);
        OuterShell.CornerRadius = theme.FlyoutCornerRadius;
        OuterShell.Margin = theme.IsWindows11 ? new Thickness(6) : new Thickness(0);
    }

    private void RefreshAll()
    {
        RefreshProjectPicker();
        RefreshLiveViews();
        RefreshChatView();
        RefreshToolsView();
        RefreshSettingsView();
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

    private void RefreshLiveViews()
    {
        var sessions = _sessions.GetSessions();
        var primary = _sessions.GetPrimarySession();
        int unread = _sessions.GetUnreadNotificationCount();
        TabAgents.Content = unread > 0 ? $"Avisos ({unread})" : "Avisos";

        AgentsListPanel.Children.Clear();

        if (sessions.Count == 0)
        {
            var emptyBox = new Border
            {
                CornerRadius = _theme.Current.ControlCornerRadius,
                Background = (System.Windows.Media.Brush)FindResource("FlyoutElevatedBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("FlyoutBorderBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 16, 14, 16),
                Margin = new Thickness(0, 6, 0, 0)
            };
            var emptyStack = new StackPanel();
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Tudo tranquilo",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Avisos de conclusão, erro e pedidos de aprovação dos seus agentes aparecerão aqui no lugar de popups.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 4, 0, 0)
            });
            emptyBox.Child = emptyStack;
            AgentsListPanel.Children.Add(emptyBox);
            return;
        }

        bool hasDismissable = sessions.Any(s => s.IsActionableAlert);
        if (hasDismissable)
        {
            var bar = new DockPanel { Margin = new Thickness(2, 0, 2, 8) };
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

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 6, 8) };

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
                FontSize = 11,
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
                Padding = new Thickness(8, 3, 8, 3),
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
            var dismissBtn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("GhostButtonStyle"),
                Content = "✕",
                FontSize = 10.5,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(2, 0, 0, 0),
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

            // Ensure active thread uses an installed provider if empty
            if (_activeThread.Messages.Count == 0 && installedProviders.Count > 0 && !installedProviders.Contains(_activeThread.Provider))
                _activeThread.Provider = defaultProv;

            // Dynamically build provider pills ONLY for installed CLIs!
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

            // Auto-hide thread dropdown when there's only 1 empty thread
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
                Margin = new Thickness(0, 96, 0, 20)
            };

            var mascot = new MascotView
            {
                Provider = prov,
                AgentState = AgentState.Ready,
                Animate = true,
                Width = 28,
                Height = 23,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 8)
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
            return;
        }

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

    private void RefreshToolsView()
    {
        // Strictly ONLY installed tools — zero gray uninstalled items!
        var tools = _launcher.GetTools(forceRefresh: true).Where(t => t.IsInstalled).ToList();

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
                RefreshToolsView();
                RenderChatMessages();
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

    private void UpdateVisibleTab()
    {
        if (ChatView is null) return;
        SettingsView.Visibility = _settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        AgentsView.Visibility = !_settingsOpen && TabAgents.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ChatView.Visibility = !_settingsOpen && TabChat.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ToolsView.Visibility = !_settingsOpen && TabTools.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        SettingsToggleBtn.Background = _settingsOpen
            ? (System.Windows.Media.Brush)FindResource("FlyoutControlHoverBrush")
            : System.Windows.Media.Brushes.Transparent;

        if (ChatView.Visibility == Visibility.Visible) ChatInputBox.Focus();
    }

    private void OnNavTabChecked(object sender, RoutedEventArgs e)
    {
        _settingsOpen = false;
        UpdateVisibleTab();
    }

    private void OnToggleSettingsClick(object sender, RoutedEventArgs e)
    {
        _settingsOpen = !_settingsOpen;
        if (_settingsOpen)
        {
            TabAgents.IsChecked = false;
            TabChat.IsChecked = false;
            TabTools.IsChecked = false;
            RefreshSettingsView();
        }
        else if (TabAgents.IsChecked != true && TabChat.IsChecked != true && TabTools.IsChecked != true)
        {
            TabAgents.IsChecked = true;
        }
        UpdateVisibleTab();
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
            RefreshToolsView();
            RenderChatMessages();
            UpdateChatPlaceholder();
        }
    }

    private void OnAddProjectClick(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Selecione a pasta do projeto",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _sessions.AddOrPinProject(dlg.SelectedPath);
            RefreshProjectPicker();
            RefreshToolsView();
            UpdateChatPlaceholder();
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
