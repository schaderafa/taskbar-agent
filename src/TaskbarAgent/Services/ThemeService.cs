using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using TaskbarAgent.Models;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;

namespace TaskbarAgent.Services;

public sealed record ShellThemeSnapshot(
    bool IsDark,
    bool IsWindows11,
    bool TransparencyEnabled,
    bool AccentOnTaskbar,
    MediaColor AccentColor,
    MediaColor TaskbarSurface,
    MediaColor IslandIdleBackground,
    MediaColor IslandActiveBackground,
    MediaColor IslandHoverBackground,
    MediaColor IslandBorder,
    MediaColor FlyoutBackground,
    MediaColor FlyoutSurfaceSubtle,
    MediaColor FlyoutElevated,
    MediaColor FlyoutControl,
    MediaColor FlyoutControlHover,
    MediaColor FlyoutControlPressed,
    MediaColor FlyoutBorder,
    MediaColor DividerColor,
    MediaColor FocusRingColor,
    MediaColor TextPrimary,
    MediaColor TextSecondary,
    MediaColor TextMuted,
    CornerRadius IslandCornerRadius,
    CornerRadius FlyoutCornerRadius,
    CornerRadius ControlCornerRadius,
    MediaFontFamily UiFont);

public sealed class ThemeService : IDisposable
{
    private readonly SettingsService _settings;
    private bool _disposed;

    public ShellThemeSnapshot Current { get; private set; }
    public event Action<ShellThemeSnapshot>? ThemeChanged;

    public ThemeService(SettingsService settings)
    {
        _settings = settings;
        Current = ComputeTheme();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _settings.SettingsChanged += _ => Refresh();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Refresh();
    }

    public void Refresh()
    {
        var next = ComputeTheme();
        if (next != Current)
        {
            Current = next;
            ApplyToApplicationResources(next);
            ThemeChanged?.Invoke(next);
        }
    }

    public ShellThemeSnapshot ComputeTheme(AppThemeMode? themeOverride = null, ShellStyleMode? shellOverride = null)
    {
        var effectiveTheme = themeOverride ?? _settings.Current.Theme;
        var effectiveShell = shellOverride ?? _settings.Current.ShellStyle;

        bool systemLight = ReadRegistryDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) != 0;
        bool transparency = ReadRegistryDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1) != 0;
        bool colorPrevalence = ReadRegistryDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "ColorPrevalence", 0) != 0;
        uint accentDword = ReadRegistryDword(@"Software\Microsoft\Windows\DWM", "AccentColor", 0xFFD47800);

        bool isDark = effectiveTheme switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => !systemLight
        };

        bool isWin11 = effectiveShell switch
        {
            ShellStyleMode.Windows11 => true,
            ShellStyleMode.Windows10 => false,
            _ => Environment.OSVersion.Version.Build >= 22000
        };

        var accent = UnpackAbgr(accentDword);
        if (accent.R == 0 && accent.G == 0 && accent.B == 0)
            accent = isDark ? MediaColor.FromRgb(0x60, 0xCD, 0xFF) : MediaColor.FromRgb(0x00, 0x67, 0xC0);

        MediaColor taskbarSurface;
        MediaColor islandIdle;
        MediaColor islandActive;
        MediaColor islandHover;
        MediaColor islandBorder;
        MediaColor flyoutBg;
        MediaColor flyoutSubtle;
        MediaColor flyoutElevated;
        MediaColor flyoutCtrl;
        MediaColor flyoutCtrlHover;
        MediaColor flyoutCtrlPressed;
        MediaColor flyoutBorder;
        MediaColor dividerColor;
        MediaColor focusRing;
        MediaColor textPrimary;
        MediaColor textSecondary;
        MediaColor textMuted;

        if (isDark)
        {
            taskbarSurface = colorPrevalence
                ? Blend(MediaColor.FromRgb(0x16, 0x16, 0x16), accent, 0.28)
                : (isWin11 ? MediaColor.FromRgb(0x20, 0x20, 0x20) : MediaColor.FromRgb(0x12, 0x12, 0x12));

            islandIdle = MediaColor.FromArgb(0x02, taskbarSurface.R, taskbarSurface.G, taskbarSurface.B);
            islandActive = isWin11
                ? Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.065)
                : Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.09);
            islandHover = isWin11
                ? Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.095)
                : Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.125);
            islandBorder = MediaColor.FromArgb(0x2A, 0xFF, 0xFF, 0xFF);

            flyoutBg = isWin11 ? MediaColor.FromRgb(0x20, 0x20, 0x20) : MediaColor.FromRgb(0x1B, 0x1B, 0x1B);
            flyoutSubtle = isWin11 ? MediaColor.FromRgb(0x19, 0x19, 0x19) : MediaColor.FromRgb(0x15, 0x15, 0x15);
            flyoutElevated = isWin11 ? MediaColor.FromRgb(0x28, 0x28, 0x28) : MediaColor.FromRgb(0x23, 0x23, 0x23);
            flyoutCtrl = isWin11 ? MediaColor.FromRgb(0x30, 0x30, 0x30) : MediaColor.FromRgb(0x2B, 0x2B, 0x2B);
            flyoutCtrlHover = isWin11 ? MediaColor.FromRgb(0x3B, 0x3B, 0x3B) : MediaColor.FromRgb(0x36, 0x36, 0x36);
            flyoutCtrlPressed = isWin11 ? MediaColor.FromRgb(0x26, 0x26, 0x26) : MediaColor.FromRgb(0x21, 0x21, 0x21);
            flyoutBorder = MediaColor.FromRgb(0x3D, 0x3D, 0x3D);
            dividerColor = MediaColor.FromRgb(0x30, 0x30, 0x30);
            focusRing = EnsureReadableBrandText(accent, isDark: true);

            textPrimary = MediaColor.FromRgb(0xF5, 0xF5, 0xF5);
            textSecondary = MediaColor.FromRgb(0xC2, 0xC2, 0xC2);
            // #999999 guarantees >= 5.1:1 WCAG AA contrast on #202020 and >= 4.7:1 on #282828
            textMuted = MediaColor.FromRgb(0x99, 0x99, 0x99);
        }
        else
        {
            taskbarSurface = colorPrevalence
                ? Blend(MediaColor.FromRgb(0xEE, 0xEE, 0xEE), accent, 0.22)
                : (isWin11 ? MediaColor.FromRgb(0xF3, 0xF3, 0xF3) : MediaColor.FromRgb(0xEE, 0xEE, 0xEE));

            islandIdle = MediaColor.FromArgb(0x02, taskbarSurface.R, taskbarSurface.G, taskbarSurface.B);
            islandActive = MediaColor.FromArgb(0xF0, 0xFF, 0xFF, 0xFF);
            islandHover = MediaColor.FromArgb(0xDF, 0xFF, 0xFF, 0xFF);
            islandBorder = MediaColor.FromArgb(0x24, 0x00, 0x00, 0x00);

            flyoutBg = isWin11 ? MediaColor.FromRgb(0xF6, 0xF6, 0xF6) : MediaColor.FromRgb(0xF2, 0xF2, 0xF2);
            flyoutSubtle = isWin11 ? MediaColor.FromRgb(0xEB, 0xEB, 0xEB) : MediaColor.FromRgb(0xE6, 0xE6, 0xE6);
            flyoutElevated = MediaColor.FromRgb(0xFF, 0xFF, 0xFF);
            flyoutCtrl = MediaColor.FromRgb(0xEE, 0xEE, 0xEE);
            flyoutCtrlHover = MediaColor.FromRgb(0xE3, 0xE3, 0xE3);
            flyoutCtrlPressed = MediaColor.FromRgb(0xD8, 0xD8, 0xD8);
            flyoutBorder = MediaColor.FromRgb(0xD4, 0xD4, 0xD4);
            dividerColor = MediaColor.FromRgb(0xE2, 0xE2, 0xE2);
            focusRing = EnsureReadableBrandText(accent, isDark: false);

            textPrimary = MediaColor.FromRgb(0x18, 0x18, 0x18);
            textSecondary = MediaColor.FromRgb(0x47, 0x47, 0x47);
            // #606060 guarantees >= 5.5:1 WCAG AA contrast on #F0F0F0 and >= 6.3:1 on #FFFFFF
            textMuted = MediaColor.FromRgb(0x60, 0x60, 0x60);
        }

        // Authentic Win10 sharp corners (0px) vs Win11 Fluent rounded corners (6px/10px)
        var islandRadius = isWin11 ? new CornerRadius(6) : new CornerRadius(0);
        var flyoutRadius = isWin11 ? new CornerRadius(10) : new CornerRadius(0);
        var controlRadius = isWin11 ? new CornerRadius(6) : new CornerRadius(0);
        var uiFont = isWin11
            ? new MediaFontFamily("Segoe UI Variable Text, Segoe UI")
            : new MediaFontFamily("Segoe UI");

        return new ShellThemeSnapshot(
            IsDark: isDark,
            IsWindows11: isWin11,
            TransparencyEnabled: transparency,
            AccentOnTaskbar: colorPrevalence,
            AccentColor: accent,
            TaskbarSurface: taskbarSurface,
            IslandIdleBackground: islandIdle,
            IslandActiveBackground: islandActive,
            IslandHoverBackground: islandHover,
            IslandBorder: islandBorder,
            FlyoutBackground: flyoutBg,
            FlyoutSurfaceSubtle: flyoutSubtle,
            FlyoutElevated: flyoutElevated,
            FlyoutControl: flyoutCtrl,
            FlyoutControlHover: flyoutCtrlHover,
            FlyoutControlPressed: flyoutCtrlPressed,
            FlyoutBorder: flyoutBorder,
            DividerColor: dividerColor,
            FocusRingColor: focusRing,
            TextPrimary: textPrimary,
            TextSecondary: textSecondary,
            TextMuted: textMuted,
            IslandCornerRadius: islandRadius,
            FlyoutCornerRadius: flyoutRadius,
            ControlCornerRadius: controlRadius,
            UiFont: uiFont);
    }

    public void ApplyToApplicationResources(ShellThemeSnapshot theme)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        void Apply()
        {
            var res = app.Resources;
            res["TaskbarSurfaceBrush"] = CreateFrozenBrush(theme.TaskbarSurface);
            res["IslandIdleBrush"] = CreateFrozenBrush(theme.IslandIdleBackground);
            res["IslandActiveBrush"] = CreateFrozenBrush(theme.IslandActiveBackground);
            res["IslandHoverBrush"] = CreateFrozenBrush(theme.IslandHoverBackground);
            res["IslandBorderBrush"] = CreateFrozenBrush(theme.IslandBorder);

            res["FlyoutBgBrush"] = CreateFrozenBrush(theme.FlyoutBackground);
            res["FlyoutSurfaceSubtleBrush"] = CreateFrozenBrush(theme.FlyoutSurfaceSubtle);
            res["FlyoutElevatedBrush"] = CreateFrozenBrush(theme.FlyoutElevated);
            res["FlyoutControlBrush"] = CreateFrozenBrush(theme.FlyoutControl);
            res["FlyoutControlHoverBrush"] = CreateFrozenBrush(theme.FlyoutControlHover);
            res["FlyoutControlPressedBrush"] = CreateFrozenBrush(theme.FlyoutControlPressed);
            res["FlyoutBorderBrush"] = CreateFrozenBrush(theme.FlyoutBorder);
            res["DividerBrush"] = CreateFrozenBrush(theme.DividerColor);
            res["FocusRingBrush"] = CreateFrozenBrush(theme.FocusRingColor);

            res["TextPrimaryBrush"] = CreateFrozenBrush(theme.TextPrimary);
            res["TextSecondaryBrush"] = CreateFrozenBrush(theme.TextSecondary);
            res["TextMutedBrush"] = CreateFrozenBrush(theme.TextMuted);

            res["AccentBrush"] = CreateFrozenBrush(theme.AccentColor);
            res["AccentTextBrush"] = CreateFrozenBrush(EnsureReadableBrandText(theme.AccentColor, theme.IsDark));
            res["AccentForegroundBrush"] = CreateFrozenBrush(GetReadableForeground(theme.AccentColor));
            res["AccentSubtleBrush"] = CreateFrozenBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x26 : (byte)0x1A, theme.AccentColor.R, theme.AccentColor.G, theme.AccentColor.B));

            var successColor = theme.IsDark ? MediaColor.FromRgb(0x3B, 0xC9, 0x83) : MediaColor.FromRgb(0x0E, 0x7A, 0x45);
            var warningColor = theme.IsDark ? MediaColor.FromRgb(0xF5, 0xB0, 0x41) : MediaColor.FromRgb(0xB4, 0x5D, 0x00);
            var errorColor = theme.IsDark ? MediaColor.FromRgb(0xF2, 0x6B, 0x6B) : MediaColor.FromRgb(0xC4, 0x2B, 0x1C);

            res["SuccessAccentBrush"] = CreateFrozenBrush(successColor);
            res["SuccessSubtleBrush"] = CreateFrozenBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x24 : (byte)0x18, successColor.R, successColor.G, successColor.B));
            res["WarningAccentBrush"] = CreateFrozenBrush(warningColor);
            res["WarningSubtleBrush"] = CreateFrozenBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x24 : (byte)0x18, warningColor.R, warningColor.G, warningColor.B));
            res["ErrorAccentBrush"] = CreateFrozenBrush(errorColor);
            res["ErrorSubtleBrush"] = CreateFrozenBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x28 : (byte)0x18, errorColor.R, errorColor.G, errorColor.B));

            res["IslandCornerRadius"] = theme.IslandCornerRadius;
            res["FlyoutCornerRadius"] = theme.FlyoutCornerRadius;
            res["ControlCornerRadius"] = theme.ControlCornerRadius;
            res["UiFontFamily"] = theme.UiFont;

            res["ClaudeAccentBrush"] = CreateFrozenBrush(BrandCatalog.GetColor(BrandKind.ClaudeCode, theme.IsDark));
            res["AntigravityAccentBrush"] = CreateFrozenBrush(BrandCatalog.GetColor(BrandKind.Antigravity, theme.IsDark));
            res["GeminiAccentBrush"] = CreateFrozenBrush(BrandCatalog.GetColor(BrandKind.GeminiCli, theme.IsDark));
            res["OpenAiAccentBrush"] = CreateFrozenBrush(BrandCatalog.GetColor(BrandKind.ChatGpt, theme.IsDark));
            res["IdeAccentBrush"] = CreateFrozenBrush(theme.AccentColor);
        }

        if (app.Dispatcher.CheckAccess())
            Apply();
        else
            app.Dispatcher.Invoke(Apply);
    }

    public static MediaColor GetProviderColor(ProviderKind provider, bool isDark)
        => BrandCatalog.GetColor(BrandCatalog.FromCliProvider(provider), isDark);

    public static MediaColor GetBrandColor(BrandKind brand, bool isDark)
        => BrandCatalog.GetColor(brand, isDark);

    public static MediaColor GetBrandSecondaryColor(BrandKind brand, bool isDark)
        => BrandCatalog.GetSecondaryColor(brand, isDark);

    public static MediaColor GetReadableForeground(MediaColor background)
    {
        double lum = RelativeLuminance(background);
        double whiteContrast = (1.0 + 0.05) / (lum + 0.05);
        double darkContrast = (lum + 0.05) / (RelativeLuminance(MediaColor.FromRgb(0x14, 0x14, 0x14)) + 0.05);
        return darkContrast >= whiteContrast
            ? MediaColor.FromRgb(0x14, 0x14, 0x14)
            : MediaColor.FromRgb(0xFF, 0xFF, 0xFF);
    }

    public static MediaColor EnsureReadableBrandText(MediaColor c, bool isDark)
    {
        double surfaceLum = isDark
            ? RelativeLuminance(MediaColor.FromRgb(0x28, 0x28, 0x28))
            : RelativeLuminance(MediaColor.FromRgb(0xFF, 0xFF, 0xFF));

        var current = c;
        for (int i = 0; i < 6; i++)
        {
            double lum = RelativeLuminance(current);
            double ratio = (Math.Max(lum, surfaceLum) + 0.05) / (Math.Min(lum, surfaceLum) + 0.05);
            if (ratio >= 4.5) return current;
            current = isDark
                ? Blend(current, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.16)
                : Blend(current, MediaColor.FromRgb(0x00, 0x00, 0x00), 0.16);
        }
        return current;
    }

    private static double RelativeLuminance(MediaColor c)
    {
        static double Lin(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    private static SolidColorBrush CreateFrozenBrush(MediaColor color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static MediaColor UnpackAbgr(uint abgr)
    {
        byte r = (byte)(abgr & 0xFF);
        byte g = (byte)((abgr >> 8) & 0xFF);
        byte b = (byte)((abgr >> 16) & 0xFF);
        return MediaColor.FromRgb(r, g, b);
    }

    private static MediaColor Blend(MediaColor a, MediaColor b, double ratio)
    {
        byte r = (byte)Math.Clamp(a.R + (b.R - a.R) * ratio, 0, 255);
        byte g = (byte)Math.Clamp(a.G + (b.G - a.G) * ratio, 0, 255);
        byte bl = (byte)Math.Clamp(a.B + (b.B - a.B) * ratio, 0, 255);
        return MediaColor.FromRgb(r, g, bl);
    }

    private static uint ReadRegistryDword(string subKey, string valueName, uint fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey, false);
            if (key?.GetValue(valueName) is int iv)
                return unchecked((uint)iv);
            if (key?.GetValue(valueName) is uint uv)
                return uv;
        }
        catch
        {
            // Fallback safely
        }
        return fallback;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }
}
