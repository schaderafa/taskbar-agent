using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskbarAgent.Models;
using TaskbarAgent.Services;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;

namespace TaskbarAgent.Controls;

public partial class MascotView : System.Windows.Controls.UserControl
{
    private readonly DispatcherTimer _animTimer;
    private double _tick;
    private int _blinkCounter;
    private bool _isDark = true;

    public static readonly DependencyProperty ProviderProperty =
        DependencyProperty.Register(nameof(Provider), typeof(ProviderKind), typeof(MascotView),
            new PropertyMetadata(ProviderKind.Ide, OnVisualPropChanged));

    public static readonly DependencyProperty BrandProperty =
        DependencyProperty.Register(nameof(Brand), typeof(BrandKind?), typeof(MascotView),
            new PropertyMetadata(null, OnVisualPropChanged));

    public static readonly DependencyProperty AgentStateProperty =
        DependencyProperty.Register(nameof(AgentState), typeof(AgentState), typeof(MascotView),
            new PropertyMetadata(AgentState.Ready, OnVisualPropChanged));

    public static readonly DependencyProperty AnimateProperty =
        DependencyProperty.Register(nameof(Animate), typeof(bool), typeof(MascotView),
            new PropertyMetadata(true, OnAnimateChanged));

    public static readonly DependencyProperty ShowStatusDotProperty =
        DependencyProperty.Register(nameof(ShowStatusDot), typeof(bool), typeof(MascotView),
            new PropertyMetadata(true, OnVisualPropChanged));

    public static readonly DependencyProperty BadgeCountProperty =
        DependencyProperty.Register(nameof(BadgeCount), typeof(int), typeof(MascotView),
            new PropertyMetadata(0, OnVisualPropChanged));

    public ProviderKind Provider
    {
        get => (ProviderKind)GetValue(ProviderProperty);
        set => SetValue(ProviderProperty, value);
    }

    public BrandKind? Brand
    {
        get => (BrandKind?)GetValue(BrandProperty);
        set => SetValue(BrandProperty, value);
    }

    public AgentState AgentState
    {
        get => (AgentState)GetValue(AgentStateProperty);
        set => SetValue(AgentStateProperty, value);
    }

    public bool Animate
    {
        get => (bool)GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public bool ShowStatusDot
    {
        get => (bool)GetValue(ShowStatusDotProperty);
        set => SetValue(ShowStatusDotProperty, value);
    }

    public int BadgeCount
    {
        get => (int)GetValue(BadgeCountProperty);
        set => SetValue(BadgeCountProperty, value);
    }

    public BrandKind EffectiveBrand => Brand ?? BrandCatalog.FromCliProvider(Provider);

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
            ResetAnimationTransforms();
        }
    }

    public void ApplyTheme(bool isDark, MediaColor accentColor = default)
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
        var brand = EffectiveBrand;
        var profile = BrandCatalog.Get(brand);
        var primary = profile.GetPrimary(_isDark);
        var secondary = profile.GetSecondary(_isDark);

        var primaryBrush = Freeze(new SolidColorBrush(primary));
        var secondaryBrush = Freeze(new SolidColorBrush(secondary));
        var cutoutBrush = Freeze(new SolidColorBrush(_isDark ? MediaColor.FromRgb(0x1C, 0x1C, 0x1C) : MediaColor.FromRgb(0xF6, 0xF6, 0xF6)));

        // Hide all canvases first
        ClaudeCodeCanvas.Visibility = Visibility.Collapsed;
        ClaudeAppCanvas.Visibility = Visibility.Collapsed;
        GeminiCanvas.Visibility = Visibility.Collapsed;
        AntigravityCanvas.Visibility = Visibility.Collapsed;
        ChatGptCanvas.Visibility = Visibility.Collapsed;
        CodexCanvas.Visibility = Visibility.Collapsed;
        CopilotCanvas.Visibility = Visibility.Collapsed;
        OpenCodeCanvas.Visibility = Visibility.Collapsed;
        GodotCanvas.Visibility = Visibility.Collapsed;
        VsCodeCanvas.Visibility = Visibility.Collapsed;
        CursorCanvas.Visibility = Visibility.Collapsed;
        WindsurfCanvas.Visibility = Visibility.Collapsed;
        VisualStudioCanvas.Visibility = Visibility.Collapsed;
        JetBrainsCanvas.Visibility = Visibility.Collapsed;
        ZedCanvas.Visibility = Visibility.Collapsed;
        SublimeCanvas.Visibility = Visibility.Collapsed;
        TerminalCanvas.Visibility = Visibility.Collapsed;
        GenericIdeCanvas.Visibility = Visibility.Collapsed;

        switch (brand)
        {
            case BrandKind.ClaudeCode:
                ClaudeCodeCanvas.Visibility = Visibility.Visible;
                ClaudeBody.Fill = primaryBrush;
                ClaudeArmL.Fill = primaryBrush;
                ClaudeArmR.Fill = primaryBrush;
                ClaudeLeg1.Fill = primaryBrush;
                ClaudeLeg2.Fill = primaryBrush;
                ClaudeLeg3.Fill = primaryBrush;
                ClaudeLeg4.Fill = primaryBrush;
                ClaudeEyeL.Fill = cutoutBrush;
                ClaudeEyeR.Fill = cutoutBrush;
                break;

            case BrandKind.Claude:
                ClaudeAppCanvas.Visibility = Visibility.Visible;
                ClaudeAppBurst.Stroke = primaryBrush;
                ClaudeAppHub.Fill = primaryBrush;
                break;

            case BrandKind.Gemini:
            case BrandKind.GeminiCli:
                GeminiCanvas.Visibility = Visibility.Visible;
                GeminiStar.Fill = Freeze(new LinearGradientBrush(primary, secondary, new MediaPoint(0.1, 0.1), new MediaPoint(0.9, 0.9)));
                GeminiSubStar.Fill = secondaryBrush;
                GeminiCliBadge.Stroke = secondaryBrush;
                GeminiCliBadge.Visibility = brand == BrandKind.GeminiCli ? Visibility.Visible : Visibility.Collapsed;
                break;

            case BrandKind.Antigravity:
                AntigravityCanvas.Visibility = Visibility.Visible;
                AntigravityArch.Fill = Freeze(new LinearGradientBrush(primary, secondary, new MediaPoint(0.5, 0.0), new MediaPoint(0.5, 1.0)));
                AntigravityOrb.Fill = secondaryBrush;
                break;

            case BrandKind.ChatGpt:
                ChatGptCanvas.Visibility = Visibility.Visible;
                ChatGptPetal1.Stroke = primaryBrush;
                ChatGptPetal2.Stroke = primaryBrush;
                ChatGptPetal3.Stroke = primaryBrush;
                ChatGptPetal4.Stroke = primaryBrush;
                ChatGptPetal5.Stroke = primaryBrush;
                ChatGptPetal6.Stroke = primaryBrush;
                ChatGptCenter.Stroke = primaryBrush;
                ChatGptCenter.Fill = cutoutBrush;
                break;

            case BrandKind.Codex:
                CodexCanvas.Visibility = Visibility.Visible;
                CodexFrame.BorderBrush = primaryBrush;
                CodexChevron.Stroke = primaryBrush;
                CodexCursor.Fill = secondaryBrush;
                CodexSpark.Fill = secondaryBrush;
                break;

            case BrandKind.Copilot:
                CopilotCanvas.Visibility = Visibility.Visible;
                CopilotHelmet.Stroke = primaryBrush;
                CopilotVisor.Fill = primaryBrush;
                CopilotEyeL.Fill = primaryBrush;
                CopilotEyeR.Fill = primaryBrush;
                break;

            case BrandKind.OpenCode:
                OpenCodeCanvas.Visibility = Visibility.Visible;
                OpenCodeOuter.BorderBrush = primaryBrush;
                OpenCodeInner.Fill = primaryBrush;
                break;

            case BrandKind.Godot:
                GodotCanvas.Visibility = Visibility.Visible;
                GodotHead.Fill = primaryBrush;
                var eyeWhite = Freeze(new SolidColorBrush(MediaColor.FromRgb(0xF5, 0xF8, 0xFC)));
                var pupil = Freeze(new SolidColorBrush(MediaColor.FromRgb(0x1B, 0x26, 0x36)));
                GodotEyeOuterL.Fill = eyeWhite;
                GodotEyeOuterR.Fill = eyeWhite;
                GodotPupilL.Fill = pupil;
                GodotPupilR.Fill = pupil;
                GodotNose.Fill = eyeWhite;
                GodotMouth.Stroke = eyeWhite;
                break;

            case BrandKind.VsCode:
                VsCodeCanvas.Visibility = Visibility.Visible;
                VsCodeUpper.Stroke = primaryBrush;
                VsCodeLower.Stroke = primaryBrush;
                VsCodeLeft.Stroke = secondaryBrush;
                VsCodeSpine.Fill = primaryBrush;
                break;

            case BrandKind.Cursor:
                CursorCanvas.Visibility = Visibility.Visible;
                CursorTop.Fill = primaryBrush;
                CursorLeft.Fill = secondaryBrush;
                CursorRight.Fill = Freeze(new SolidColorBrush(_isDark ? MediaColor.FromRgb(0x52, 0x5E, 0x73) : MediaColor.FromRgb(0x88, 0x95, 0xA8)));
                CursorPrism.Fill = Freeze(new SolidColorBrush(_isDark ? MediaColor.FromRgb(0xFF, 0xFF, 0xFF) : MediaColor.FromRgb(0xF8, 0xFA, 0xFC)));
                break;

            case BrandKind.Windsurf:
                WindsurfCanvas.Visibility = Visibility.Visible;
                WindsurfWave1.Stroke = primaryBrush;
                WindsurfWave2.Stroke = primaryBrush;
                WindsurfWave3.Stroke = secondaryBrush;
                break;

            case BrandKind.VisualStudio:
                VisualStudioCanvas.Visibility = Visibility.Visible;
                VsLoop.Stroke = primaryBrush;
                VsRightBar.Fill = primaryBrush;
                break;

            case BrandKind.Rider:
            case BrandKind.IntelliJ:
            case BrandKind.PyCharm:
            case BrandKind.WebStorm:
                JetBrainsCanvas.Visibility = Visibility.Visible;
                JbOuter.Background = Freeze(new LinearGradientBrush(primary, secondary, new MediaPoint(0, 0), new MediaPoint(1, 1)));
                JbMonogram.Text = profile.BadgeMonogram ?? "JB";
                break;

            case BrandKind.Zed:
                ZedCanvas.Visibility = Visibility.Visible;
                ZedFrame.Stroke = secondaryBrush;
                ZedLetter.Stroke = primaryBrush;
                break;

            case BrandKind.Sublime:
                SublimeCanvas.Visibility = Visibility.Visible;
                SublimeTop.Fill = primaryBrush;
                SublimeMid.Fill = Freeze(new SolidColorBrush(_isDark ? MediaColor.FromRgb(0xD9, 0x77, 0x06) : MediaColor.FromRgb(0x9A, 0x55, 0x00)));
                SublimeBot.Fill = primaryBrush;
                break;

            case BrandKind.Terminal:
                TerminalCanvas.Visibility = Visibility.Visible;
                TermFrame.BorderBrush = secondaryBrush;
                TermBar.Fill = secondaryBrush;
                TermChevron.Stroke = primaryBrush;
                TermCursor.Fill = primaryBrush;
                break;

            default:
                GenericIdeCanvas.Visibility = Visibility.Visible;
                GenLeft.Stroke = primaryBrush;
                GenSlash.Stroke = secondaryBrush;
                GenRight.Stroke = primaryBrush;
                break;
        }

        // Status / multi-agent circular corner badge (!, ✓, or count)
        if (!ShowStatusDot)
        {
            StatusBadgeBorder.Visibility = Visibility.Collapsed;
            return;
        }

        if (AgentState == AgentState.WaitingInput)
        {
            StatusBadgeBorder.Background = Freeze(new SolidColorBrush(MediaColor.FromRgb(0xFF, 0xB9, 0x00)));
            StatusBadgeText.Foreground = Freeze(new SolidColorBrush(MediaColor.FromRgb(0x11, 0x11, 0x11)));
            StatusBadgeText.Text = "!";
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (AgentState == AgentState.Error)
        {
            StatusBadgeBorder.Background = Freeze(new SolidColorBrush(MediaColor.FromRgb(0xE8, 0x11, 0x23)));
            StatusBadgeText.Foreground = System.Windows.Media.Brushes.White;
            StatusBadgeText.Text = "!";
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (BadgeCount > 1)
        {
            var badgeBg = accentOverride.HasValue && accentOverride.Value.A > 0
                ? accentOverride.Value
                : MediaColor.FromRgb(0x00, 0x78, 0xD7);
            StatusBadgeBorder.Background = Freeze(new SolidColorBrush(badgeBg));
            StatusBadgeText.Foreground = Freeze(new SolidColorBrush(ThemeService.GetReadableForeground(badgeBg)));
            StatusBadgeText.Text = BadgeCount > 9 ? "9+" : BadgeCount.ToString();
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (AgentState == AgentState.Done)
        {
            StatusBadgeBorder.Background = Freeze(new SolidColorBrush(MediaColor.FromRgb(0x3B, 0xC9, 0x83)));
            StatusBadgeText.Foreground = Freeze(new SolidColorBrush(MediaColor.FromRgb(0x10, 0x10, 0x10)));
            StatusBadgeText.Text = "✓";
            StatusBadgeBorder.Visibility = Visibility.Visible;
        }
        else
        {
            StatusBadgeBorder.Visibility = Visibility.Collapsed;
        }

        if (!Animate)
            ResetAnimationTransforms();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        _tick += 0.16;
        _blinkCounter++;

        bool isActive = AgentState is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
        bool isUrgent = AgentState is AgentState.WaitingInput or AgentState.Error;
        bool isDone = AgentState == AgentState.Done;
        var brand = EffectiveBrand;

        if (isUrgent && ShowStatusDot)
            StatusBadgeBorder.Opacity = 0.50 + 0.50 * Math.Sin(_tick * 2.4);
        else
            StatusBadgeBorder.Opacity = 1.0;

        switch (brand)
        {
            case BrandKind.ClaudeCode:
            {
                bool blinking = (_blinkCounter % 72) is >= 68 and <= 70;
                ClaudeEyeL.Height = blinking ? 0.6 : 2.5;
                ClaudeEyeR.Height = blinking ? 0.6 : 2.5;
                Canvas.SetTop(ClaudeEyeL, blinking ? 7.0 : 6.0);
                Canvas.SetTop(ClaudeEyeR, blinking ? 7.0 : 6.0);

                if (isActive)
                {
                    double wave = Math.Sin(_tick * 2.4);
                    ClaudeBounce.Y = -Math.Abs(wave) * 1.4;
                    ClaudeLeg1.Height = wave > 0 ? 4.4 : 2.8;
                    ClaudeLeg2.Height = wave > 0 ? 2.8 : 4.4;
                    ClaudeLeg3.Height = wave > 0 ? 4.4 : 2.8;
                    ClaudeLeg4.Height = wave > 0 ? 2.8 : 4.4;
                }
                else if (isUrgent || isDone)
                {
                    ClaudeBounce.Y = -Math.Abs(Math.Sin(_tick * 1.8)) * 1.2;
                    ResetClaudeLegs();
                }
                else
                {
                    ClaudeBounce.Y = Math.Sin(_tick * 0.45) * 0.4;
                    ResetClaudeLegs();
                }
                break;
            }

            case BrandKind.Claude:
            {
                if (isActive)
                {
                    ClaudeAppRotate.Angle = (_tick * 22.0) % 360.0;
                    double s = 0.94 + 0.09 * Math.Sin(_tick * 2.0);
                    ClaudeAppScale.ScaleX = s;
                    ClaudeAppScale.ScaleY = s;
                }
                else if (isUrgent || isDone)
                {
                    double s = 0.95 + 0.08 * Math.Sin(_tick * 1.8);
                    ClaudeAppScale.ScaleX = s;
                    ClaudeAppScale.ScaleY = s;
                }
                else
                {
                    ClaudeAppRotate.Angle = 0;
                    double s = 0.98 + 0.025 * Math.Sin(_tick * 0.5);
                    ClaudeAppScale.ScaleX = s;
                    ClaudeAppScale.ScaleY = s;
                }
                break;
            }

            case BrandKind.Gemini:
            case BrandKind.GeminiCli:
            {
                if (isActive)
                {
                    GeminiRotate.Angle = (_tick * 28.0) % 360.0;
                    double s = 0.92 + 0.12 * Math.Sin(_tick * 2.0);
                    GeminiScale.ScaleX = s;
                    GeminiScale.ScaleY = s;
                    GeminiSubStar.Opacity = 0.45 + 0.55 * Math.Abs(Math.Sin(_tick * 1.8));
                }
                else if (isUrgent || isDone)
                {
                    double s = 0.94 + 0.09 * Math.Sin(_tick * 1.8);
                    GeminiScale.ScaleX = s;
                    GeminiScale.ScaleY = s;
                    GeminiSubStar.Opacity = 0.55 + 0.45 * Math.Abs(Math.Sin(_tick * 1.8));
                }
                else
                {
                    GeminiRotate.Angle = 0;
                    double s = 0.98 + 0.03 * Math.Sin(_tick * 0.5);
                    GeminiScale.ScaleX = s;
                    GeminiScale.ScaleY = s;
                    GeminiSubStar.Opacity = 0.85;
                }
                break;
            }

            case BrandKind.Antigravity:
            {
                if (isActive)
                {
                    AntigravityFloat.Y = Math.Sin(_tick * 2.1) * 1.5;
                    AntigravityOrb.Opacity = 0.55 + 0.45 * Math.Sin(_tick * 2.6);
                }
                else if (isUrgent || isDone)
                {
                    AntigravityFloat.Y = Math.Sin(_tick * 1.9) * 1.25;
                    AntigravityOrb.Opacity = 0.60 + 0.40 * Math.Sin(_tick * 2.4);
                }
                else
                {
                    // Gentle signature zero-gravity levitation
                    AntigravityFloat.Y = Math.Sin(_tick * 0.65) * 0.65;
                    AntigravityOrb.Opacity = 0.85;
                }
                break;
            }

            case BrandKind.ChatGpt:
            {
                if (isActive)
                    ChatGptRotate.Angle = (_tick * 30.0) % 360.0;
                else if (isUrgent || isDone)
                    ChatGptRotate.Angle = Math.Sin(_tick * 1.4) * 14.0;
                else
                    ChatGptRotate.Angle = 0;
                break;
            }

            case BrandKind.Codex:
            {
                if (isActive)
                {
                    CodexCursor.Opacity = ((int)(_tick * 2.8) % 2) == 0 ? 1.0 : 0.2;
                    double s = 0.96 + 0.05 * Math.Sin(_tick * 1.8);
                    CodexScale.ScaleX = s;
                    CodexScale.ScaleY = s;
                }
                else if (isUrgent || isDone)
                {
                    CodexCursor.Opacity = 0.50 + 0.50 * Math.Sin(_tick * 2.2);
                    double s = 0.96 + 0.05 * Math.Sin(_tick * 1.8);
                    CodexScale.ScaleX = s;
                    CodexScale.ScaleY = s;
                }
                else
                {
                    CodexCursor.Opacity = ((int)(_tick * 0.8) % 2) == 0 ? 0.95 : 0.4;
                    CodexScale.ScaleX = 1.0;
                    CodexScale.ScaleY = 1.0;
                }
                break;
            }

            case BrandKind.Copilot:
            {
                bool blinking = (_blinkCounter % 80) is >= 76 and <= 78;
                CopilotEyeL.Height = blinking ? 0.7 : 3.2;
                CopilotEyeR.Height = blinking ? 0.7 : 3.2;
                Canvas.SetTop(CopilotEyeL, blinking ? 10.2 : 9.0);
                Canvas.SetTop(CopilotEyeR, blinking ? 10.2 : 9.0);
                CopilotFloat.Y = (isActive || isUrgent || isDone) ? Math.Sin(_tick * 2.0) * 1.1 : Math.Sin(_tick * 0.5) * 0.35;
                break;
            }

            case BrandKind.Godot:
            {
                bool blinking = (_blinkCounter % 76) is >= 72 and <= 74;
                GodotPupilL.Opacity = blinking ? 0.15 : 1.0;
                GodotPupilR.Opacity = blinking ? 0.15 : 1.0;
                GodotBounce.Y = (isActive || isUrgent || isDone) ? -Math.Abs(Math.Sin(_tick * 2.2)) * 1.2 : Math.Sin(_tick * 0.45) * 0.35;
                break;
            }

            case BrandKind.Windsurf:
            {
                WindsurfShift.X = (isActive || isUrgent || isDone) ? Math.Sin(_tick * 2.2) * 1.1 : 0;
                break;
            }

            case BrandKind.Terminal:
            {
                if (isActive)
                    TermCursor.Opacity = ((int)(_tick * 2.5) % 2) == 0 ? 1.0 : 0.22;
                else if (isUrgent || isDone)
                    TermCursor.Opacity = 0.50 + 0.50 * Math.Sin(_tick * 2.2);
                else
                    TermCursor.Opacity = ((int)(_tick * 0.8) % 2) == 0 ? 0.95 : 0.45;
                break;
            }

            case BrandKind.VsCode:
            {
                double s = (isActive || isUrgent || isDone) ? 0.95 + 0.06 * Math.Sin(_tick * 2.0) : 1.0;
                VsCodeScale.ScaleX = s;
                VsCodeScale.ScaleY = s;
                break;
            }

            case BrandKind.Cursor:
            {
                double s = (isActive || isUrgent || isDone) ? 0.95 + 0.06 * Math.Sin(_tick * 2.0) : 1.0;
                CursorScale.ScaleX = s;
                CursorScale.ScaleY = s;
                break;
            }
        }
    }

    private void ResetAnimationTransforms()
    {
        _tick = 0;
        _blinkCounter = 0;
        StatusBadgeBorder.Opacity = 1.0;

        ClaudeBounce.Y = 0;
        ClaudeEyeL.Height = 2.5;
        ClaudeEyeR.Height = 2.5;
        Canvas.SetTop(ClaudeEyeL, 6.0);
        Canvas.SetTop(ClaudeEyeR, 6.0);
        ResetClaudeLegs();

        ClaudeAppRotate.Angle = 0;
        ClaudeAppScale.ScaleX = 1.0;
        ClaudeAppScale.ScaleY = 1.0;

        GeminiRotate.Angle = 0;
        GeminiScale.ScaleX = 1.0;
        GeminiScale.ScaleY = 1.0;
        GeminiSubStar.Opacity = 0.85;

        AntigravityFloat.Y = 0;
        AntigravityOrb.Opacity = 1.0;

        ChatGptRotate.Angle = 0;

        CodexCursor.Opacity = 1.0;
        CodexScale.ScaleX = 1.0;
        CodexScale.ScaleY = 1.0;

        CopilotFloat.Y = 0;
        CopilotEyeL.Height = 3.2;
        CopilotEyeR.Height = 3.2;
        Canvas.SetTop(CopilotEyeL, 9.0);
        Canvas.SetTop(CopilotEyeR, 9.0);

        GodotBounce.Y = 0;
        GodotPupilL.Opacity = 1.0;
        GodotPupilR.Opacity = 1.0;

        WindsurfShift.X = 0;
        TermCursor.Opacity = 1.0;

        VsCodeScale.ScaleX = 1.0;
        VsCodeScale.ScaleY = 1.0;

        CursorScale.ScaleX = 1.0;
        CursorScale.ScaleY = 1.0;
    }

    private void ResetClaudeLegs()
    {
        ClaudeLeg1.Height = 4;
        ClaudeLeg2.Height = 4;
        ClaudeLeg3.Height = 4;
        ClaudeLeg4.Height = 4;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }
}
