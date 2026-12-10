using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaskbarAgent.Models;
using TaskbarAgent.Services;
using TaskbarAgent.Windows;
using MediaColor = System.Windows.Media.Color;

namespace TaskbarAgent.Utils;

/// <summary>
/// Automated human-like E2E UI & visual verification suite (--e2e-human <outDir>).
/// Drives real live IslandWindow + FlyoutWindow instances through clicks, deactivation bounce races,
/// hover-intent guards, live agent events, auto-peek collapse, adaptive resizing, dismiss, and Escape,
/// capturing real visual screenshots at every stage.
/// </summary>
public static class HumanE2ERunner
{
    public static async Task<int> RunAsync(
        string outDir,
        SettingsService settings,
        ThemeService theme,
        TaskbarAnchorService anchor,
        SessionMonitorService sessions,
        ToolLauncherService launcher,
        ChatRunnerService chat,
        HookManagerService hooks)
    {
        Directory.CreateDirectory(outDir);
        var report = new List<string>();
        bool allPass = true;

        void Assert(string name, bool condition, string detail)
        {
            report.Add($"{(condition ? "PASS" : "FAIL")}: {name} ({detail})");
            if (!condition) allPass = false;
        }

        // Enforce deterministic clean Win10 Dark theme & calm defaults for visual E2E testing
        settings.Current.ShellStyle = ShellStyleMode.Windows10;
        settings.Current.Theme = AppThemeMode.Dark;
        settings.Current.OpenOnHover = false;
        settings.Current.CoverWeatherWidget = true;
        settings.Current.EnableSubtleSounds = false;
        settings.Current.SilentMode = false;
        settings.Current.PresenceMode = IslandPresenceMode.AlwaysVisible;
        settings.Current.NotificationReplacementPrompted = true;
        theme.Refresh();
        var testTheme = theme.Current;
        theme.ApplyToApplicationResources(testTheme);

        // Pre-warm tool cache off UI thread just like real startup
        await Task.Run(() => launcher.GetTools(forceRefresh: true));
        // Deterministic background simulation (real foreground rules are tested explicitly in Step 5c & 6c)
        sessions.ForegroundCheckerOverride = (_, _) => false;

        var island = new IslandWindow(settings, theme, anchor, sessions) { EnableGlobalHotkey = false };
        var flyout = new FlyoutWindow(settings, theme, anchor, sessions, launcher, chat, hooks);
        flyout.IsTriggerHovered = () => island.IsPointerInsideIsland;
        island.IsChatAvailable = () => launcher.GetActiveChatProviders(sessions.GetSessions()).Count > 0;

        void ToggleFlyoutLikeApp()
        {
            if (!flyout.IsFlyoutOpen && flyout.WasJustDismissedByDeactivation(320))
            {
                island.SuppressHoverTemporarily();
                return;
            }
            if (flyout.IsFlyoutOpen)
                flyout.HideFlyout();
            else
                flyout.ShowAnchored(island.CurrentGeometry, island.CurrentIslandRectDip, null, openedByHover: false);
        }

        island.IslandClicked += ToggleFlyoutLikeApp;
        island.IslandHoverTriggered += () =>
        {
            if (!flyout.IsFlyoutOpen)
                flyout.ShowAnchored(island.CurrentGeometry, island.CurrentIslandRectDip, null, openedByHover: true);
        };
        island.IslandHoverExited += () => flyout.NotifyTriggerHoverExited();
        flyout.OpenStateChanged += isOpen => island.SetFlyoutOpenState(isOpen);

        try
        {
            // Clear any pre-existing sessions and prewarm flyout HWND just like live startup
            sessions.DismissAllNotifications();
            island.Show();
            flyout.PrewarmHandle();
            await WaitFramesAsync(220);

            // --- STEP 1: Idle Compact Footprint + Neutral Surface Color + Zero Bottom Bar ---
            double idleW = island.CurrentIslandRectDip.Width;
            var idleBg = island.CurrentSurfaceBackgroundColor;
            bool idleBgNeutral = !idleBg.HasValue
                || idleBg.Value.A < 20
                || (Math.Max(idleBg.Value.R, Math.Max(idleBg.Value.G, idleBg.Value.B)) - Math.Min(idleBg.Value.R, Math.Min(idleBg.Value.G, idleBg.Value.B)) <= 18
                    && Math.Max(idleBg.Value.R, Math.Max(idleBg.Value.G, idleBg.Value.B)) <= 62);
            Assert("01_IdleCompact", idleW <= 198 && !flyout.IsFlyoutOpen, $"idleWidth={idleW:F0}, flyoutOpen={flyout.IsFlyoutOpen}");
            Assert("01b_IdleNeutralCalmSurface", idleBgNeutral && !island.IsBottomBarVisible && !island.IsMotionActive,
                $"bg={idleBg}, bottomBar={island.IsBottomBarVisible}, motion={island.IsMotionActive} (must be neutral dark/seamless, zero glowing bar, zero motion!)");
            CaptureComposite(Path.Combine(outDir, "e2e_01_idle_compact.png"), island, flyout, testTheme);

            // --- STEP 2: Click Island -> Instant Open + Adaptive Compact Empty Height (NO 480px void!) ---
            var swOpen = Stopwatch.StartNew();
            island.SimulateUserClick();
            swOpen.Stop();
            await WaitFramesAsync(240);

            double emptyFlyoutH = flyout.Height;
            Assert("02_ClickOpenInstant", flyout.IsFlyoutOpen && swOpen.ElapsedMilliseconds < 150,
                $"open={flyout.IsFlyoutOpen}, openMs={swOpen.ElapsedMilliseconds}ms");
            Assert("02b_AdaptiveEmptyHeight", emptyFlyoutH <= 165,
                $"emptyHeight={emptyFlyoutH:F0}px (ultra-minimalist <= 165px, zero tab bar bloat!)");
            Assert("02c_ChatHiddenWhenNoCliActive", !flyout.IsChatTabVisible,
                $"chatTabVisible={flyout.IsChatTabVisible} (must stay hidden when no CLI is active!)");
            CaptureComposite(Path.Combine(outDir, "e2e_02_click_open_empty_adaptive.png"), island, flyout, testTheme);

            // --- STEP 3: Click Island Again to Collapse (Direct Toggle) ---
            island.SimulateUserClick();
            await WaitFramesAsync(150);
            Assert("03_ClickToCollapse", !flyout.IsFlyoutOpen, $"openAfterSecondClick={flyout.IsFlyoutOpen}");

            // --- STEP 4: Re-open, then Simulate Deactivated + Immediate Click Race (<= 30ms) ---
            island.SimulateUserClick();
            await WaitFramesAsync(200);
            Assert("04a_ReopenBeforeRace", flyout.IsFlyoutOpen, $"open={flyout.IsFlyoutOpen}");

            // Simulate exact bug: Windows deactivates FlyoutWindow 20ms before Island click arrives!
            flyout.SimulateDeactivatedHide();
            await Task.Delay(20);
            island.SimulateUserClick();
            await WaitFramesAsync(360);
            Assert("04b_DeactivateClickNoBounce", !flyout.IsFlyoutOpen,
                $"openAfterDeactivateClickRace={flyout.IsFlyoutOpen} (must stay closed!)");

            // --- STEP 5: Live Agent Working -> Island Expands Calmly (STILL, Static Bar!) ---
            sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "e2e-agy",
                Provider = "antigravity",
                Source = "Antigravity",
                State = "thinking",
                Headline = "Pensando",
                Message = "Otimizando layout responsivo...",
                Project = "taskbar-agent",
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
            await WaitFramesAsync(340);

            double workingW = island.CurrentIslandRectDip.Width;
            Assert("05_AutoExpandOnWork", workingW >= 220 && !flyout.IsFlyoutOpen,
                $"workingWidth={workingW:F0}, flyoutOpen={flyout.IsFlyoutOpen}");
            Assert("05b_StillWhileThinking", !island.IsMotionActive && island.IsBottomBarVisible,
                $"motionWhileThinking={island.IsMotionActive}, staticBar={island.IsBottomBarVisible} (must stay STILL with static calm bar!)");
            CaptureComposite(Path.Combine(outDir, "e2e_03_live_thinking_expanded.png"), island, flyout, testTheme);

            // --- STEP 5c: Recoverable Mid-Turn Tool Error & PostToolUse(ask_question) Must Stay Calm! ---
            var retryPayload = LocalEventBridge.ParseIncomingPayload(
                "{\"hookEventName\":\"PostToolUse\",\"conversationId\":\"e2e-retry\",\"error\":\"file not found\",\"toolCall\":{\"name\":\"read_file\"}}",
                "antigravity")!;
            sessions.IngestHookEvent(retryPayload);
            await WaitFramesAsync(180);
            Assert("05c_RecoverableToolErrorStaysCalm", !island.IsMotionActive && sessions.GetUnreadNotificationCount() == 0,
                $"motion={island.IsMotionActive}, unread={sessions.GetUnreadNotificationCount()} (mid-turn retry must NOT cry wolf!)");
            sessions.DismissSession(retryPayload.SessionId!);

            // --- STEP 5d: Stop(Done) While User IS ALREADY WATCHING IDE (Foreground) -> Settles Straight to Compact Idle! ---
            sessions.ForegroundCheckerOverride = (_, _) => true;
            sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "e2e-agy",
                Provider = "antigravity",
                Source = "Antigravity",
                State = "done",
                Headline = "Concluído",
                Message = "Pronto em primeiro plano",
                Project = "taskbar-agent",
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
            await WaitFramesAsync(280);
            Assert("05d_ForegroundDoneZeroNoise",
                island.CurrentIslandRectDip.Width <= 198 && !island.IsMotionActive && !island.IsBottomBarVisible && sessions.GetUnreadNotificationCount() == 0,
                $"fgDoneWidth={island.CurrentIslandRectDip.Width:F0}, motion={island.IsMotionActive}, bar={island.IsBottomBarVisible}, unread={sessions.GetUnreadNotificationCount()} (must settle quietly to idle when user is watching IDE!)");
            sessions.ForegroundCheckerOverride = (_, _) => false;

            // --- STEP 6: Task Done in BACKGROUND -> Tier 1 Brief Peek -> Auto-Collapse -> Instant Clear on Focus Return! ---
            sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "e2e-agy",
                Provider = "antigravity",
                Source = "Antigravity",
                State = "done",
                Headline = "Concluído",
                Message = "Pronto para o próximo prompt",
                Project = "taskbar-agent",
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
            await WaitFramesAsync(320);
            double peekW = island.CurrentIslandRectDip.Width;
            Assert("06a_DoneBriefPeek", peekW >= 220 && island.IsMotionActive,
                $"peekWidth={peekW:F0}, motionOnDonePeek={island.IsMotionActive}");
            CaptureComposite(Path.Combine(outDir, "e2e_04_done_peek.png"), island, flyout, testTheme);

            // Wait for 3.5s peek auto-collapse timer
            await WaitFramesAsync(3900);
            double collapsedDoneW = island.CurrentIslandRectDip.Width;
            Assert("06b_DoneAutoCollapsed", collapsedDoneW < peekW - 20 && island.CurrentDetailText == "1 aviso" && !island.IsMotionActive && island.IsBottomBarVisible,
                $"collapsedAfterPeek={collapsedDoneW:F0} < peek={peekW:F0}, detail='{island.CurrentDetailText}', motion={island.IsMotionActive}, staticGreenBar={island.IsBottomBarVisible}");
            CaptureComposite(Path.Combine(outDir, "e2e_05_done_autocollapsed.png"), island, flyout, testTheme);

            // Verify INSTANT auto-clear when user Alt-Tabs back to the IDE!
            sessions.ForegroundCheckerOverride = (_, _) => true;
            sessions.RefreshNow();
            await WaitFramesAsync(260);
            Assert("06c_ReturnFocusToIdeClearsDoneImmediately", sessions.GetUnreadNotificationCount() == 0 && island.CurrentIslandRectDip.Width <= 198 && !island.IsBottomBarVisible,
                $"unreadAfterReturn={sessions.GetUnreadNotificationCount()}, width={island.CurrentIslandRectDip.Width:F0}, bottomBar={island.IsBottomBarVisible}");
            sessions.ForegroundCheckerOverride = (_, _) => false;

            // Re-seed 1 collapsed background Done alert for Flyout inspection steps 7-10
            sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "e2e-agy",
                Provider = "antigravity",
                Source = "Antigravity",
                State = "done",
                Headline = "Concluído",
                Message = "Pronto para o próximo prompt",
                Project = "taskbar-agent",
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
            await WaitFramesAsync(200);

            // --- STEP 7: Open Flyout with 1 Alert -> Tight Adaptive Card Height ---
            island.SimulateUserClick();
            await WaitFramesAsync(240);
            double oneAlertH = flyout.Height;
            Assert("07_OneAlertAdaptiveHeight", flyout.IsFlyoutOpen && oneAlertH <= 210,
                $"oneAlertHeight={oneAlertH:F0}px");
            CaptureComposite(Path.Combine(outDir, "e2e_06_flyout_1_alert_compact.png"), island, flyout, testTheme);

            // --- STEP 8: Add Urgent Claude Approval (Tier 2) -> Flyout Grows Smoothly ---
            sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "e2e-claude-perm",
                Provider = "claude",
                Source = "Claude Code",
                State = "waitinginput",
                Headline = "Aprovação!",
                Message = "Permitir Bash: git push origin main?",
                Project = "taskbar-agent",
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
            await WaitFramesAsync(300);
            double twoAlertH = flyout.Height;
            Assert("08_TwoAlertsAdaptiveGrowth", twoAlertH > oneAlertH + 30 && twoAlertH <= 360,
                $"twoAlertHeight={twoAlertH:F0}px (grew from {oneAlertH:F0}px)");
            Assert("08b_ChatAppearsWhenCliActive", flyout.IsChatTabVisible,
                $"chatTabVisibleWithActiveClaude={flyout.IsChatTabVisible}");
            Assert("08c_MotionStopsWhileFlyoutOpen", !island.IsMotionActive,
                $"motionWhileFlyoutOpen={island.IsMotionActive} (must pause shimmer while user is reading flyout!)");
            CaptureComposite(Path.Combine(outDir, "e2e_07_flyout_2_alerts_approval.png"), island, flyout, testTheme);

            // --- STEP 9: Switch to Chat & Settings Tabs -> Adaptive Heights ---
            flyout.SelectTab(1, refreshNow: true);
            await WaitFramesAsync(180);
            double chatH = flyout.Height;
            Assert("09a_ChatAdaptiveHeight", chatH >= 240 && chatH <= 340, $"emptyChatHeight={chatH:F0}px");
            CaptureComposite(Path.Combine(outDir, "e2e_08_flyout_chat_adaptive.png"), island, flyout, testTheme);

            flyout.SelectTab(2, refreshNow: true);
            await WaitFramesAsync(180);
            double appsH = flyout.Height;
            Assert("09b_AppsAdaptiveHeight", appsH >= 150 && appsH <= 520, $"appsHeight={appsH:F0}px");
            CaptureComposite(Path.Combine(outDir, "e2e_09a_flyout_apps_adaptive.png"), island, flyout, testTheme);

            flyout.SelectTab(3, refreshNow: true);
            await WaitFramesAsync(180);
            double settingsH = flyout.Height;
            Assert("09c_SettingsAdaptiveHeight", settingsH >= 320 && settingsH <= 520, $"settingsHeight={settingsH:F0}px");
            CaptureComposite(Path.Combine(outDir, "e2e_09_flyout_settings_adaptive.png"), island, flyout, testTheme);

            // --- STEP 10: One-Click Dismiss Shrinks Flyout & Escape Closes Cleanly ---
            flyout.SelectTab(0, refreshNow: true);
            await WaitFramesAsync(150);
            sessions.DismissSession("e2e-agy");
            await WaitFramesAsync(180);
            double afterDismissH = flyout.Height;
            Assert("10a_DismissShrinksFlyout", afterDismissH < twoAlertH - 30,
                $"afterDismiss={afterDismissH:F0}px < before={twoAlertH:F0}px");

            flyout.HandleEscapeKey();
            await WaitFramesAsync(160);
            Assert("10b_EscapeClosesFlyout", !flyout.IsFlyoutOpen, $"openAfterEsc={flyout.IsFlyoutOpen}");
            Assert("10b2_UrgentMotionResumesWhenFlyoutClosed", island.IsMotionActive && island.CurrentIslandRectDip.Width >= 250,
                $"motionAfterCloseWithUnreadApproval={island.IsMotionActive}, width={island.CurrentIslandRectDip.Width:F0}");

            // Verify Fatal Stop(ERROR) raises urgent animated red alert & expands to 268px
            sessions.DismissAllNotifications();
            await WaitFramesAsync(180);
            var fatalPayload = LocalEventBridge.ParseIncomingPayload(
                "{\"hookEventName\":\"Stop\",\"conversationId\":\"e2e-fatal\",\"terminationReason\":\"ERROR\",\"error\":\"Compilação falhou com 2 erros\"}",
                "antigravity")!;
            sessions.IngestHookEvent(fatalPayload);
            await WaitFramesAsync(280);
            Assert("10b3_FatalStopErrorAnimatesUrgently", island.IsMotionActive && island.CurrentIslandRectDip.Width >= 250,
                $"fatalMotion={island.IsMotionActive}, fatalWidth={island.CurrentIslandRectDip.Width:F0}");
            CaptureComposite(Path.Combine(outDir, "e2e_11_fatal_error_urgent.png"), island, flyout, testTheme);

            sessions.DismissAllNotifications();
            await WaitFramesAsync(280);
            Assert("10c_ClearReturnsCompactIdle", island.CurrentIslandRectDip.Width <= 198 && !island.IsMotionActive && !island.IsBottomBarVisible,
                $"finalWidth={island.CurrentIslandRectDip.Width:F0}, motion={island.IsMotionActive}, bottomBar={island.IsBottomBarVisible}");

            // --- STEP 11: WCAG 1.4.13 Hover-Intent & Post-Dismiss Hover Latch ---
            settings.Current.OpenOnHover = true;
            // After click-dismiss/Esc, staying hovered must NOT reopen flyout until pointer leaves & dwells
            island.SimulateUserClick(); // open
            await WaitFramesAsync(160);
            island.SimulateUserClick(); // dismiss while cursor is on island
            await WaitFramesAsync(120);
            island.SimulateHoverEnter(); // still over island right after dismiss
            await WaitFramesAsync(750);
            Assert("11a_PostDismissHoverLatch", !flyout.IsFlyoutOpen,
                $"openWhileLatched={flyout.IsFlyoutOpen} (must stay closed until pointer leaves!)");

            // Now pointer leaves and re-enters stationary for >420ms -> opens cleanly
            island.SimulateHoverLeave();
            await WaitFramesAsync(50);
            island.SimulateHoverEnter();
            await WaitFramesAsync(560);
            Assert("11b_StationaryDwellHoverOpens", flyout.IsFlyoutOpen,
                $"openAfterStationaryDwell={flyout.IsFlyoutOpen}");

            // Pointer leaves -> auto-closes after 380ms grace period
            island.SimulateHoverLeave();
            await WaitFramesAsync(520);
            Assert("11c_HoverPreviewAutoCloses", !flyout.IsFlyoutOpen,
                $"openAfterHoverGrace={flyout.IsFlyoutOpen}");
            settings.Current.OpenOnHover = false;

            // --- STEP 12: First-run inline Windows Notification Replacement prompt visual capture ---
            settings.Current.NotificationReplacementPrompted = false;
            settings.Current.ReplaceWindowsNotifications = false;
            island.SimulateUserClick();
            await WaitFramesAsync(220);
            double withPromptH = flyout.Height;
            Assert("12_NotificationPromptCompact", flyout.IsFlyoutOpen && withPromptH >= 150 && withPromptH <= 260,
                $"promptFlyoutHeight={withPromptH:F0}px");
            CaptureComposite(Path.Combine(outDir, "e2e_10_first_run_notification_prompt.png"), island, flyout, testTheme);
            flyout.HideFlyout();
            settings.Current.NotificationReplacementPrompted = true;
        }
        catch (Exception ex)
        {
            allPass = false;
            report.Add($"EXCEPTION: {ex}");
        }
        finally
        {
            flyout.Close();
            island.Close();
            File.WriteAllLines(Path.Combine(outDir, "e2e_report.txt"), report);
        }

        return allPass ? 0 : 1;
    }

    private static async Task WaitFramesAsync(int ms)
    {
        await Task.Delay(ms);
        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
    }

    /// <summary>
    /// Renders a true-to-life Windows 10 desktop + taskbar composite screenshot showing the live IslandWindow
    /// and (when open) the live FlyoutWindow docked directly above it.
    /// </summary>
    private static void CaptureComposite(string filePath, IslandWindow island, FlyoutWindow flyout, ShellThemeSnapshot theme)
    {
        double canvasW = 420;
        double taskbarH = 40;
        double flyoutH = flyout.IsFlyoutOpen ? flyout.Height : 0;
        double canvasH = Math.Max(110, flyoutH + taskbarH + 28);

        var rtb = new RenderTargetBitmap((int)Math.Ceiling(canvasW * 1.5), (int)Math.Ceiling(canvasH * 1.5), 144, 144, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();

        using (var dc = dv.RenderOpen())
        {
            // Simulated Windows 10 dark desktop wallpaper area
            dc.DrawRectangle(new SolidColorBrush(MediaColor.FromRgb(0x18, 0x1A, 0x1F)), null, new Rect(0, 0, canvasW, canvasH - taskbarH));
            // Simulated Windows 10 flat taskbar strip at bottom
            dc.DrawRectangle(new SolidColorBrush(MediaColor.FromRgb(0x10, 0x10, 0x10)), null, new Rect(0, canvasH - taskbarH, canvasW, taskbarH));
            dc.DrawLine(new System.Windows.Media.Pen(new SolidColorBrush(MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 1),
                new System.Windows.Point(0, canvasH - taskbarH), new System.Windows.Point(canvasW, canvasH - taskbarH));

            // Render live IslandWindow right-aligned near simulated system tray
            if (island.Content is Visual islandVisual)
            {
                double iw = island.ActualWidth > 10 ? island.ActualWidth : island.CurrentIslandRectDip.Width;
                double ih = island.ActualHeight > 10 ? island.ActualHeight : island.CurrentIslandRectDip.Height;
                var vb = new VisualBrush(islandVisual) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
                dc.DrawRectangle(vb, null, new Rect(canvasW - iw - 14, canvasH - ih, iw, ih));
            }

            // Render live FlyoutWindow docked flush above taskbar when open
            if (flyout.IsFlyoutOpen && flyout.Content is Visual flyoutVisual)
            {
                double fw = flyout.ActualWidth > 10 ? flyout.ActualWidth : flyout.Width;
                double fh = flyout.ActualHeight > 10 ? flyout.ActualHeight : flyout.Height;
                var fvb = new VisualBrush(flyoutVisual) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
                dc.DrawRectangle(fvb, null, new Rect(canvasW - fw - 14, canvasH - taskbarH - fh, fw, fh));
            }
        }

        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        enc.Save(fs);
    }
}
