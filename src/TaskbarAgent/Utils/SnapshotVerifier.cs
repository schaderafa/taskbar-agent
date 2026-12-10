using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaskbarAgent.Controls;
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
            Brand = BrandKind.ClaudeCode,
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
            Brand = BrandKind.Antigravity,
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
            Brand = BrandKind.ClaudeCode,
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
            Brand = BrandKind.VsCode,
            SourceName = "VS Code",
            ProjectName = "taskbar-agent",
            State = AgentState.Done,
            Headline = "Concluído",
            Detail = "taskbar-agent"
        };

        var godotReady = new AgentSession
        {
            Id = "snap-5",
            Provider = ProviderKind.Ide,
            Brand = BrandKind.Godot,
            SourceName = "Godot",
            ProjectName = "PlasticBoy",
            State = AgentState.Ready,
            Headline = "Pronto",
            Detail = "PlasticBoy"
        };

        // 1. Render Island Bar Matrix (Win10 & Win11 Dark/Light + Vertical)
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_ready.png"), claudeReady, 3, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_thinking.png"), agyThinking, 3, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_approval.png"), claudeApproval, 2, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win11_dark_working.png"), agyThinking, 3, false, darkWin11, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win11_dark_godot.png"), godotReady, 2, false, darkWin11, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win11_light_waiting.png"), claudeApproval, 2, false, lightWin11, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_h_win10_dark_done.png"), ideDone, 1, false, darkWin10, settings, theme, anchor, sessions);
        RenderIslandOnSimulatedTaskbar(Path.Combine(outDir, "island_v_win11_dark_ready.png"), claudeReady, 3, true, darkWin11, settings, theme, anchor, sessions);

        // 2. Render Brand Showcase (16 distinct brand identities in Dark & Light)
        RenderBrandShowcase(Path.Combine(outDir, "brand_showcase_dark.png"), darkWin11, theme);
        RenderBrandShowcase(Path.Combine(outDir, "brand_showcase_light.png"), lightWin11, theme);

        // 3. Seed realistic live hook sessions for Flyout snapshots
        sessions.IngestHookEvent(new HookEventPayload
        {
            SessionId = "demo-claude",
            Provider = "claude",
            Brand = "claudecode",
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
            Brand = "antigravity",
            Source = "Antigravity",
            State = "thinking",
            Headline = "Pensando",
            Message = "Refatorando hooks e identidade visual",
            Project = "taskbar-agent"
        });

        var sampleThread = new ChatThread
        {
            Title = "Revisar hooks e layout",
            Provider = ProviderKind.Claude,
            ProjectName = "taskbar-agent",
            ProjectPath = Environment.CurrentDirectory,
            ProviderSessionId = "sess-demo-123"
        };
        sampleThread.Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = "Resumo rápido da integração de hooks?",
            Timestamp = DateTimeOffset.Now.AddMinutes(-2)
        });
        sampleThread.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = "Os hooks gravam eventos via TaskbarAgent.Hook.exe com backup automático (.taskbaragent.bak) antes de qualquer alteração.",
            Timestamp = DateTimeOffset.Now.AddMinutes(-1)
        });
        sampleThread.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = "Tempo limite excedido ao consultar o CLI. Tente novamente ou abra o terminal interativo.",
            IsError = true,
            Timestamp = DateTimeOffset.Now
        });

        // 4. Render Flyout Tabs (Windows 10 Dark + Windows 11 Dark/Light)
        RenderFlyoutTab(Path.Combine(outDir, "flyout_win10_dark_agents.png"), 0, darkWin10, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_win10_dark_settings.png"), 3, darkWin10, settings, theme, anchor, sessions, launcher, chat, hooks, toastText: "Hooks do Antigravity conectados.");
        RenderFlyoutTab(Path.Combine(outDir, "flyout_dark_agents.png"), 0, darkWin11, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_dark_chat_empty.png"), 1, darkWin11, settings, theme, anchor, sessions, launcher, chat, hooks);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_dark_chat_active.png"), 1, darkWin11, settings, theme, anchor, sessions, launcher, chat, hooks, previewThread: sampleThread);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_light_chat.png"), 1, lightWin11, settings, theme, anchor, sessions, launcher, chat, hooks, previewThread: sampleThread);
        RenderFlyoutTab(Path.Combine(outDir, "flyout_dark_tools.png"), 2, darkWin11, settings, theme, anchor, sessions, launcher, chat, hooks);

        return 0;
    }

    private static void RenderBrandShowcase(string path, ShellThemeSnapshot themeSnapshot, ThemeService theme)
    {
        theme.ApplyToApplicationResources(themeSnapshot);

        var brands = new[]
        {
            BrandKind.ClaudeCode, BrandKind.GeminiCli, BrandKind.Codex, BrandKind.Antigravity,
            BrandKind.Cursor, BrandKind.Windsurf, BrandKind.OpenCode, BrandKind.Copilot,
            BrandKind.VsCode, BrandKind.VisualStudio, BrandKind.Rider, BrandKind.Godot,
            BrandKind.IntelliJ, BrandKind.Zed, BrandKind.Terminal, BrandKind.ChatGpt
        };

        var wrap = new WrapPanel { Margin = new Thickness(12) };
        foreach (var b in brands)
        {
            var profile = BrandCatalog.Get(b);
            var c = profile.GetPrimary(themeSnapshot.IsDark);

            var tile = new Border
            {
                Width = 156,
                Height = 68,
                Margin = new Thickness(4),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(themeSnapshot.FlyoutElevated),
                BorderBrush = new SolidColorBrush(themeSnapshot.FlyoutBorder),
                BorderThickness = new Thickness(1)
            };

            var grid = new Grid();
            var content = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 6, 10, 8)
            };

            var mascot = new MascotView
            {
                Brand = b,
                AgentState = AgentState.Working,
                Animate = false,
                ShowStatusDot = false,
                Width = 28,
                Height = 22,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            mascot.ApplyTheme(themeSnapshot.IsDark, themeSnapshot.AccentColor);
            content.Children.Add(mascot);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = profile.ShortName,
                FontFamily = themeSnapshot.UiFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(themeSnapshot.TextPrimary)
            });
            textStack.Children.Add(new TextBlock
            {
                Text = profile.DisplayName,
                FontFamily = themeSnapshot.UiFont,
                FontSize = 10,
                Foreground = new SolidColorBrush(themeSnapshot.TextSecondary),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 96
            });
            content.Children.Add(textStack);
            grid.Children.Add(content);

            grid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Width = 42,
                Height = 2.5,
                Margin = new Thickness(0, 0, 0, 2),
                CornerRadius = new CornerRadius(1.25),
                Background = new SolidColorBrush(c)
            });

            tile.Child = grid;
            wrap.Children.Add(tile);
        }

        var container = new Border
        {
            Background = new SolidColorBrush(themeSnapshot.IsDark ? MediaColor.FromRgb(0x14, 0x16, 0x1A) : MediaColor.FromRgb(0xE2, 0xE6, 0xEC)),
            Width = 680,
            Height = 332,
            Child = wrap
        };

        SaveElementPng(container, path, container.Width, container.Height, dpi: 144);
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
        HookManagerService hooks,
        ChatThread? previewThread = null,
        string? toastText = null)
    {
        theme.ApplyToApplicationResources(themeSnapshot);

        var flyout = new FlyoutWindow(settings, theme, anchor, sessions, launcher, chat, hooks);
        flyout.PrepareForSnapshot(tabIndex, themeSnapshot, previewThread, toastText);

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
