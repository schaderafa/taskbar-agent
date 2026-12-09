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
    MediaColor FlyoutElevated,
    MediaColor FlyoutControl,
    MediaColor FlyoutControlHover,
    MediaColor FlyoutBorder,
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
        else
        {
            ApplyToApplicationResources(next);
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

        // Compute taskbar-native surface palette matching Windows 10 and Windows 11 precisely.
        MediaColor taskbarSurface;
        MediaColor islandIdle;
        MediaColor islandActive;
        MediaColor islandHover;
        MediaColor islandBorder;
        MediaColor flyoutBg;
        MediaColor flyoutElevated;
        MediaColor flyoutCtrl;
        MediaColor flyoutCtrlHover;
        MediaColor flyoutBorder;
        MediaColor textPrimary;
        MediaColor textSecondary;
        MediaColor textMuted;

        if (isDark)
        {
            taskbarSurface = colorPrevalence
                ? Blend(MediaColor.FromRgb(0x16, 0x16, 0x16), accent, 0.28)
                : (isWin11 ? MediaColor.FromRgb(0x20, 0x20, 0x20) : MediaColor.FromRgb(0x12, 0x12, 0x12));

            // Near-transparent hit-testable fill matching the taskbar seamlessly (like News/Weather)
            islandIdle = MediaColor.FromArgb(0x02, taskbarSurface.R, taskbarSurface.G, taskbarSurface.B);
            islandActive = isWin11
                ? Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.065)
                : Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.09);
            islandHover = isWin11
                ? Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.09)
                : Blend(taskbarSurface, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.12);
            islandBorder = MediaColor.FromArgb(0x26, 0xFF, 0xFF, 0xFF);

            flyoutBg = isWin11 ? MediaColor.FromRgb(0x20, 0x20, 0x20) : MediaColor.FromRgb(0x1B, 0x1B, 0x1B);
            flyoutElevated = isWin11 ? MediaColor.FromRgb(0x27, 0x27, 0x27) : MediaColor.FromRgb(0x23, 0x23, 0x23);
            flyoutCtrl = isWin11 ? MediaColor.FromRgb(0x2E, 0x2E, 0x2E) : MediaColor.FromRgb(0x2A, 0x2A, 0x2A);
            flyoutCtrlHover = isWin11 ? MediaColor.FromRgb(0x38, 0x38, 0x38) : MediaColor.FromRgb(0x35, 0x35, 0x35);
            flyoutBorder = MediaColor.FromRgb(0x38, 0x38, 0x38);

            textPrimary = MediaColor.FromRgb(0xF3, 0xF3, 0xF3);
            textSecondary = MediaColor.FromRgb(0xB3, 0xB3, 0xB3);
            textMuted = MediaColor.FromRgb(0x8A, 0x8A, 0x8A);
        }
        else
        {
            taskbarSurface = colorPrevalence
                ? Blend(MediaColor.FromRgb(0xEE, 0xEE, 0xEE), accent, 0.22)
                : (isWin11 ? MediaColor.FromRgb(0xF3, 0xF3, 0xF3) : MediaColor.FromRgb(0xEE, 0xEE, 0xEE));

            islandIdle = MediaColor.FromArgb(0x02, taskbarSurface.R, taskbarSurface.G, taskbarSurface.B);
            islandActive = MediaColor.FromArgb(0xEB, 0xFF, 0xFF, 0xFF);
            islandHover = MediaColor.FromArgb(0xD8, 0xFF, 0xFF, 0xFF);
            islandBorder = MediaColor.FromArgb(0x22, 0x00, 0x00, 0x00);

            flyoutBg = isWin11 ? MediaColor.FromRgb(0xF6, 0xF6, 0xF6) : MediaColor.FromRgb(0xF2, 0xF2, 0xF2);
            flyoutElevated = MediaColor.FromRgb(0xFF, 0xFF, 0xFF);
            flyoutCtrl = MediaColor.FromRgb(0xF0, 0xF0, 0xF0);
            flyoutCtrlHover = MediaColor.FromRgb(0xE6, 0xE6, 0xE6);
            flyoutBorder = MediaColor.FromRgb(0xDC, 0xDC, 0xDC);

            textPrimary = MediaColor.FromRgb(0x18, 0x18, 0x18);
            textSecondary = MediaColor.FromRgb(0x52, 0x52, 0x52);
            textMuted = MediaColor.FromRgb(0x6E, 0x6E, 0x6E);
        }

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
            FlyoutElevated: flyoutElevated,
            FlyoutControl: flyoutCtrl,
            FlyoutControlHover: flyoutCtrlHover,
            FlyoutBorder: flyoutBorder,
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
            res["FlyoutElevatedBrush"] = CreateFrozenBrush(theme.FlyoutElevated);
            res["FlyoutControlBrush"] = CreateFrozenBrush(theme.FlyoutControl);
            res["FlyoutControlHoverBrush"] = CreateFrozenBrush(theme.FlyoutControlHover);
            res["FlyoutBorderBrush"] = CreateFrozenBrush(theme.FlyoutBorder);

            res["TextPrimaryBrush"] = CreateFrozenBrush(theme.TextPrimary);
            res["TextSecondaryBrush"] = CreateFrozenBrush(theme.TextSecondary);
            res["TextMutedBrush"] = CreateFrozenBrush(theme.TextMuted);

            res["AccentBrush"] = CreateFrozenBrush(theme.AccentColor);
            res["AccentTextBrush"] = CreateFrozenBrush(EnsureReadableAccentText(theme.AccentColor, theme.IsDark));
            res["AccentForegroundBrush"] = CreateFrozenBrush(GetReadableOnAccent(theme.AccentColor));
            res["AccentSubtleBrush"] = CreateFrozenBrush(MediaColor.FromArgb(theme.IsDark ? (byte)0x2A : (byte)0x1E, theme.AccentColor.R, theme.AccentColor.G, theme.AccentColor.B));

            res["IslandCornerRadius"] = theme.IslandCornerRadius;
            res["FlyoutCornerRadius"] = theme.FlyoutCornerRadius;
            res["ControlCornerRadius"] = theme.ControlCornerRadius;
            res["UiFontFamily"] = theme.UiFont;

            // Provider restrained accents
            res["ClaudeAccentBrush"] = CreateFrozenBrush(MediaColor.FromRgb(0xD9, 0x77, 0x57));
            res["AntigravityAccentBrush"] = CreateFrozenBrush(theme.IsDark ? MediaColor.FromRgb(0x9D, 0x7B, 0xFF) : MediaColor.FromRgb(0x6D, 0x28, 0xD9));
            res["GeminiAccentBrush"] = CreateFrozenBrush(theme.IsDark ? MediaColor.FromRgb(0x66, 0x9D, 0xF6) : MediaColor.FromRgb(0x1A, 0x73, 0xE8));
            res["OpenAiAccentBrush"] = CreateFrozenBrush(theme.IsDark ? MediaColor.FromRgb(0x2A, 0xB8, 0x8F) : MediaColor.FromRgb(0x0D, 0x8A, 0x6A));
            res["IdeAccentBrush"] = CreateFrozenBrush(theme.AccentColor);
            res["ErrorAccentBrush"] = CreateFrozenBrush(theme.IsDark ? MediaColor.FromRgb(0xF2, 0x6B, 0x6B) : MediaColor.FromRgb(0xC4, 0x2B, 0x1C));
        }

        if (app.Dispatcher.CheckAccess())
            Apply();
        else
            app.Dispatcher.Invoke(Apply);
    }

    public static MediaColor GetProviderColor(ProviderKind provider, bool isDark) => provider switch
    {
        ProviderKind.Claude => MediaColor.FromRgb(0xD9, 0x77, 0x57),
        ProviderKind.Antigravity => isDark ? MediaColor.FromRgb(0x9D, 0x7B, 0xFF) : MediaColor.FromRgb(0x6D, 0x28, 0xD9),
        ProviderKind.Gemini => isDark ? MediaColor.FromRgb(0x66, 0x9D, 0xF6) : MediaColor.FromRgb(0x1A, 0x73, 0xE8),
        ProviderKind.ChatGpt or ProviderKind.Codex => isDark ? MediaColor.FromRgb(0x2A, 0xB8, 0x8F) : MediaColor.FromRgb(0x0D, 0x8A, 0x6A),
        ProviderKind.Ide => isDark ? MediaColor.FromRgb(0x60, 0xCD, 0xFF) : MediaColor.FromRgb(0x00, 0x67, 0xC0),
        _ => isDark ? MediaColor.FromRgb(0x9E, 0x9E, 0x9E) : MediaColor.FromRgb(0x5A, 0x5A, 0x5A)
    };

    private static SolidColorBrush CreateFrozenBrush(MediaColor color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static MediaColor EnsureReadableAccentText(MediaColor c, bool isDark)
    {
        if (isDark)
            return Blend(c, MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.42);
        return Blend(c, MediaColor.FromRgb(0x00, 0x00, 0x00), 0.18);
    }

    private static MediaColor GetReadableOnAccent(MediaColor c)
    {
        double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        return lum > 0.58 ? MediaColor.FromRgb(0x11, 0x11, 0x11) : MediaColor.FromRgb(0xFF, 0xFF, 0xFF);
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
