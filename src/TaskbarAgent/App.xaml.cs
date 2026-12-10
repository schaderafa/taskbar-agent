using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using TaskbarAgent.Models;
using TaskbarAgent.Services;
using TaskbarAgent.Utils;
using TaskbarAgent.Windows;

namespace TaskbarAgent;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Local\\TaskbarAgent_SingleInstance_v1";

    private Mutex? _instanceMutex;
    private SettingsService? _settings;
    private ThemeService? _theme;
    private TaskbarAnchorService? _anchor;
    private SessionMonitorService? _sessions;
    private ToolLauncherService? _launcher;
    private ChatRunnerService? _chat;
    private HookManagerService? _hooks;
    private NotificationReplacementService? _notifications;
    private UpdateService? _updates;
    private LocalEventBridge? _bridge;
    private TrayIconService? _tray;
    private IslandWindow? _island;
    private FlyoutWindow? _flyout;
    private DispatcherTimer? _themePollTimer;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, exArgs) =>
        {
            try
            {
                var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskbarAgent");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(Path.Combine(logDir, "error.log"), $"[{DateTimeOffset.Now:O}] {exArgs.Exception}\n\n");
            }
            catch { }
            exArgs.Handled = true;
        };

        // 1. CLI --hook <provider> mode (reads hook JSON from stdin and posts to local bridge)
        if (HasArg(e.Args, "--hook"))
        {
            await RunHookForwarderAsync(e.Args);
            Shutdown(0);
            return;
        }

        // 2. CLI --notify mode (quick one-shot status update from any IDE/script)
        if (HasArg(e.Args, "--notify"))
        {
            await RunNotifySenderAsync(e.Args);
            Shutdown(0);
            return;
        }

        // 2b. Silent installer post-install configuration (--apply-install-choices)
        if (HasArg(e.Args, "--apply-install-choices"))
        {
            RunApplyInstallChoices(e.Args);
            Shutdown(0);
            return;
        }

        // 2c. Silent uninstaller cleanup (--restore-notifications)
        if (HasArg(e.Args, "--restore-notifications"))
        {
            var settings = new SettingsService();
            var notif = new NotificationReplacementService(settings.DataDirectory);
            notif.Disable();
            settings.Update(s =>
            {
                s.ReplaceWindowsNotifications = false;
                s.StartWithWindows = false;
            });
            Shutdown(0);
            return;
        }

        // 3. Automated self-test mode (--self-test)
        if (HasArg(e.Args, "--self-test"))
        {
            int code = await RunSelfTestAsync();
            Shutdown(code);
            return;
        }

        // 4. Visual snapshot rendering verifier (--verify-renders <dir>)
        var renderOut = GetArgValue(e.Args, "--verify-renders");
        if (!string.IsNullOrWhiteSpace(renderOut))
        {
            InitializeCoreServices(startBridge: false);
            int code = SnapshotVerifier.RenderAllSnapshots(
                renderOut, _settings!, _theme!, _anchor!, _sessions!, _launcher!, _chat!, _hooks!, _bridge!);
            DisposeServices();
            Shutdown(code);
            return;
        }

        // 4b. Automated human-like interactive E2E UI & screenshot suite (--e2e-human <dir>)
        var e2eOut = GetArgValue(e.Args, "--e2e-human");
        if (!string.IsNullOrWhiteSpace(e2eOut))
        {
            InitializeCoreServices(startBridge: false);
            int code = await HumanE2ERunner.RunAsync(
                e2eOut, _settings!, _theme!, _anchor!, _sessions!, _launcher!, _chat!, _hooks!);
            DisposeServices();
            Shutdown(code);
            return;
        }

        // 5. Normal interactive app startup (single instance)
        _instanceMutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            var settings = new SettingsService();
            await LocalEventBridge.SendOpenRequestAsync(settings.Current.BridgePort);
            Shutdown(0);
            return;
        }

        InitializeCoreServices(startBridge: true);

        _tray = new TrayIconService();
        _tray.UpdateIcon(_theme!.Current.IsDark, _sessions!.GetPrimarySession().EffectiveBrand);
        _tray.SetChatAvailable(_launcher!.GetActiveChatProviders(_sessions.GetSessions()).Count > 0);
        _tray.SetSilentMode(_settings!.Current.SilentMode);
        _theme.ThemeChanged += t => Dispatcher.BeginInvoke(() => _tray.UpdateIcon(t.IsDark, _sessions.GetPrimarySession().EffectiveBrand));
        _settings.SettingsChanged += s => Dispatcher.BeginInvoke(() => _tray.SetSilentMode(s.SilentMode));
        _sessions.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            _tray.UpdateIcon(_theme.Current.IsDark, _sessions.GetPrimarySession().EffectiveBrand);
            _tray.SetChatAvailable(_launcher.GetActiveChatProviders(_sessions.GetSessions()).Count > 0);
        });

        _island = new IslandWindow(_settings!, _theme, _anchor!, _sessions!);
        _flyout = new FlyoutWindow(_settings!, _theme, _anchor!, _sessions!, _launcher!, _chat!, _hooks!, _notifications!, _updates!);
        _flyout.IsTriggerHovered = () => _island.IsPointerInsideIsland;
        _island.IsChatAvailable = () => _launcher!.GetActiveChatProviders(_sessions!.GetSessions()).Count > 0;

        _island.IslandClicked += ToggleFlyout;
        _island.IslandHoverTriggered += () => OpenFlyout(null, openedByHover: true);
        _island.IslandHoverExited += () => _flyout.NotifyTriggerHoverExited();
        _island.ContextMenuRequested += ToggleSettingsFlyout;
        _island.QuickChatRequested += () => OpenFlyout(1, openedByHover: false);

        _flyout.OpenStateChanged += isOpen => _island.SetFlyoutOpenState(isOpen);
        _flyout.RealignRequested += () => _island.RepositionImmediately();
        _flyout.RestartForUpdateRequested += ExitApp;

        _tray.ToggleFlyoutRequested += ToggleFlyout;
        _tray.OpenChatRequested += () => OpenFlyout(1, openedByHover: false);
        _tray.OpenSettingsRequested += ToggleSettingsFlyout;
        _tray.ToggleSilentModeRequested += () => _settings.Update(s => s.SilentMode = !s.SilentMode);
        _tray.ToggleIslandVisibilityRequested += () => _island.ToggleVisibility();
        _tray.RefreshAnchorRequested += () => _island.RepositionImmediately();
        _tray.ExitRequested += ExitApp;

        // Warm tool cache off UI thread + pre-create Flyout HWND at idle so even click #1 is instant!
        _ = Task.Run(() => _launcher!.GetTools(forceRefresh: true));
        _ = Dispatcher.BeginInvoke(() => _flyout.PrewarmHandle(), DispatcherPriority.Background);

        // Silent background update check (8s after startup, throttled to once every 6h)
        if (_settings.Current.AutoCheckUpdates)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(8000).ConfigureAwait(false);
                if (_updates is not null)
                    await _updates.CheckForUpdatesAsync(force: false).ConfigureAwait(false);
            });
        }

        _themePollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _themePollTimer.Tick += (_, _) => _theme.Refresh();
        _themePollTimer.Start();

        _island.Show();
    }

    private void InitializeCoreServices(bool startBridge)
    {
        _settings = new SettingsService();
        _theme = new ThemeService(_settings);
        _theme.ApplyToApplicationResources(_theme.Current);

        _anchor = new TaskbarAnchorService();
        _sessions = new SessionMonitorService(_settings);
        _launcher = new ToolLauncherService();
        _chat = new ChatRunnerService(_settings, _launcher, _sessions);
        _hooks = new HookManagerService();
        _notifications = new NotificationReplacementService(_settings.DataDirectory);
        _updates = new UpdateService(_settings);
        _bridge = new LocalEventBridge(() => _sessions.GetSessions());

        _bridge.EventReceived += payload => _sessions.IngestHookEvent(payload);
        _bridge.OpenRequested += () => Dispatcher.BeginInvoke(() => OpenFlyout(null));

        if (startBridge)
            _bridge.Start(_settings.Current.BridgePort);

        _sessions.Start();
    }

    private void ToggleFlyout()
    {
        if (_flyout is null || _island is null) return;

        // Layer 2 race guard: if Deactivated JUST closed the flyout on this click, swallow the bounce!
        if (!_flyout.IsFlyoutOpen && _flyout.WasJustDismissedByDeactivation(320))
        {
            _island.SuppressHoverTemporarily();
            return;
        }

        if (_flyout.IsFlyoutOpen)
        {
            // If it was only a hover preview, clicking pins/activates it; if already clicked/open, closes it cleanly!
            if (_flyout.IsOpenedByHover)
                OpenFlyout(null, openedByHover: false);
            else
                _flyout.HideFlyout();
        }
        else
        {
            OpenFlyout(null, openedByHover: false);
        }
    }

    private void ToggleSettingsFlyout()
    {
        if (_flyout is null || _island is null) return;
        if (_flyout.IsFlyoutOpen && _flyout.IsSettingsOpen)
        {
            _flyout.HideFlyout();
            return;
        }
        OpenFlyout(3, openedByHover: false);
    }

    private void OpenFlyout(int? tabIndex, bool openedByHover = false)
    {
        if (_flyout is null || _island is null) return;
        _flyout.ShowAnchored(_island.CurrentGeometry, _island.CurrentIslandRectDip, tabIndex, openedByHover);
    }

    private static async Task RunHookForwarderAsync(string[] args)
    {
        var provider = GetArgValue(args, "--hook") ?? "claude";
        int port = int.TryParse(GetArgValue(args, "--port"), out var p) ? p : 47821;

        string stdin = string.Empty;
        try
        {
            if (Console.IsInputRedirected)
            {
                using var stdinStream = Console.OpenStandardInput();
                using var reader = new StreamReader(stdinStream, new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                stdin = await reader.ReadToEndAsync();
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(stdin))
        {
            await LocalEventBridge.SendRawHookAsync(stdin, provider, port);
        }
        else if (args.Length > 2)
        {
            // Codex passes JSON payload as final CLI argument
            var lastArg = args[^1];
            if (lastArg.TrimStart().StartsWith('{'))
                await LocalEventBridge.SendRawHookAsync(lastArg, provider, port);
        }
    }

    private static async Task RunNotifySenderAsync(string[] args)
    {
        int port = int.TryParse(GetArgValue(args, "--port"), out var p) ? p : 47821;
        var payload = new HookEventPayload
        {
            Provider = GetArgValue(args, "--provider") ?? "claude",
            Brand = GetArgValue(args, "--brand"),
            Source = GetArgValue(args, "--source"),
            State = GetArgValue(args, "--state") ?? "ready",
            Headline = GetArgValue(args, "--headline"),
            Message = GetArgValue(args, "--message") ?? "Aguardando prompt",
            Project = GetArgValue(args, "--project") ?? Path.GetFileName(Environment.CurrentDirectory),
            Cwd = GetArgValue(args, "--cwd") ?? Environment.CurrentDirectory,
            SessionId = GetArgValue(args, "--session")
        };

        await LocalEventBridge.SendEventAsync(payload, port);
    }

    private static void RunApplyInstallChoices(string[] args)
    {
        try
        {
            var settings = new SettingsService();
            var notif = new NotificationReplacementService(settings.DataDirectory);

            var replaceArg = GetArgValue(args, "--replace-notifications");
            bool replaceEnabled = false;
            if (!string.IsNullOrWhiteSpace(replaceArg) && !replaceArg.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                var keys = replaceArg.Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : replaceArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var (ok, _, _) = notif.Enable(keys);
                replaceEnabled = ok;
            }

            var startArg = GetArgValue(args, "--start-with-windows");
            bool? startWithWin = startArg is not null
                ? startArg.Equals("true", StringComparison.OrdinalIgnoreCase) || startArg == "1"
                : null;

            settings.Update(s =>
            {
                s.NotificationReplacementPrompted = true;
                s.ReplaceWindowsNotifications = replaceEnabled;
                if (startWithWin.HasValue)
                    s.StartWithWindows = startWithWin.Value;
            });

            if (HasArg(args, "--connect-hooks"))
            {
                var launcher = new ToolLauncherService();
                var hooks = new HookManagerService();
                foreach (var h in hooks.GetHookStatuses(launcher))
                {
                    if (h.IsToolDetected)
                        hooks.InstallHook(h.Provider);
                }
            }
        }
        catch { }
    }

    private async Task<int> RunSelfTestAsync()
    {
        var log = new List<string>();
        try
        {
            int testPort = FindFreeLocalPort();
            InitializeCoreServices(startBridge: false);
            _sessions!.ForegroundCheckerOverride = (_, _) => false;
            bool started = _bridge!.Start(testPort);
            log.Add($"Bridge started on :{testPort} => {started}");
            if (!started) return 2;

            // Test HTTP event ingestion (Claude native hook + direct event)
            bool sent1 = await LocalEventBridge.SendEventAsync(new HookEventPayload
            {
                SessionId = "selftest-claude",
                Provider = "claude",
                State = "working",
                Headline = "Editing",
                Message = "Self-test live update",
                Project = "taskbar-agent"
            }, testPort);

            bool sent2 = await LocalEventBridge.SendRawHookAsync(
                JsonSerializer.Serialize(new { hook_event_name = "BeforeTool", session_id = "selftest-gemini", cwd = Environment.CurrentDirectory, tool_name = "read_file" }),
                "gemini",
                testPort);

            bool sent3 = await LocalEventBridge.SendRawHookAsync(
                JsonSerializer.Serialize(new { hookEventName = "PreInvocation", conversationId = "selftest-agy-001", cwd = Environment.CurrentDirectory, lastUserInput = "Refatorar API" }),
                "antigravity",
                testPort);

            bool sent4 = await LocalEventBridge.SendRawHookAsync(
                JsonSerializer.Serialize(new { hook_event_name = "PermissionRequest", session_id = "selftest-perm", cwd = Environment.CurrentDirectory, tool_name = "Bash", tool_input = new { command = "git push" } }),
                "claude",
                testPort);

            // PostToolUse(ask_question) fires AFTER user already answered -> MUST be calm Thinking, NOT stale WaitingInput!
            bool sent5 = await LocalEventBridge.SendRawHookAsync(
                JsonSerializer.Serialize(new { hookEventName = "PostToolUse", conversationId = "selftest-ask-001", toolCall = new { name = "ask_question", args = new { questions = new[] { new { question = "Aplicar migração agora?" } } } } }),
                "antigravity",
                testPort);

            // Mid-turn recoverable PostToolUse error -> MUST stay calm Working ("Ajustando"), NOT screaming red Error!
            bool sent6 = await LocalEventBridge.SendRawHookAsync(
                JsonSerializer.Serialize(new { hookEventName = "PostToolUse", conversationId = "selftest-retry-001", error = "file does not exist", toolCall = new { name = "read_file" } }),
                "antigravity",
                testPort);

            // Fatal Stop (ERROR) -> MUST raise urgent red Error alert!
            bool sent7 = await LocalEventBridge.SendRawHookAsync(
                JsonSerializer.Serialize(new { hookEventName = "Stop", conversationId = "selftest-fatal-001", terminationReason = "ERROR", error = "Falha crítica na execução" }),
                "antigravity",
                testPort);

            // Test file-inbox fallback delivery
            LocalEventBridge.WriteInboxFallback(JsonSerializer.Serialize(new
            {
                sessionId = "selftest-inbox",
                provider = "codex",
                state = "working",
                headline = "Inbox",
                message = "File drop verified",
                project = "taskbar-agent"
            }));

            await Task.Delay(340);
            var sessions = _sessions!.GetSessions();
            bool hasClaude = sessions.Any(s => s.Id == "selftest-claude" && s.State == AgentState.Working);
            bool hasGemini = sessions.Any(s => s.Id == "selftest-gemini" && s.Provider == ProviderKind.Gemini);
            bool hasAgy = sessions.Any(s => s.Id == "agy-selftest-agy" && s.Provider == ProviderKind.Antigravity && s.State == AgentState.Thinking);
            bool hasPerm = sessions.Any(s => s.Id == "selftest-perm" && s.State == AgentState.WaitingInput);
            bool askNotStale = sessions.Any(s => s.Id == "agy-selftest-ask" && s.State == AgentState.Thinking && !s.IsUrgentAlert);
            bool retryNotFatal = sessions.Any(s => s.Id == "agy-selftest-ret" && s.State == AgentState.Working && !s.IsUrgentAlert);
            bool fatalIsError = sessions.Any(s => s.Id == "agy-selftest-fat" && s.State == AgentState.Error && s.IsUrgentAlert);
            bool hasInbox = sessions.Any(s => s.Id == "selftest-inbox" && s.Provider == ProviderKind.Codex);
            bool unreadOk = _sessions.GetUnreadNotificationCount() >= 2; // perm + fatal error

            // Verify foreground calm rule: Done while user IS watching IDE must settle quietly (0 unread, removed!)
            _sessions.ForegroundCheckerOverride = (_, _) => true;
            _sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "selftest-fg-done",
                Provider = "antigravity",
                State = "done",
                Headline = "Concluído",
                Message = "Silencioso em primeiro plano",
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
            bool fgDoneQuiet = !_sessions.GetSessions().Any(s => s.Id == "selftest-fg-done");
            _sessions.ForegroundCheckerOverride = (_, _) => false;

            // Verify sampled taskbar color guard rejects brown (#644A23), bright orange, mismatched themes
            bool colorGuardOk =
                TaskbarAnchorService.ValidateSampledTaskbarColor(System.Windows.Media.Color.FromRgb(0x64, 0x4A, 0x23), isDark: true, allowColoredTaskbar: false) is null
                && TaskbarAnchorService.ValidateSampledTaskbarColor(System.Windows.Media.Color.FromRgb(0xFF, 0x88, 0x00), isDark: true, allowColoredTaskbar: false) is null
                && TaskbarAnchorService.ValidateSampledTaskbarColor(System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF), isDark: true, allowColoredTaskbar: false) is null
                && TaskbarAnchorService.ValidateSampledTaskbarColor(System.Windows.Media.Color.FromRgb(0x12, 0x12, 0x12), isDark: false, allowColoredTaskbar: false) is null
                && TaskbarAnchorService.ValidateSampledTaskbarColor(System.Windows.Media.Color.FromRgb(0x10, 0x10, 0x10), isDark: true, allowColoredTaskbar: false) is not null
                && TaskbarAnchorService.ValidateSampledTaskbarColor(System.Windows.Media.Color.FromRgb(0xEE, 0xEE, 0xEE), isDark: false, allowColoredTaskbar: false) is not null;

            // Verify PEB CurrentDirectory reader on current process
            var ownCwd = TaskbarAgent.Native.Win32Native.TryGetProcessCurrentDirectory(Environment.ProcessId);
            bool pebCwdOk = !string.IsNullOrWhiteSpace(ownCwd) && Directory.Exists(ownCwd);

            // Verify notification dismiss flow
            _sessions.DismissSession("selftest-perm");
            bool dismissOk = !_sessions.GetSessions().Any(s => s.Id == "selftest-perm");

            // Verify monotonic ordering: a late PostInvocation must NEVER overwrite a newer Stop (Done)
            var tStop = DateTimeOffset.UtcNow;
            var tOldPost = tStop.AddSeconds(-2);
            _sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "selftest-order",
                Provider = "antigravity",
                State = "done",
                Headline = "Concluído",
                Message = "Finalizado",
                EventTimestampUtc = tStop
            });
            _sessions.IngestHookEvent(new HookEventPayload
            {
                SessionId = "selftest-order",
                Provider = "antigravity",
                State = "working",
                Headline = "Analisando",
                Message = "Revisando resultado...",
                EventTimestampUtc = tOldPost
            });
            bool orderOk = _sessions.GetSessions().Any(s => s.Id == "selftest-order" && s.State == AgentState.Done);

            // Test Hook Manager non-destructively on temp files (Claude + Antigravity)
            var tmpDir = Path.Combine(Path.GetTempPath(), "TaskbarAgent_SelfTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            var tmpClaude = Path.Combine(tmpDir, "claude_settings.json");
            File.WriteAllText(tmpClaude, "{\"model\":\"sonnet\",\"theme\":\"dark\"}");
            var (hOk, _) = _hooks!.InstallHook(ProviderKind.Claude, tmpClaude);
            var mergedContent = File.ReadAllText(tmpClaude);
            bool preservesOriginal = mergedContent.Contains("\"sonnet\"")
                && mergedContent.Contains("TaskbarAgent")
                && mergedContent.Contains("PermissionRequest")
                && !mergedContent.Contains("\\u0022");
            var (uOk, _) = _hooks.UninstallHook(ProviderKind.Claude, tmpClaude);
            var cleanedContent = File.ReadAllText(tmpClaude);
            bool cleanlyRemoved = cleanedContent.Contains("\"sonnet\"") && !cleanedContent.Contains("TaskbarAgent");

            var tmpAgy = Path.Combine(tmpDir, "hooks.json");
            var (agyOk, _) = _hooks.InstallHook(ProviderKind.Antigravity, tmpAgy);
            var agyContent = File.ReadAllText(tmpAgy);
            bool agyValid = agyContent.Contains("taskbar-agent") && agyContent.Contains("PreInvocation") && agyContent.Contains("Stop");
            var (agyUnOk, _) = _hooks.UninstallHook(ProviderKind.Antigravity, tmpAgy);
            bool agyCleaned = !File.ReadAllText(tmpAgy).Contains("TaskbarAgent");
            Directory.Delete(tmpDir, recursive: true);

            // Test Taskbar Anchor geometry for all 4 edges (Bottom Win10/Win11, Left, Right)
            var bottomGeo = new TaskbarGeometry { Edge = TaskbarEdge.Bottom, TaskbarRectPx = new Rect(0, 1032, 1920, 48), MonitorBoundsPx = new Rect(0, 0, 1920, 1080), DpiScale = 1.0, IsCenteredWin11 = false };
            var leftGeo = new TaskbarGeometry { Edge = TaskbarEdge.Left, TaskbarRectPx = new Rect(0, 0, 64, 1080), MonitorBoundsPx = new Rect(0, 0, 1920, 1080), DpiScale = 1.0 };
            var rightGeo = new TaskbarGeometry { Edge = TaskbarEdge.Right, TaskbarRectPx = new Rect(1856, 0, 64, 1080), MonitorBoundsPx = new Rect(0, 0, 1920, 1080), DpiScale = 1.0 };

            var bIsland = _anchor!.ComputeIslandBoundsDip(bottomGeo, IslandPositionMode.AutoWeatherSlot, true, 228, 0, 0);
            var w10Flyout = _anchor.ComputeFlyoutBoundsDip(bottomGeo, bIsland, 396, 480, isWin11: false);
            var lIsland = _anchor.ComputeIslandBoundsDip(leftGeo, IslandPositionMode.AutoWeatherSlot, true, 88, 0, 0);
            var rFlyout = _anchor.ComputeFlyoutBoundsDip(rightGeo, new Rect(1860, 800, 56, 88), 420, 530, isWin11: true);

            bool geoOk = bIsland.Top >= 1032 && bIsland.Bottom <= 1080
                && Math.Abs(w10Flyout.Bottom - 1032) < 1.5
                && lIsland.Left >= 0 && lIsland.Right <= 64
                && rFlyout.Right < 1856;

            // Product services checks (version comparator, HTTPS update guard, path sanitizer, notification AppId filter)
            bool verOk = UpdateService.IsNewerSemanticVersion("1.2.0", "1.3.0")
                && !UpdateService.IsNewerSemanticVersion("1.2.0", "1.2.0")
                && !UpdateService.IsNewerSemanticVersion("1.2.1", "1.2.0")
                && UpdateService.IsTrustedGitHubDownloadUrl("https://github.com/schaderafa/taskbar-agent/releases/download/v1.2.0/TaskbarAgent-win-x64.zip")
                && !UpdateService.IsTrustedGitHubDownloadUrl("http://github.com/schaderafa/taskbar-agent/file.zip")
                && !UpdateService.IsTrustedGitHubDownloadUrl("https://evil.example.com/TaskbarAgent.zip")
                && UpdateService.SanitizePathSegment("../1.2.0") == "1.2.0";
            bool notifFilterOk = NotificationReplacementService.IsTargetAppId("electron.app.Antigravity")
                && NotificationReplacementService.IsTargetAppId("com.squirrel.AnthropicClaude.claude")
                && !NotificationReplacementService.IsTargetAppId("TaskbarAgent");

            // Tool & project discovery check
            var tools = _launcher!.GetTools(forceRefresh: true);
            var projects = _sessions.GetProjects();

            log.Add($"Event send: direct={sent1}, gemini={sent2}, agy={sent3}, perm={sent4}, ask={sent5}, retry={sent6}, fatal={sent7}");
            log.Add($"Sessions: claude={hasClaude}, gemini={hasGemini}, agy={hasAgy}, perm={hasPerm}, askCalm={askNotStale}, retryCalm={retryNotFatal}, fatalErr={fatalIsError}, inbox={hasInbox}");
            log.Add($"Calm-Tech checks: fgDoneQuiet={fgDoneQuiet}, colorGuard={colorGuardOk}, unread={unreadOk}, dismiss={dismissOk}, orderGuard={orderOk}, pebCwd={pebCwdOk} ({ownCwd})");
            log.Add($"Product checks: updateSemVer={verOk}, notifFilter={notifFilterOk}, version={UpdateService.CurrentVersionString}");
            log.Add($"HookManager Claude roundtrip: install={hOk}, preserves={preservesOriginal}, uninstall={uOk}, clean={cleanlyRemoved}");
            log.Add($"HookManager Antigravity roundtrip: install={agyOk}, valid={agyValid}, uninstall={agyUnOk}, clean={agyCleaned}");
            log.Add($"Geometry check (H/V/Win10FlushFlyout): {geoOk} | Bottom={bIsland} | Win10FlyoutBottom={w10Flyout.Bottom}");
            log.Add($"Detected tools={tools.Count} (installed={tools.Count(t => t.IsInstalled)}), projects={projects.Count}, sessions={sessions.Count}");
            log.Add($"Installed CLIs: {string.Join(", ", tools.Where(t => t.Category == ToolCategory.Cli && t.IsInstalled).Select(t => t.Name))}");
            log.Add($"Installed IDEs: {string.Join(", ", tools.Where(t => t.Category == ToolCategory.Ide && t.IsInstalled).Select(t => t.Name))}");

            var reportPath = Path.Combine(AppContext.BaseDirectory, "selftest_report.txt");
            File.WriteAllLines(reportPath, log);

            bool allPass = sent1 && sent2 && sent3 && sent4 && sent5 && sent6 && sent7
                && hasClaude && hasGemini && hasAgy && hasPerm && askNotStale && retryNotFatal && fatalIsError && hasInbox
                && fgDoneQuiet && colorGuardOk && unreadOk && dismissOk && orderOk && pebCwdOk
                && verOk && notifFilterOk
                && hOk && preservesOriginal && uOk && cleanlyRemoved
                && agyOk && agyValid && agyUnOk && agyCleaned
                && geoOk;
            DisposeServices();
            return allPass ? 0 : 1;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "selftest_report.txt"), ex.ToString());
            DisposeServices();
            return 99;
        }
    }

    private void ExitApp()
    {
        _themePollTimer?.Stop();
        _flyout?.Close();
        _island?.Close();
        DisposeServices();
        Shutdown(0);
    }

    private void DisposeServices()
    {
        _tray?.Dispose();
        _bridge?.Dispose();
        _sessions?.Dispose();
        _updates?.Dispose();
        _theme?.Dispose();
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
    }

    private static int FindFreeLocalPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool HasArg(string[] args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
