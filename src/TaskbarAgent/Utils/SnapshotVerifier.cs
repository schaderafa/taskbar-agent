using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaskbarAgent.Models;
using TaskbarAgent.Services;
using TaskbarAgent.Windows;
using MediaColor = System.Windows.Media.Color;
using MediaSize = System.Windows.Size;

namespace TaskbarAgent.Utils;

public static class SnapshotVerifier
{
    public static int RenderAllSnapshots(
        string outDir,
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions,
        ToolLauncherService launcher,
        ChatRunnerService chat,
        HookManagerService hooks,
        LocalEventBridge bridge)
    {
        Directory.CreateDirectory(outDir);

        var darkWin11 = theme.ComputeTheme(AppThemeMode.Dark, ShellStyleMode.Windows11);
        var lightWin11 = theme.ComputeTheme(AppThemeMode.Light, ShellStyleMode.Windows11);
        var darkWin10 = theme.ComputeTheme(AppThemeMode.Dark, ShellStyleMode.Windows10);
        var lightWin10 = theme.ComputeTheme(AppThemeMode.Light, ShellStyleMode.Windows10);

        var claudeReady = new AgentSession
        {
            Id = "snap-1",
            Provider = ProviderKind.Claude,
            SourceName = "Claude Code",
            ProjectName = "taskbar agent",
            State = AgentState.Ready,
            Headline = "Pronto",
            Detail = "taskbar agent"
        };

        var agyThinking = new AgentSession
        {
            Id = "snap-2",
            Provider = ProviderKind.Antigravity,
            SourceName = "Antigravity",
            ProjectName = "taskbar-agent",
            State = AgentState.Thinking,
            Headline = "Pensando",
            Detail = "taskbar-agent"
        };

        var claudeApproval = new AgentSession
        {
            Id = "snap-3",
            Provider = ProviderKind.Claude,
            SourceName = "Claude Code",
            ProjectName = "taskbar-agent",
            State = AgentState.WaitingInput,
            Headline = "Aprovação!",
            Detail = "Permitir Bash: git push?"
        };

        var ideDone = new AgentSession
        {
            Id = "snap-4",
            Provider = ProviderKind.Ide,
            SourceName = "VS Code",
            ProjectName = "taskbar-agent",
            State = AgentState.Done,
            Headline = "Concluído",
            Detail = "taskbar-agent"
        };

        // 1. Render Island Bar Matrix (Win10 & Win11 Dark/Light + Vertical)
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_ready.png"), claudeReady, 3, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_thinking.png"), agyThinking, 3, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_approval.png"), claudeApproval, 2, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win11_dark_working.png"), agyThinking, 3, false, darkWin11, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win11_light_waiting.png"), claudeApproval, 2, false, lightWin11, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_done.png"), ideDone, 1, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_v_win11_dark_ready.png"), claudeReady, 3, true, darkWin11, settings, theme, anchor, sessions);

        // Seed realistic live hook sessions for Flyout snapshots
        sessions.IngestHookEvent(new HookEventPayload
        {
            SessionId = "demo-claude",
            Provider = "claude",
            Source = "Claude Code",
            State = "waitinginput",
            Headline = "Aprovação!",
            Message = "Permitir Bash: git push?",
            Project = "taskbar-agent"
        });
        sessions.IngestHookEvent(new HookEventPayload
        {
            SessionId = "demo-agy",
            Provider = "antigravity",
            Source = "Antigravity",
            State = "thinking",
            Headline = "Pensando",
            Message = "Refatorando hooks",
            Project = "taskbar-agent"
        });

        // 2. Render Flyout Tabs (Windows 10 Dark + Windows 11 Dark/Light)
        RenderFlyoutTab(Path.Combine(outDir, "flyout_win10_dark_agents.png"), 0, darkWin10, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_win10_dark_settings.png"), 3, darkWin10, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_dark_agents.png"), 0, darkWin11, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_dark_chat.png"), 1, darkWin11, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_light_chat.png"), 1, lightWin11, settings, theme, anchor, sessions, launcher, chat, hooks);

        return 0;
    }

    private static void RenderIslandOnSimulatedTaskbar(
        string path,
        AgentSession session,
        int count,
        bool vertical,
        ShellThemeSnapshot themeSnapshot,
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions)
    {
        theme.ApplyToApplicationResources(themeSnapshot);

        var island = new IslandWindow(settings, theme, anchor, sessions);
        island.ApplyPreviewState(session, count, vertical, themeSnapshot);

        // Detach Island root grid into a simulated Windows taskbar strip to inspect exact integration!
        var root = (UIElement)island.Content;
        island.Content = null;

        var host = new Border
        {
            Background = new SolidColorBrush(themeSnapshot.TaskbarSurface),
            BorderBrush = new SolidColorBrush(themeSnapshot.IsDark ? MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : MediaColor.FromArgb(0x20, 0x00, 0x00, 0x00)),
            BorderThickness = vertical ? new Thickness(0, 0, 1, 0) : new Thickness(0, 1, 0, 0),
            Width = vertical ? (themeSnapshot.IsWindows11 ? 66 : 68) : 420,
            Height = vertical ? 240 : (themeSnapshot.IsWindows11 ? 48 : 40),
            Padding = new Thickness(vertical ? 4 : 16, vertical ? 16 : (themeSnapshot.IsWindows11 ? 4 : 0), vertical ? 4 : 16, vertical ? 16 : (themeSnapshot.IsWindows11 ? 4 : 0))
        };

        var holder = new Grid();
        if (root is FrameworkElement fe)
        {
            fe.Width = island.Width;
            fe.Height = island.Height;
            fe.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            fe.VerticalAlignment = VerticalAlignment.Center;
        }
        holder.Children.Add(root);
        host.Child = holder;

        SaveElementPng(host, path, host.Width, host.Height, dpi: 144);
    }

    private static void RenderFlyoutTab(
        string path,
        int tabIndex,
        ShellThemeSnapshot themeSnapshot,
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions,
        ToolLauncherService launcher,
        ChatRunnerService chat,
        HookManagerService hooks)
    {
        theme.ApplyToApplicationResources(themeSnapshot);

        var flyout = new FlyoutWindow(settings, theme, anchor, sessions, launcher, chat, hooks);
        flyout.PrepareForSnapshot(tabIndex, themeSnapshot);

        var root = (UIElement)flyout.Content;
        flyout.Content = null;

        var backdrop = new Border
        {
            Background = new SolidColorBrush(themeSnapshot.IsDark ? MediaColor.FromRgb(0x14, 0x16, 0x1A) : MediaColor.FromRgb(0xDE, 0xE3, 0xEA)),
            Width = flyout.Width + 24,
            Height = flyout.Height + 24,
            Padding = new Thickness(12),
            Child = root
        };

        SaveElementPng(backdrop, path, backdrop.Width, backdrop.Height, dpi: 144);
    }

    private static void SaveElementPng(FrameworkElement element, string filePath, double width, double height, double dpi = 144)
    {
        element.Measure(new MediaSize(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();

        double scale = dpi / 96.0;
        var rtb = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale),
            (int)Math.Ceiling(height * scale),
            dpi,
            dpi,
            PixelFormats.Pbgra32);
        rtb.Render(element);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }
}
