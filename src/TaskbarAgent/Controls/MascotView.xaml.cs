using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskbarAgent.Models;
using TaskbarAgent.Services;
using MediaColor = System.Windows.Media.Color;

namespace TaskbarAgent.Controls;

public partial class MascotView : System.Windows.Controls.UserControl
{
    private readonly DispatcherTimer _animTimer;
    private double _tick;
    private int _blinkCounter;
    private bool _isDark = true;

    public static readonly DependencyProperty ProviderProperty =
        DependencyProperty.Register(nameof(Provider), typeof(ProviderKind), typeof(MascotView),
            new PropertyMetadata(ProviderKind.Claude, OnVisualPropChanged));

    public static readonly DependencyProperty AgentStateProperty =
        DependencyProperty.Register(nameof(AgentState), typeof(AgentState), typeof(MascotView),
            new PropertyMetadata(AgentState.Ready, OnVisualPropChanged));

    public static readonly DependencyProperty AnimateProperty =
        DependencyProperty.Register(nameof(Animate), typeof(bool), typeof(MascotView),
            new PropertyMetadata(true, OnAnimateChanged));

    public ProviderKind Provider
    {
        get => (ProviderKind)GetValue(ProviderProperty);
        set => SetValue(ProviderProperty, value);
    }

    public AgentState AgentState
    {
        get => (AgentState)GetValue(AgentStateProperty);
        set => SetValue(AgentStateProperty, value);
    }

    public static readonly DependencyProperty BadgeCountProperty =
        DependencyProperty.Register(nameof(BadgeCount), typeof(int), typeof(MascotView),
            new PropertyMetadata(0, OnVisualPropChanged));

    public int BadgeCount
    {
        get => (int)GetValue(BadgeCountProperty);
        set => SetValue(BadgeCountProperty, value);
    }

    public bool Animate
    {
        get => (bool)GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public MascotView()
    {
        InitializeComponent();
        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50) // Smooth 20fps low-CPU taskbar micro-animation
        };
        _animTimer.Tick += OnAnimationTick;

        Loaded += (_, _) =>
        {
            ApplyVisuals();
            SyncTimerState();
        };
        Unloaded += (_, _) => _animTimer.Stop();
        IsVisibleChanged += (_, _) => SyncTimerState();
    }

    private void SyncTimerState()
    {
        if (Animate && IsLoaded && IsVisible)
        {
            if (!_animTimer.IsEnabled) _animTimer.Start();
        }
        else
        {
            if (_animTimer.IsEnabled) _animTimer.Stop();
        }
    }

    public void ApplyTheme(bool isDark, MediaColor accentColor)
    {
        _isDark = isDark;
        ApplyVisuals(accentColor);
    }

    private static void OnVisualPropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MascotView mv)
            mv.ApplyVisuals();
    }

    private static void OnAnimateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MascotView mv)
            mv.SyncTimerState();
    }

    private void ApplyVisuals(MediaColor? accentOverride = null)
    {
        ClaudeCanvas.Visibility = Provider == ProviderKind.Claude ? Visibility.Visible : Visibility.Collapsed;
        GeminiCanvas.Visibility = Provider is ProviderKind.Gemini or ProviderKind.Antigravity ? Visibility.Visible : Visibility.Collapsed;
        OpenAiCanvas.Visibility = Provider is ProviderKind.ChatGpt or ProviderKind.Codex ? Visibility.Visible : Visibility.Collapsed;
        IdeCanvas.Visibility = Provider is ProviderKind.Ide or ProviderKind.System ? Visibility.Visible : Visibility.Collapsed;

        var providerColor = ThemeService.GetProviderColor(Provider, _isDark);
        if (Provider is ProviderKind.Ide or ProviderKind.System && accentOverride.HasValue)
            providerColor = accentOverride.Value;

        var brush = new SolidColorBrush(providerColor);
        brush.Freeze();

        // Update provider hues cleanly
        ClaudeBody.Fill = brush;
        ClaudeArmL.Fill = brush;
        ClaudeArmR.Fill = brush;
        ClaudeLeg1.Fill = brush;
        ClaudeLeg2.Fill = brush;
        ClaudeLeg3.Fill = brush;
        ClaudeLeg4.Fill = brush;

        var eyeColor = _isDark ? MediaColor.FromRgb(0x1C, 0x1C, 0x1C) : MediaColor.FromRgb(0xF8, 0xF8, 0xF8);
        ClaudeEyeL.Fill = new SolidColorBrush(eyeColor);
        ClaudeEyeR.Fill = new SolidColorBrush(eyeColor);

        GeminiStar.Fill = brush;
        GeminiSubStar.Fill = Provider == ProviderKind.Antigravity
            ? new SolidColorBrush(MediaColor.FromRgb(0x38, 0xBD, 0xF8))
            : brush;

        OpenAiRing.Stroke = brush;
        OpenAiHex.Stroke = brush;
        OpenAiCore.Fill = brush;

        IdeFrame.BorderBrush = brush;
        IdeChevron.Stroke = brush;
        IdeCursor.Fill = brush;

        // Windows 10/11 corner circular badge (Approval !, Error !, Done ✓, or multi-agent count like Weather badge)
        if (AgentState == AgentState.WaitingInput)
        {
            StatusBadgeBorder.Background = new SolidColorBrush(MediaColor.FromRgb(0xFF, 0xB9, 0x00));
            StatusBadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x11, 0x11, 0x11));
            StatusBadgeText.Text = "!";
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (AgentState == AgentState.Error)
        {
            StatusBadgeBorder.Background = new SolidColorBrush(MediaColor.FromRgb(0xE8, 0x11, 0x23));
            StatusBadgeText.Foreground = System.Windows.Media.Brushes.White;
            StatusBadgeText.Text = "!";
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (BadgeCount > 1)
        {
            StatusBadgeBorder.Background = new SolidColorBrush(accentOverride ?? MediaColor.FromRgb(0x00, 0x78, 0xD7));
            StatusBadgeText.Foreground = System.Windows.Media.Brushes.White;
            StatusBadgeText.Text = BadgeCount > 9 ? "9+" : BadgeCount.ToString();
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (AgentState == AgentState.Done)
        {
            StatusBadgeBorder.Background = new SolidColorBrush(MediaColor.FromRgb(0x16, 0xC6, 0x0C));
            StatusBadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x10, 0x10, 0x10));
            StatusBadgeText.Text = "✓";
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else
        {
            StatusBadgeBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        _tick += 0.16;
        _blinkCounter++;

        bool isActive = AgentState is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
        bool isWaiting = AgentState == AgentState.WaitingInput;

        if (Provider == ProviderKind.Claude)
        {
            // Natural eye blink every ~3.5 seconds
            bool blinking = (_blinkCounter % 72) is >= 68 and <= 70;
            ClaudeEyeL.Height = blinking ? 0.6 : 2.5;
            ClaudeEyeR.Height = blinking ? 0.6 : 2.5;
            Canvas.SetTop(ClaudeEyeL, blinking ? 7.0 : 6.0);
            Canvas.SetTop(ClaudeEyeR, blinking ? 7.0 : 6.0);

            if (isActive)
            {
                // Stepping legs + gentle energetic hop
                double wave = Math.Sin(_tick * 2.4);
                ClaudeBounce.Y = -Math.Abs(wave) * 1.4;
                ClaudeLeg1.Height = wave > 0 ? 4.4 : 2.8;
                ClaudeLeg2.Height = wave > 0 ? 2.8 : 4.4;
                ClaudeLeg3.Height = wave > 0 ? 4.4 : 2.8;
                ClaudeLeg4.Height = wave > 0 ? 2.8 : 4.4;
            }
            else if (isWaiting)
            {
                ClaudeBounce.Y = Math.Sin(_tick * 1.4) * 1.1;
                ResetClaudeLegs();
                StatusBadgeBorder.Opacity = 0.55 + 0.45 * Math.Sin(_tick * 2.2);
            }
            else
            {
                // Subtle calm idle breathing
                ClaudeBounce.Y = Math.Sin(_tick * 0.45) * 0.4;
                ResetClaudeLegs();
                StatusBadgeBorder.Opacity = 1.0;
            }
        }
        else if (Provider is ProviderKind.Gemini or ProviderKind.Antigravity)
        {
            if (isActive)
            {
                GeminiRotate.Angle = (_tick * 28.0) % 360.0;
                double s = 0.92 + 0.12 * Math.Sin(_tick * 2.0);
                GeminiScale.ScaleX = s;
                GeminiScale.ScaleY = s;
                GeminiSubStar.Opacity = 0.45 + 0.55 * Math.Abs(Math.Sin(_tick * 1.8));
            }
            else if (isWaiting)
            {
                double s = 0.95 + 0.08 * Math.Sin(_tick * 1.6);
                GeminiScale.ScaleX = s;
                GeminiScale.ScaleY = s;
                StatusBadgeBorder.Opacity = 0.55 + 0.45 * Math.Sin(_tick * 2.2);
            }
            else
            {
                GeminiRotate.Angle = 0;
                double s = 0.98 + 0.03 * Math.Sin(_tick * 0.5);
                GeminiScale.ScaleX = s;
                GeminiScale.ScaleY = s;
                GeminiSubStar.Opacity = 0.72;
                StatusBadgeBorder.Opacity = 1.0;
            }
        }
        else if (Provider is ProviderKind.ChatGpt or ProviderKind.Codex)
        {
            if (isActive)
            {
                OpenAiRotate.Angle = (_tick * 32.0) % 360.0;
            }
            else if (isWaiting)
            {
                OpenAiRotate.Angle = Math.Sin(_tick * 1.1) * 12.0;
                StatusBadgeBorder.Opacity = 0.55 + 0.45 * Math.Sin(_tick * 2.2);
            }
            else
            {
                OpenAiRotate.Angle = 0;
                StatusBadgeBorder.Opacity = 1.0;
            }
        }
        else
        {
            // IDE terminal cursor blink
            if (isActive)
                IdeCursor.Opacity = ((int)(_tick * 2.5) % 2) == 0 ? 1.0 : 0.25;
            else if (isWaiting)
                IdeCursor.Opacity = 0.55 + 0.45 * Math.Sin(_tick * 2.0);
            else
                IdeCursor.Opacity = ((int)(_tick * 0.8) % 2) == 0 ? 0.95 : 0.45;
        }
    }

    private void ResetClaudeLegs()
    {
        ClaudeLeg1.Height = 4;
        ClaudeLeg2.Height = 4;
        ClaudeLeg3.Height = 4;
        ClaudeLeg4.Height = 4;
    }
}
