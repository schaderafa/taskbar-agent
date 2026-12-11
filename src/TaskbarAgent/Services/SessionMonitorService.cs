using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskbarAgent.Models;
using TaskbarAgent.Native;

namespace TaskbarAgent.Services;

public sealed class SessionMonitorService : IDisposable
{
    private sealed record OpenWindowInfo(
        nint Handle,
        int ProcessId,
        string ProcessName,
        ProviderKind Provider,
        string AppName,
        string Title,
        string ExtractedProject);

    private sealed record AmbientContext(
        ProviderKind Provider,
        BrandKind Brand,
        string SourceName,
        string? ProcessName,
        string? ProjectHint,
        DateTimeOffset UpdatedAt);

    private readonly SettingsService _settings;
    private readonly ConcurrentDictionary<string, AgentSession> _hookSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AgentSession> _chatSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    private List<AgentSession> _snapshotSessions = [];
    private List<ProjectWorkspace> _snapshotProjects = [];
    private AmbientContext _ambientContext = new(ProviderKind.Ide, BrandKind.GenericIde, "Taskbar Agent", null, null, DateTimeOffset.MinValue);
    private AmbientContext? _lastFocusedAmbient;
    private AmbientContext? _lastHookAmbient;
    private long _lastFgNudgeTickMs;
    private long _lastActiveTickMs;
    private System.Threading.Timer? _pollTimer;
    private int _selectedIndex;
    private int _refreshRunning;
    private int _refreshDirty;
    private string _lastStateFingerprint = string.Empty;
    private bool _userManuallySelectedProject;
    private bool _disposed;

    public event Action? StateChanged;

    /// <summary>
    /// Optional foreground detector override for deterministic automated testing of background vs foreground alert rules.
    /// </summary>
    public Func<ProviderKind, nint, bool>? ForegroundCheckerOverride { get; set; }

    public SessionMonitorService(SettingsService settings)
    {
        _settings = settings;
    }

    public void Start()
    {
        RefreshNow();
        _pollTimer = new System.Threading.Timer(_ => RefreshNow(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public IReadOnlyList<AgentSession> GetSessions()
    {
        lock (_sync)
            return _snapshotSessions.ToList();
    }

    public IReadOnlyList<ProjectWorkspace> GetProjects()
    {
        lock (_sync)
            return _snapshotProjects.ToList();
    }

    public int GetUnreadNotificationCount()
    {
        lock (_sync)
            return _snapshotSessions.Count(s => s.UnreadNotification && s.IsActionableAlert);
    }

    /// <summary>
    /// True when at least one live agent session OR a recognized AI IDE / CLI is currently active.
    /// Used by IslandPresenceMode.OnlyWhenAgentActive for zero-footprint Zen mode.
    /// </summary>
    public bool HasActiveAgentOrIde
    {
        get
        {
            // Grace period (20s) so a transient scan miss never makes the island vanish/blink.
            lock (_sync)
            {
                bool active = _snapshotSessions.Count > 0 || _ambientContext.Brand != BrandKind.GenericIde;
                long now = Environment.TickCount64;
                if (active)
                {
                    _lastActiveTickMs = now;
                    return true;
                }
                return _lastActiveTickMs != 0 && now - _lastActiveTickMs < 20_000;
            }
        }
    }

    public AgentSession GetPrimarySession()
    {
        lock (_sync)
        {
            if (_snapshotSessions.Count == 0)
                return CreateIdleDefaultSession();

            if (_selectedIndex >= _snapshotSessions.Count)
                _selectedIndex = 0;

            return _snapshotSessions[_selectedIndex];
        }
    }

    public void CycleSelection(int delta)
    {
        lock (_sync)
        {
            if (_snapshotSessions.Count <= 1) return;
            _selectedIndex = (_selectedIndex + delta) % _snapshotSessions.Count;
            if (_selectedIndex < 0) _selectedIndex += _snapshotSessions.Count;
        }
        StateChanged?.Invoke();
    }

    public void SelectSessionById(string sessionId)
    {
        lock (_sync)
        {
            var idx = _snapshotSessions.FindIndex(s => string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _selectedIndex = idx;
        }
        StateChanged?.Invoke();
    }

    public void DismissSession(string sessionId)
    {
        _hookSessions.TryRemove(sessionId, out _);
        if (_chatSessions.TryGetValue(sessionId, out var chatSess) && !chatSess.IsActiveWork)
            _chatSessions.TryRemove(sessionId, out _);

        ApplyInstantSnapshotRemoval(s => string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
        _ = Task.Run(RefreshNow);
    }

    public void MarkSessionFocused(string sessionId)
    {
        bool removedDone = false;
        if (_hookSessions.TryGetValue(sessionId, out var hs))
        {
            hs.UnreadNotification = false;
            hs.PeekUntilUtc = null;
            if (hs.State == AgentState.Done)
            {
                _hookSessions.TryRemove(sessionId, out _);
                removedDone = true;
            }
        }

        if (_chatSessions.TryGetValue(sessionId, out var cs))
        {
            cs.UnreadNotification = false;
            cs.PeekUntilUtc = null;
            if (cs.State == AgentState.Done)
            {
                _chatSessions.TryRemove(sessionId, out _);
                removedDone = true;
            }
        }

        if (removedDone)
            ApplyInstantSnapshotRemoval(s => string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
        else
            StateChanged?.Invoke();

        _ = Task.Run(RefreshNow);
    }

    public void DismissAllNotifications()
    {
        foreach (var kv in _hookSessions.ToArray())
        {
            if (!kv.Value.IsActiveWork)
                _hookSessions.TryRemove(kv.Key, out _);
            else
                kv.Value.UnreadNotification = false;
        }

        foreach (var kv in _chatSessions.ToArray())
        {
            if (!kv.Value.IsActiveWork)
                _chatSessions.TryRemove(kv.Key, out _);
            else
                kv.Value.UnreadNotification = false;
        }

        ApplyInstantSnapshotRemoval(s => !s.IsActiveWork);
        _ = Task.Run(RefreshNow);
    }

    public void NotifyForegroundChanged()
    {
        if (_disposed) return;
        long nowMs = Environment.TickCount64;
        if (nowMs - Interlocked.Read(ref _lastFgNudgeTickMs) < 80) return;
        Interlocked.Exchange(ref _lastFgNudgeTickMs, nowMs);
        _ = Task.Run(RefreshNow);
    }

    private void ApplyInstantSnapshotRemoval(Predicate<AgentSession> removePredicate)
    {
        lock (_sync)
        {
            _snapshotSessions.RemoveAll(removePredicate);
            if (_selectedIndex >= _snapshotSessions.Count) _selectedIndex = 0;
            _lastStateFingerprint = ComputeFingerprint(_snapshotSessions, _snapshotProjects, _selectedIndex, _ambientContext);
        }
        StateChanged?.Invoke();
    }

    private void ApplyInstantSnapshotUpsert(AgentSession session)
    {
        lock (_sync)
        {
            _snapshotSessions.RemoveAll(s => string.Equals(s.Id, session.Id, StringComparison.OrdinalIgnoreCase));
            if (session.IsActiveWork || session.IsActionableAlert)
                _snapshotSessions.Add(session);

            _snapshotSessions = _snapshotSessions
                .OrderByDescending(s => s.Priority)
                .ThenByDescending(s => s.UnreadNotification)
                .ThenByDescending(s => s.UpdatedAt)
                .Take(12)
                .ToList();

            _selectedIndex = 0;
            _lastStateFingerprint = ComputeFingerprint(_snapshotSessions, _snapshotProjects, _selectedIndex, _ambientContext);
        }
        StateChanged?.Invoke();
    }

    public void IngestHookEvent(HookEventPayload payload)
    {
        var provider = ParseProvider(payload.Provider);
        var state = ParseState(payload.State);
        var id = string.IsNullOrWhiteSpace(payload.SessionId)
            ? $"hook-{provider.ToString().ToLowerInvariant()}"
            : payload.SessionId!;

        if (state is AgentState.Idle or AgentState.Ready)
        {
            _hookSessions.TryRemove(id, out _);
            ApplyInstantSnapshotRemoval(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            _ = Task.Run(RefreshNow);
            return;
        }

        var validCwd = (!string.IsNullOrWhiteSpace(payload.Cwd) && Directory.Exists(payload.Cwd) && !IsJunkProjectPath(payload.Cwd))
            ? payload.Cwd
            : null;

        var now = DateTimeOffset.UtcNow;
        var eventTs = payload.EventTimestampUtc ?? now;
        bool isActive = state is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;

        // Never revive a zombie "running" state from a stale event older than 45 seconds
        if (isActive && payload.EventTimestampUtc.HasValue && (now - payload.EventTimestampUtc.Value) > TimeSpan.FromSeconds(45))
            return;

        _hookSessions.TryGetValue(id, out var prior);

        // Enforce monotonic timestamp order so a late PostInvocation/PreToolUse can NEVER overwrite a newer Stop
        if (prior is not null && prior.LastEventTimestampUtc > DateTimeOffset.MinValue && eventTs < prior.LastEventTimestampUtc)
            return;

        bool isDemoPulse = string.Equals(id, "demo-onboarding-pulse", StringComparison.OrdinalIgnoreCase);
        bool userAlreadyWatching = !isDemoPulse && IsProviderCurrentlyForeground(provider, prior?.WindowHandle ?? nint.Zero);

        // Calm-Tech core rule: if the user is ALREADY focused directly inside this IDE watching it finish,
        // do NOT fire a distracting Done animation, chime, or unread "1 aviso" badge — settle quietly to compact idle!
        if (state == AgentState.Done && userAlreadyWatching)
        {
            _hookSessions.TryRemove(id, out _);
            ApplyInstantSnapshotRemoval(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            _ = Task.Run(RefreshNow);
            return;
        }

        var projectName = !string.IsNullOrWhiteSpace(payload.Project)
            ? payload.Project!
            : (validCwd is not null
                ? Path.GetFileName(validCwd.TrimEnd('\\', '/'))
                : (prior?.ProjectName ?? DefaultSourceName(provider)));

        bool wasActive = prior is not null && prior.IsActiveWork;

        var startedAt = (wasActive && isActive && prior is not null)
            ? prior.StartedWorkingAt
            : (prior is not null && !isActive ? prior.StartedWorkingAt : now);

        TimeSpan? completedDuration = (state == AgentState.Done && wasActive && prior is not null)
            ? now - prior.StartedWorkingAt
            : prior?.LastWorkDuration;

        string detail = string.IsNullOrWhiteSpace(payload.Message) ? projectName : payload.Message!;
        if (state == AgentState.Done && completedDuration.HasValue && completedDuration.Value.TotalSeconds >= 3)
        {
            string durLabel = FormatCompactDuration(completedDuration.Value);
            if (!detail.Contains(durLabel, StringComparison.OrdinalIgnoreCase))
                detail = $"Concluído em {durLabel} · {detail}";
        }

        bool isAlert = state is AgentState.WaitingInput or AgentState.Error or AgentState.Done;

        var resolvedBrand = BrandCatalog.TryParseHint(payload.Brand, preferCliVariant: true)
            ?? BrandCatalog.TryParseHint(payload.Source, preferCliVariant: true)
            ?? BrandCatalog.TryParseHint(payload.Provider, preferCliVariant: true)
            ?? BrandCatalog.FromCliProvider(provider);

        var session = new AgentSession
        {
            Id = id,
            Provider = provider,
            Brand = resolvedBrand,
            SourceName = string.IsNullOrWhiteSpace(payload.Source) ? DefaultSourceName(provider) : payload.Source!,
            ProjectName = string.IsNullOrWhiteSpace(projectName) ? DefaultSourceName(provider) : projectName,
            ProjectPath = validCwd ?? prior?.ProjectPath ?? string.Empty,
            State = state,
            Headline = string.IsNullOrWhiteSpace(payload.Headline) ? DefaultHeadline(state) : payload.Headline!,
            Detail = detail,
            ActiveTool = payload.Tool ?? string.Empty,
            ProcessId = payload.Pid ?? prior?.ProcessId,
            WindowHandle = prior?.WindowHandle ?? nint.Zero,
            StartedWorkingAt = startedAt,
            LastEventTimestampUtc = eventTs,
            LastWorkDuration = completedDuration,
            PeekUntilUtc = (state == AgentState.Done && !_settings.Current.SilentMode) ? now.AddSeconds(3.5) : null,
            UpdatedAt = now,
            IsLiveProcess = true,
            IsFromHook = true,
            UnreadNotification = isAlert
        };

        _hookSessions[id] = session;

        if (!string.Equals(id, "demo-onboarding-pulse", StringComparison.OrdinalIgnoreCase))
        {
            _lastHookAmbient = new AmbientContext(
                provider,
                resolvedBrand,
                session.SourceName,
                null,
                string.IsNullOrWhiteSpace(projectName) ? null : projectName,
                now);
        }

        var prevState = prior?.State ?? AgentState.Ready;
        var elapsed = prior is not null ? now - prior.StartedWorkingAt : TimeSpan.Zero;
        if (!_settings.Current.SilentMode && !userAlreadyWatching)
            SoundService.NotifyTransition(prevState, state, elapsed, _settings.Current.EnableSubtleSounds);

        ApplyInstantSnapshotUpsert(session);
        _ = Task.Run(RefreshNow);
    }

    public void UpsertChatSession(
        string threadId,
        ProviderKind provider,
        string projectName,
        string projectPath,
        AgentState state,
        string headline,
        string detail)
    {
        var id = $"chat-{threadId}";
        _chatSessions.TryGetValue(id, out var prior);
        bool wasActive = prior is not null && prior.IsActiveWork;
        bool isActive = state is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
        var now = DateTimeOffset.UtcNow;

        var startedAt = (wasActive && isActive && prior is not null)
            ? prior.StartedWorkingAt
            : (prior is not null && !isActive ? prior.StartedWorkingAt : now);

        TimeSpan? completedDuration = (state == AgentState.Done && wasActive && prior is not null)
            ? now - prior.StartedWorkingAt
            : prior?.LastWorkDuration;

        bool isAlert = state is AgentState.WaitingInput or AgentState.Error or AgentState.Done;
        string finalDetail = detail;
        if (state == AgentState.Done && completedDuration.HasValue && completedDuration.Value.TotalSeconds >= 3)
            finalDetail = $"Concluído em {FormatCompactDuration(completedDuration.Value)} · {projectName}";

        var chatSession = new AgentSession
        {
            Id = id,
            Provider = provider,
            Brand = BrandCatalog.FromCliProvider(provider),
            SourceName = DefaultSourceName(provider),
            ProjectName = string.IsNullOrWhiteSpace(projectName) ? DefaultSourceName(provider) : projectName,
            ProjectPath = projectPath,
            State = state,
            Headline = headline,
            Detail = finalDetail,
            StartedWorkingAt = startedAt,
            LastEventTimestampUtc = now,
            LastWorkDuration = completedDuration,
            PeekUntilUtc = (state == AgentState.Done && !_settings.Current.SilentMode) ? now.AddSeconds(3.5) : null,
            UpdatedAt = now,
            IsLiveProcess = isActive,
            IsFromBuiltInChat = true,
            UnreadNotification = isAlert
        };
        _chatSessions[id] = chatSession;

        var prevState = prior?.State ?? AgentState.Ready;
        if (!_settings.Current.SilentMode)
            SoundService.NotifyTransition(prevState, state, now - startedAt, _settings.Current.EnableSubtleSounds);

        ApplyInstantSnapshotUpsert(chatSession);
        _ = Task.Run(RefreshNow);
    }

    public void AddOrPinProject(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var norm = Path.GetFullPath(folderPath);
        var name = Path.GetFileName(norm.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = norm;

        _userManuallySelectedProject = true;
        _settings.Update(s =>
        {
            var existing = s.SavedProjects.FirstOrDefault(p => string.Equals(p.Path, norm, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.IsPinned = true;
                existing.LastUsedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                s.SavedProjects.Add(new ProjectWorkspace
                {
                    Name = name,
                    Path = norm,
                    DiscoveredFrom = "Fixado",
                    IsPinned = true,
                    LastUsedAt = DateTimeOffset.UtcNow
                });
            }
            s.ActiveProjectPath = norm;
        });

        _ = Task.Run(RefreshNow);
    }

    public void SetActiveProject(string folderPath)
    {
        _userManuallySelectedProject = true;
        _settings.Update(s => s.ActiveProjectPath = folderPath);
        StateChanged?.Invoke();
    }

    public ProjectWorkspace? RemoveSavedProject(string folderPath)
    {
        ProjectWorkspace? removed = null;
        _settings.Update(s =>
        {
            removed = s.SavedProjects.FirstOrDefault(p => string.Equals(p.Path, folderPath, StringComparison.OrdinalIgnoreCase));
            if (removed is not null)
                s.SavedProjects.Remove(removed);
            if (string.Equals(s.ActiveProjectPath, folderPath, StringComparison.OrdinalIgnoreCase))
                s.ActiveProjectPath = s.SavedProjects.FirstOrDefault()?.Path;
        });
        _ = Task.Run(RefreshNow);
        return removed;
    }

    public void TriggerDemoPulse(ProviderKind provider, string projectName, BrandKind? brandOverride = null)
    {
        var brand = brandOverride ?? BrandCatalog.FromCliProvider(provider);
        IngestHookEvent(new HookEventPayload
        {
            SessionId = "demo-onboarding-pulse",
            Provider = provider.ToString().ToLowerInvariant(),
            Brand = brand.ToString(),
            Source = BrandCatalog.Get(brand).DisplayName,
            State = "working",
            Headline = "Teste ao vivo",
            Message = string.IsNullOrWhiteSpace(projectName) ? "Ilha ativa na barra" : projectName,
            Project = string.IsNullOrWhiteSpace(projectName) ? "Taskbar Agent" : projectName,
            EventTimestampUtc = DateTimeOffset.UtcNow
        });

        _ = Task.Run(async () =>
        {
            await Task.Delay(2400).ConfigureAwait(false);
            if (_disposed) return;
            IngestHookEvent(new HookEventPayload
            {
                SessionId = "demo-onboarding-pulse",
                Provider = provider.ToString().ToLowerInvariant(),
                Brand = brand.ToString(),
                Source = BrandCatalog.Get(brand).DisplayName,
                State = "done",
                Headline = "Concluído",
                Message = "Teste na Ilha concluído",
                Project = string.IsNullOrWhiteSpace(projectName) ? "Taskbar Agent" : projectName,
                EventTimestampUtc = DateTimeOffset.UtcNow
            });
        });
    }

    public void RefreshNow()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _refreshDirty, 1);
        if (Interlocked.Exchange(ref _refreshRunning, 1) == 1) return;

        try
        {
            while (!_disposed && Interlocked.Exchange(ref _refreshDirty, 0) == 1)
            {
                RefreshCore();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _refreshRunning, 0);
        }
    }

    private void RefreshCore()
    {
        try
        {
            var activeSessions = new List<AgentSession>();
            var knownProjects = new Dictionary<string, ProjectWorkspace>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in _settings.Current.SavedProjects)
            {
                if (!string.IsNullOrWhiteSpace(p.Path) && Directory.Exists(p.Path))
                {
                    knownProjects[Path.GetFullPath(p.Path)] = new ProjectWorkspace
                    {
                        Id = p.Id,
                        Name = p.Name,
                        Path = Path.GetFullPath(p.Path),
                        DiscoveredFrom = p.DiscoveredFrom,
                        IsPinned = p.IsPinned,
                        IsOpenNow = false,
                        LastUsedAt = p.LastUsedAt
                    };
                }
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ScanKnownProjectCatalog(userProfile, knownProjects);

            // Detect LIVE open projects + open window handles + live PIDs + running process names
            var (openWindows, livePids, runningNames) = ScanLiveEnvironment(userProfile, activeSessions, knownProjects);
            var fgHwnd = Win32Native.GetForegroundWindow();
            var nextAmbient = ResolveAmbientContext(openWindows, runningNames, fgHwnd);

            // Merge live hook and built-in chat sessions with smart calm-tech expiration
            var now = DateTimeOffset.UtcNow;
            foreach (var kv in _hookSessions.ToArray())
            {
                var s = kv.Value;

                if (!string.IsNullOrWhiteSpace(s.ProjectPath) && Directory.Exists(s.ProjectPath))
                    UpsertProject(knownProjects, s.ProjectPath, s.SourceName, s.UpdatedAt, isOpenNow: true);

                // Immediately settle zombie CLI hooks whose PID already exited
                if (s.IsActiveWork && s.ProcessId.HasValue && !livePids.Contains(s.ProcessId.Value))
                {
                    _hookSessions.TryRemove(kv.Key, out _);
                    continue;
                }

                // Settle orphaned PostInvocation ("Analisando") after 45s without follow-up,
                // or any stuck active hook after 4m without heartbeat
                if (s.IsActiveWork && s.Headline == "Analisando" && now - s.UpdatedAt > TimeSpan.FromSeconds(45))
                {
                    _hookSessions.TryRemove(kv.Key, out _);
                    continue;
                }
                if (s.IsActiveWork && now - s.UpdatedAt > TimeSpan.FromMinutes(4))
                {
                    _hookSessions.TryRemove(kv.Key, out _);
                    continue;
                }

                // Auto-clear Done alerts IMMEDIATELY once the user returns focus to that IDE/terminal (or after 5m)
                if (s.State == AgentState.Done)
                {
                    bool isDemo = string.Equals(s.Id, "demo-onboarding-pulse", StringComparison.OrdinalIgnoreCase);
                    bool userReturnedToWindow = !isDemo && IsProviderCurrentlyForeground(s.Provider, s.WindowHandle);
                    if (userReturnedToWindow || now - s.UpdatedAt > TimeSpan.FromMinutes(5))
                    {
                        _hookSessions.TryRemove(kv.Key, out _);
                        continue;
                    }
                }
                else if (!s.IsActiveWork && now - s.UpdatedAt > TimeSpan.FromMinutes(30))
                {
                    _hookSessions.TryRemove(kv.Key, out _);
                    continue;
                }

                if (s.IsActiveWork || s.IsActionableAlert)
                    activeSessions.Add(s);
            }

            foreach (var kv in _chatSessions.ToArray())
            {
                var s = kv.Value;
                if (!string.IsNullOrWhiteSpace(s.ProjectPath) && Directory.Exists(s.ProjectPath))
                    UpsertProject(knownProjects, s.ProjectPath, "Chat", s.UpdatedAt, isOpenNow: s.IsActiveWork);

                if (s.State == AgentState.Done && now - s.UpdatedAt > TimeSpan.FromMinutes(5))
                {
                    _chatSessions.TryRemove(kv.Key, out _);
                    continue;
                }
                if (!s.IsActiveWork && now - s.UpdatedAt > TimeSpan.FromMinutes(30))
                {
                    _chatSessions.TryRemove(kv.Key, out _);
                    continue;
                }

                if (s.IsActiveWork || s.IsActionableAlert)
                    activeSessions.Add(s);
            }

            AttachWindowHandles(activeSessions, openWindows);

            var mergedSessions = activeSessions
                .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.IsFromHook || x.IsFromBuiltInChat).ThenByDescending(x => x.UpdatedAt).First())
                .OrderByDescending(s => s.Priority)
                .ThenByDescending(s => s.UnreadNotification)
                .ThenByDescending(s => s.UpdatedAt)
                .Take(12)
                .ToList();

            var openProjects = knownProjects.Values
                .Where(p => p.IsOpenNow)
                .OrderByDescending(p => p.LastUsedAt)
                .ToList();

            var pinnedClosed = knownProjects.Values
                .Where(p => !p.IsOpenNow && p.IsPinned)
                .OrderByDescending(p => p.LastUsedAt)
                .ToList();

            // Strictly show ONLY currently open projects + explicitly pinned projects (never clutter with closed historical folders)
            var orderedProjects = openProjects
                .Concat(pinnedClosed)
                .Take(16)
                .ToList();

            if (openProjects.Count > 0)
            {
                var currentPath = _settings.Current.ActiveProjectPath;
                bool currentIsOpen = !string.IsNullOrWhiteSpace(currentPath)
                    && openProjects.Any(p => string.Equals(p.Path, currentPath, StringComparison.OrdinalIgnoreCase));

                if (!currentIsOpen && !_userManuallySelectedProject)
                {
                    _settings.Current.ActiveProjectPath = openProjects[0].Path;
                }
            }

            bool changed;
            lock (_sync)
            {
                _snapshotSessions = mergedSessions;
                _snapshotProjects = orderedProjects;
                _ambientContext = nextAmbient;
                if (_selectedIndex >= _snapshotSessions.Count)
                    _selectedIndex = 0;

                var nextFp = ComputeFingerprint(mergedSessions, orderedProjects, _selectedIndex, nextAmbient);
                changed = !string.Equals(nextFp, _lastStateFingerprint, StringComparison.Ordinal);
                _lastStateFingerprint = nextFp;
            }

            // Only notify UI when real state/text/projects actually changed (prevents 2s DOM churn!)
            if (changed)
                StateChanged?.Invoke();
        }
        catch
        {
            // Keep prior snapshot resiliently
        }
    }

    private static string ComputeFingerprint(List<AgentSession> sessions, List<ProjectWorkspace> projects, int selectedIdx, AmbientContext ambient)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(selectedIdx).Append('|')
          .Append((int)ambient.Brand).Append(':')
          .Append(ambient.SourceName).Append('|');
        foreach (var s in sessions)
        {
            bool peeking = s.PeekUntilUtc.HasValue && DateTimeOffset.UtcNow < s.PeekUntilUtc.Value;
            sb.Append(s.Id).Append(':')
              .Append((int)s.Provider).Append(':')
              .Append((int)s.State).Append(':')
              .Append(s.Headline).Append(':')
              .Append(s.Detail).Append(':')
              .Append(s.UnreadNotification ? '1' : '0')
              .Append(peeking ? 'P' : 'C')
              .Append(s.WindowHandle != nint.Zero ? 'W' : '0')
              .Append(';');
        }
        sb.Append("##");
        foreach (var p in projects.Take(6))
        {
            sb.Append(p.Path).Append(':').Append(p.IsOpenNow ? '1' : '0').Append(';');
        }
        return sb.ToString();
    }

    private static void ScanKnownProjectCatalog(string userProfile, Dictionary<string, ProjectWorkspace> projects)
    {
        // Antigravity scratch projects
        var scratchDir = Path.Combine(userProfile, ".gemini", "antigravity", "scratch");
        if (Directory.Exists(scratchDir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(scratchDir).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(12))
                {
                    if (LooksLikeProjectFolder(dir))
                        UpsertProject(projects, dir, "Antigravity", Directory.GetLastWriteTimeUtc(dir), isOpenNow: false);
                }
            }
            catch { }
        }

        // Claude known project folders
        var claudeProjDir = Path.Combine(userProfile, ".claude", "projects");
        if (Directory.Exists(claudeProjDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(claudeProjDir).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(12))
            {
                var decoded = TryDecodeClaudeProjectFolder(Path.GetFileName(dir));
                if (!string.IsNullOrWhiteSpace(decoded) && Directory.Exists(decoded))
                    UpsertProject(projects, decoded, "Claude", Directory.GetLastWriteTimeUtc(dir), isOpenNow: false);
            }
        }

        // Gemini known project folders
        var geminiProjFile = Path.Combine(userProfile, ".gemini", "projects.json");
        if (File.Exists(geminiProjFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(geminiProjFile));
                if (doc.RootElement.TryGetProperty("projects", out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in obj.EnumerateObject())
                    {
                        if (Directory.Exists(prop.Name))
                            UpsertProject(projects, prop.Name, "Gemini", File.GetLastWriteTimeUtc(geminiProjFile), isOpenNow: false);
                    }
                }
            }
            catch { }
        }

        // Common local project roots (Documents, source\repos, Projects, Projetos)
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProfile, "source", "repos"),
            Path.Combine(userProfile, "Projects"),
            Path.Combine(userProfile, "Projetos")
        };

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(20))
                {
                    if (LooksLikeProjectFolder(dir))
                        UpsertProject(projects, dir, "Local", Directory.GetLastWriteTimeUtc(dir), isOpenNow: false);
                }
            }
            catch { }
        }
    }

    private static (List<OpenWindowInfo> Windows, HashSet<int> LivePids, HashSet<string> RunningNames) ScanLiveEnvironment(
        string userProfile,
        List<AgentSession> sessions,
        Dictionary<string, ProjectWorkspace> projects)
    {
        var openWindows = new List<OpenWindowInfo>();
        var pidToName = new Dictionary<int, string>();
        var livePids = new HashSet<int>();
        var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shellAndCliPids = new List<(int Pid, string Name)>();

        var cwdInspectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "claude", "node", "pwsh", "powershell", "cmd", "WindowsTerminal", "Code", "Cursor", "Windsurf", "Antigravity"
        };

        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    livePids.Add(p.Id);
                    pidToName[p.Id] = p.ProcessName;
                    runningNames.Add(p.ProcessName);
                    if (cwdInspectNames.Contains(p.ProcessName))
                        shellAndCliPids.Add((p.Id, p.ProcessName));
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // 1. Live PEB CurrentDirectory from open terminals, shells, CLIs, and IDEs -> marks REAL open projects automatically!
        foreach (var (pid, procName) in shellAndCliPids)
        {
            var cwd = Win32Native.TryGetProcessCurrentDirectory(pid);
            if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd) || IsJunkProjectPath(cwd))
                continue;

            bool isCli = procName.Equals("claude", StringComparison.OrdinalIgnoreCase)
                || procName.Equals("node", StringComparison.OrdinalIgnoreCase);

            if (LooksLikeProjectFolder(cwd) || isCli)
            {
                UpsertProject(projects, cwd, $"Aberto ({procName})", DateTimeOffset.UtcNow, isOpenNow: true);
            }
        }

        // 2. Live open workspaces from running Electron IDEs (VS Code, Cursor, Windsurf, Antigravity storage.json)
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var ideStorageChecks = new (string Proc, string StoragePath, string Label)[]
        {
            ("Code", Path.Combine(appData, "Code", "User", "globalStorage", "storage.json"), "VS Code"),
            ("Cursor", Path.Combine(appData, "Cursor", "User", "globalStorage", "storage.json"), "Cursor"),
            ("Windsurf", Path.Combine(appData, "Windsurf", "User", "globalStorage", "storage.json"), "Windsurf"),
            ("Antigravity", Path.Combine(appData, "Antigravity", "User", "globalStorage", "storage.json"), "Antigravity")
        };

        foreach (var (proc, storagePath, label) in ideStorageChecks)
        {
            if (!runningNames.Contains(proc) || !File.Exists(storagePath)) continue;
            foreach (var folder in ExtractOpenIdeFoldersFromStorage(storagePath))
            {
                if (Directory.Exists(folder) && !IsJunkProjectPath(folder))
                    UpsertProject(projects, folder, $"Aberto ({label})", DateTimeOffset.UtcNow, isOpenNow: true);
            }
        }

        // 3. Live Claude Code CLI sessions (ONLY actively working/waiting sessions enter Ativos; all alive sessions mark project IsOpenNow!)
        var claudeSessDir = Path.Combine(userProfile, ".claude", "sessions");
        if (Directory.Exists(claudeSessDir))
        {
            foreach (var file in Directory.EnumerateFiles(claudeSessDir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(8))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    int pid = root.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out var p) ? p : 0;
                    if (pid <= 0 || !livePids.Contains(pid)) continue;

                    var cwd = root.TryGetProperty("cwd", out var cwdProp) ? cwdProp.GetString() ?? string.Empty : string.Empty;
                    var statusRaw = root.TryGetProperty("status", out var stProp) ? stProp.GetString() ?? "idle" : "idle";
                    var sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() ?? pid.ToString() : pid.ToString();

                    if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd) && !IsJunkProjectPath(cwd))
                        UpsertProject(projects, cwd, "Aberto (Claude)", DateTimeOffset.UtcNow, isOpenNow: true);

                    var state = statusRaw.ToLowerInvariant() switch
                    {
                        "working" or "running" or "busy" => AgentState.Working,
                        "thinking" => AgentState.Thinking,
                        "waiting" or "input" => AgentState.WaitingInput,
                        _ => AgentState.Ready
                    };

                    // Only show in Ativos when Claude is genuinely working or asking for input!
                    if (state is AgentState.Working or AgentState.Thinking or AgentState.WaitingInput)
                    {
                        var projName = !string.IsNullOrWhiteSpace(cwd) && !IsJunkProjectPath(cwd)
                            ? Path.GetFileName(cwd.TrimEnd('\\', '/'))
                            : "Claude Code";

                        sessions.Add(new AgentSession
                        {
                            Id = $"claude-{sessionId}",
                            Provider = ProviderKind.Claude,
                            SourceName = "Claude Code",
                            ProjectName = projName,
                            ProjectPath = cwd,
                            State = state,
                            Headline = DefaultHeadline(state),
                            Detail = projName,
                            ProcessId = pid,
                            IsLiveProcess = true,
                            UnreadNotification = state == AgentState.WaitingInput,
                            UpdatedAt = DateTimeOffset.UtcNow
                        });
                    }
                }
                catch { }
            }
        }

        // 4. EnumWindows — collect window handles for Focar + mark open IDE window titles as IsOpenNow (ZERO passive rows in Ativos!)
        var ideMap = new Dictionary<string, (string Name, ProviderKind Provider)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Code"] = ("VS Code", ProviderKind.Ide),
            ["Cursor"] = ("Cursor", ProviderKind.Ide),
            ["Windsurf"] = ("Windsurf", ProviderKind.Ide),
            ["Antigravity"] = ("Antigravity", ProviderKind.Antigravity),
            ["devenv"] = ("Visual Studio", ProviderKind.Ide),
            ["rider64"] = ("Rider", ProviderKind.Ide),
            ["idea64"] = ("IntelliJ", ProviderKind.Ide),
            ["pycharm64"] = ("PyCharm", ProviderKind.Ide),
            ["webstorm64"] = ("WebStorm", ProviderKind.Ide),
            ["Zed"] = ("Zed", ProviderKind.Ide),
            ["Godot"] = ("Godot", ProviderKind.Ide),
            ["Godot_v4"] = ("Godot", ProviderKind.Ide),
            ["sublime_text"] = ("Sublime", ProviderKind.Ide),
            ["Claude"] = ("Claude", ProviderKind.Claude),
            ["ChatGPT"] = ("ChatGPT", ProviderKind.ChatGpt),
            ["WindowsTerminal"] = ("Terminal", ProviderKind.Ide),
            ["pwsh"] = ("PowerShell", ProviderKind.Ide),
            ["powershell"] = ("PowerShell", ProviderKind.Ide)
        };

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd)) return true;
            var title = Win32Native.GetWindowTitle(hwnd).Trim();
            if (string.IsNullOrWhiteSpace(title) || title.StartsWith("Taskbar Agent", StringComparison.OrdinalIgnoreCase))
                return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pidToName.TryGetValue((int)pid, out var procName)) return true;

            if (ideMap.TryGetValue(procName, out var meta)
                || (procName.StartsWith("Godot", StringComparison.OrdinalIgnoreCase) && (meta = ("Godot", ProviderKind.Ide)).Name is not null))
            {
                var proj = ExtractCleanProjectName(title, meta.Name);
                var effectiveProvider = meta.Provider;
                if (procName is "WindowsTerminal" or "pwsh" or "powershell")
                {
                    if (title.Contains("claude", StringComparison.OrdinalIgnoreCase)) effectiveProvider = ProviderKind.Claude;
                    else if (title.Contains("gemini", StringComparison.OrdinalIgnoreCase)) effectiveProvider = ProviderKind.Gemini;
                    else if (title.Contains("codex", StringComparison.OrdinalIgnoreCase)) effectiveProvider = ProviderKind.Codex;
                }

                openWindows.Add(new OpenWindowInfo(hwnd, (int)pid, procName, effectiveProvider, meta.Name, title, proj));

                // Match extracted IDE project name against known directories so it is marked IsOpenNow!
                if (!proj.Equals(meta.Name, StringComparison.OrdinalIgnoreCase))
                {
                    var match = projects.Values.FirstOrDefault(p => p.Name.Equals(proj, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        match.IsOpenNow = true;
                        match.LastUsedAt = DateTimeOffset.UtcNow;
                    }
                }
            }
            return true;
        }, nint.Zero);

        return (openWindows, livePids, runningNames);
    }

    private AmbientContext ResolveAmbientContext(
        List<OpenWindowInfo> openWindows,
        HashSet<string> runningNames,
        nint fgHwnd)
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Currently focused recognized IDE / AI app window (instant context switching!)
        if (fgHwnd != nint.Zero)
        {
            var fgWin = openWindows.FirstOrDefault(w => w.Handle == fgHwnd);
            if (fgWin is not null)
            {
                bool isPlainTerminal = fgWin.ProcessName is "WindowsTerminal" or "pwsh" or "powershell"
                    && fgWin.Provider == ProviderKind.Ide;
                if (!isPlainTerminal || !openWindows.Any(w => w.ProcessName is not ("WindowsTerminal" or "pwsh" or "powershell")))
                {
                    var fgBrand = ResolveWindowBrand(fgWin);
                    var ctx = new AmbientContext(
                        fgWin.Provider,
                        fgBrand,
                        BrandCatalog.Get(fgBrand).DisplayName,
                        fgWin.ProcessName,
                        fgWin.ExtractedProject,
                        now);
                    _lastFocusedAmbient = ctx;
                    return ctx;
                }
            }
        }

        // 2. Keep sticky last-focused IDE/AI app while its process is still alive (no flicker when alt-tabbing to browser)
        if (_lastFocusedAmbient is not null)
        {
            bool stillAlive = string.IsNullOrWhiteSpace(_lastFocusedAmbient.ProcessName)
                || runningNames.Contains(_lastFocusedAmbient.ProcessName);
            if (stillAlive)
                return _lastFocusedAmbient;
            _lastFocusedAmbient = null;
        }

        // 3. Highest-priority currently running AI IDE / AI agent / code editor on the machine (never falsely claim a closed CLI!)
        var runningPriority = new (string Proc, ProviderKind Provider, BrandKind Brand)[]
        {
            ("Antigravity", ProviderKind.Antigravity, BrandKind.Antigravity),
            ("Cursor", ProviderKind.Ide, BrandKind.Cursor),
            ("Windsurf", ProviderKind.Ide, BrandKind.Windsurf),
            ("claude", ProviderKind.Claude, BrandKind.ClaudeCode),
            ("Claude", ProviderKind.Claude, BrandKind.Claude),
            ("ChatGPT", ProviderKind.ChatGpt, BrandKind.ChatGpt),
            ("Code", ProviderKind.Ide, BrandKind.VsCode),
            ("devenv", ProviderKind.Ide, BrandKind.VisualStudio),
            ("rider64", ProviderKind.Ide, BrandKind.Rider),
            ("idea64", ProviderKind.Ide, BrandKind.IntelliJ),
            ("pycharm64", ProviderKind.Ide, BrandKind.PyCharm),
            ("webstorm64", ProviderKind.Ide, BrandKind.WebStorm),
            ("Godot", ProviderKind.Ide, BrandKind.Godot),
            ("Godot_v4", ProviderKind.Ide, BrandKind.Godot),
            ("Zed", ProviderKind.Ide, BrandKind.Zed),
            ("sublime_text", ProviderKind.Ide, BrandKind.Sublime)
        };

        foreach (var (proc, provider, brand) in runningPriority)
        {
            bool matchProc = runningNames.Contains(proc)
                || (proc == "Godot" && runningNames.Any(n => n.StartsWith("Godot", StringComparison.OrdinalIgnoreCase)));
            if (!matchProc) continue;

            var win = openWindows.FirstOrDefault(w => w.ProcessName.Equals(proc, StringComparison.OrdinalIgnoreCase));
            return new AmbientContext(
                provider,
                brand,
                BrandCatalog.Get(brand).DisplayName,
                proc,
                win?.ExtractedProject,
                now);
        }

        // 4. Open terminal specifically running an AI CLI (claude / gemini / codex)
        var cliTerm = openWindows.FirstOrDefault(w => w.Provider is ProviderKind.Claude or ProviderKind.Gemini or ProviderKind.Codex);
        if (cliTerm is not null)
        {
            var termBrand = BrandCatalog.FromCliProvider(cliTerm.Provider);
            return new AmbientContext(
                cliTerm.Provider,
                termBrand,
                BrandCatalog.Get(termBrand).DisplayName,
                cliTerm.ProcessName,
                cliTerm.ExtractedProject,
                now);
        }

        // 4b. Fallback to recent hook provider ONLY if no recognized IDE/CLI is running
        if (_lastHookAmbient is not null && now - _lastHookAmbient.UpdatedAt < TimeSpan.FromMinutes(10))
            return _lastHookAmbient;

        // 5. Neutral Taskbar Agent fallback when NO IDE or AI tool is open (never impersonate Claude)
        return new AmbientContext(ProviderKind.Ide, BrandKind.GenericIde, "Taskbar Agent", null, null, now);
    }

    private static BrandKind ResolveWindowBrand(OpenWindowInfo win)
    {
        if (win.ProcessName is "WindowsTerminal" or "pwsh" or "powershell")
        {
            if (win.Provider is ProviderKind.Claude or ProviderKind.Gemini or ProviderKind.Codex)
                return BrandCatalog.FromCliProvider(win.Provider);
            return BrandKind.Terminal;
        }
        return BrandCatalog.Resolve(win.Provider, win.AppName, preferCliVariant: false);
    }

    private static void AttachWindowHandles(List<AgentSession> sessions, List<OpenWindowInfo> windows)
    {
        foreach (var s in sessions)
        {
            if (s.WindowHandle != nint.Zero && Win32Native.IsWindowVisible(s.WindowHandle))
                continue;

            OpenWindowInfo? best = null;
            int bestScore = 0;

            foreach (var w in windows)
            {
                int score = 0;
                if (s.ProcessId.HasValue && w.ProcessId == s.ProcessId.Value)
                    score += 100;

                if (w.Provider == s.Provider)
                    score += 50;

                if (!string.IsNullOrWhiteSpace(s.ProjectName) &&
                    (w.ExtractedProject.Equals(s.ProjectName, StringComparison.OrdinalIgnoreCase)
                     || w.Title.Contains(s.ProjectName, StringComparison.OrdinalIgnoreCase)))
                {
                    score += 40;
                }

                // Claude/Gemini/Codex CLIs often live inside WindowsTerminal or VS Code
                if (s.Provider is ProviderKind.Claude or ProviderKind.Gemini or ProviderKind.Codex
                    && w.ProcessName is "WindowsTerminal" or "Code" or "Cursor" or "pwsh" or "powershell")
                {
                    score += 20;
                }

                if (score > bestScore && score >= 40)
                {
                    bestScore = score;
                    best = w;
                }
            }

            if (best is not null)
                s.WindowHandle = best.Handle;
        }
    }

    private static IEnumerable<string> ExtractOpenIdeFoldersFromStorage(string storageJsonPath)
    {
        var results = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(storageJsonPath));
            if (!doc.RootElement.TryGetProperty("windowsState", out var ws) || ws.ValueKind != JsonValueKind.Object)
                return results;

            void TryAddWindowObj(JsonElement winObj)
            {
                if (winObj.ValueKind != JsonValueKind.Object) return;
                if (winObj.TryGetProperty("folder", out var fProp) && fProp.ValueKind == JsonValueKind.String)
                {
                    var converted = FileUriToLocalPath(fProp.GetString());
                    if (!string.IsNullOrWhiteSpace(converted))
                        results.Add(converted);
                }
            }

            if (ws.TryGetProperty("lastActiveWindow", out var lastWin))
                TryAddWindowObj(lastWin);

            if (ws.TryGetProperty("openedWindows", out var opened) && opened.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in opened.EnumerateArray())
                    TryAddWindowObj(w);
            }
        }
        catch { }

        return results.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string? FileUriToLocalPath(string? uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText)) return null;
        try
        {
            if (uriText.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = new Uri(uriText);
                var local = Uri.UnescapeDataString(uri.LocalPath);
                // Normalize drive letter capitalization (c:\ -> C:\)
                if (local.Length >= 2 && local[1] == ':')
                    local = char.ToUpperInvariant(local[0]) + local[1..];
                return local;
            }
            return uriText;
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeProjectFolder(string dir)
    {
        try
        {
            if (Directory.Exists(Path.Combine(dir, ".git"))) return true;
            if (File.Exists(Path.Combine(dir, "package.json"))) return true;
            if (File.Exists(Path.Combine(dir, "pyproject.toml"))) return true;
            if (File.Exists(Path.Combine(dir, "Cargo.toml"))) return true;
            if (File.Exists(Path.Combine(dir, "project.godot"))) return true;
            if (Directory.EnumerateFiles(dir, "*.sln").Any()) return true;
            if (Directory.EnumerateFiles(dir, "*.csproj").Any()) return true;
        }
        catch { }
        return false;
    }

    private static string ExtractCleanProjectName(string title, string appName)
    {
        if (string.IsNullOrWhiteSpace(title)) return appName;

        var parts = Regex.Split(title, @"\s+[-—–]\s+")
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        if (parts.Count >= 2)
        {
            if (parts[^1].Contains(appName, StringComparison.OrdinalIgnoreCase)
                || parts[^1].Contains("Visual Studio", StringComparison.OrdinalIgnoreCase)
                || parts[^1].Contains("Code", StringComparison.OrdinalIgnoreCase))
            {
                parts.RemoveAt(parts.Count - 1);
            }

            if (parts.Count > 0)
            {
                var candidate = parts[^1];
                if (candidate.Length <= 32 && !candidate.Contains("...", StringComparison.Ordinal))
                    return candidate;
            }
        }

        return appName;
    }

    private static bool IsJunkProjectPath(string path)
    {
        try
        {
            var norm = Path.GetFullPath(path).TrimEnd('\\', '/');
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd('\\', '/');
            var temp = Path.GetTempPath().TrimEnd('\\', '/');
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\', '/');

            if (norm.Length <= 3) return true; // Drive root like C:
            if (norm.Equals(userProfile, StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.Equals(docs, StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.Contains(@"\.gemini\antigravity\builtin\", StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase)) return true;
            if (norm.EndsWith(@"\Temp", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static string? TryDecodeClaudeProjectFolder(string encoded)
    {
        if (encoded.Length < 4 || encoded[1] != '-' || encoded[2] != '-') return null;
        var drive = $"{char.ToUpperInvariant(encoded[0])}:\\";
        var rest = encoded[3..];
        var candidate = Path.Combine(drive, rest.Replace('-', Path.DirectorySeparatorChar));
        if (Directory.Exists(candidate)) return candidate;

        var segments = rest.Split('-');
        string current = drive;
        for (int i = 0; i < segments.Length; i++)
        {
            var direct = Path.Combine(current, segments[i]);
            if (Directory.Exists(direct))
            {
                current = direct;
                continue;
            }

            bool matched = false;
            for (int len = 2; len <= Math.Min(4, segments.Length - i); len++)
            {
                var joinedHyphen = Path.Combine(current, string.Join("-", segments.Skip(i).Take(len)));
                if (Directory.Exists(joinedHyphen))
                {
                    current = joinedHyphen;
                    i += len - 1;
                    matched = true;
                    break;
                }
                var joinedSpace = Path.Combine(current, string.Join(" ", segments.Skip(i).Take(len)));
                if (Directory.Exists(joinedSpace))
                {
                    current = joinedSpace;
                    i += len - 1;
                    matched = true;
                    break;
                }
            }
            if (!matched) return null;
        }
        return Directory.Exists(current) ? current : null;
    }

    private static void UpsertProject(
        Dictionary<string, ProjectWorkspace> map,
        string path,
        string source,
        DateTimeOffset lastUsed,
        bool isOpenNow)
    {
        var full = Path.GetFullPath(path);
        if (IsJunkProjectPath(full)) return;

        var name = Path.GetFileName(full.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = full;

        if (map.TryGetValue(full, out var existing))
        {
            if (isOpenNow) existing.IsOpenNow = true;
            if (lastUsed > existing.LastUsedAt) existing.LastUsedAt = lastUsed;
        }
        else
        {
            map[full] = new ProjectWorkspace
            {
                Name = name,
                Path = full,
                DiscoveredFrom = source,
                IsOpenNow = isOpenNow,
                LastUsedAt = lastUsed
            };
        }
    }

    private AgentSession CreateIdleDefaultSession()
    {
        var openProj = _snapshotProjects.FirstOrDefault(p => p.IsOpenNow);
        var activeProj = openProj
            ?? _snapshotProjects.FirstOrDefault(p =>
                string.Equals(p.Path, _settings.Current.ActiveProjectPath, StringComparison.OrdinalIgnoreCase))
            ?? _snapshotProjects.FirstOrDefault();

        var ambient = _ambientContext;
        return new AgentSession
        {
            Id = "default-ready",
            Provider = ambient.Provider,
            Brand = ambient.Brand,
            SourceName = ambient.SourceName,
            ProjectName = activeProj?.Name ?? ambient.ProjectHint ?? string.Empty,
            ProjectPath = activeProj?.Path ?? string.Empty,
            State = AgentState.Ready,
            Headline = "Pronto",
            Detail = openProj is not null ? openProj.Name : "Sem avisos"
        };
    }

    private bool IsProviderCurrentlyForeground(ProviderKind provider, nint knownWindowHandle)
    {
        if (ForegroundCheckerOverride is not null)
            return ForegroundCheckerOverride(provider, knownWindowHandle);

        try
        {
            var fg = Win32Native.GetForegroundWindow();
            if (fg == nint.Zero) return false;
            if (knownWindowHandle != nint.Zero && fg == knownWindowHandle) return true;

            Win32Native.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return false;

            string procName;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                return false;
            }

            if (provider == ProviderKind.Antigravity)
                return procName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase);

            if (provider == ProviderKind.ChatGpt)
                return procName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase);

            if (provider == ProviderKind.Claude)
            {
                if (procName.Equals("Claude", StringComparison.OrdinalIgnoreCase)) return true;
                if (procName is "WindowsTerminal" or "pwsh" or "powershell")
                    return Win32Native.GetWindowTitle(fg).Contains("claude", StringComparison.OrdinalIgnoreCase);
            }

            if (provider == ProviderKind.Gemini && procName is "WindowsTerminal" or "pwsh" or "powershell")
                return Win32Native.GetWindowTitle(fg).Contains("gemini", StringComparison.OrdinalIgnoreCase);

            if (provider == ProviderKind.Codex && procName is "WindowsTerminal" or "pwsh" or "powershell")
                return Win32Native.GetWindowTitle(fg).Contains("codex", StringComparison.OrdinalIgnoreCase);
        }
        catch { }

        return false;
    }

    private static string FormatCompactDuration(TimeSpan elapsed)
        => elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:D2}s"
            : $"{Math.Max(1, (int)elapsed.TotalSeconds)}s";

    private static ProviderKind ParseProvider(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "claude" or "anthropic" => ProviderKind.Claude,
        "antigravity" or "agy" => ProviderKind.Antigravity,
        "gemini" or "google" => ProviderKind.Gemini,
        "chatgpt" or "openai" => ProviderKind.ChatGpt,
        "codex" => ProviderKind.Codex,
        "ide" or "vscode" or "cursor" or "windsurf" or "terminal" => ProviderKind.Ide,
        _ => ProviderKind.Claude
    };

    private static AgentState ParseState(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "thinking" => AgentState.Thinking,
        "working" or "busy" or "running" or "editing" => AgentState.Working,
        "runningtool" or "tool" => AgentState.RunningTool,
        "waitinginput" or "waiting" or "permission" or "approval" or "input" => AgentState.WaitingInput,
        "done" or "complete" or "completed" => AgentState.Done,
        "error" or "failed" => AgentState.Error,
        "idle" => AgentState.Idle,
        _ => AgentState.Ready
    };

    private static string DefaultSourceName(ProviderKind p) => p switch
    {
        ProviderKind.Claude => "Claude Code",
        ProviderKind.Antigravity => "Antigravity",
        ProviderKind.Gemini => "Gemini CLI",
        ProviderKind.ChatGpt => "ChatGPT",
        ProviderKind.Codex => "Codex CLI",
        ProviderKind.Ide => "IDE",
        _ => "Agente"
    };

    private static string DefaultHeadline(AgentState s) => s switch
    {
        AgentState.Thinking => "Pensando",
        AgentState.Working => "Trabalhando",
        AgentState.RunningTool => "Executando",
        AgentState.WaitingInput => "Aprovação!",
        AgentState.Done => "Concluído",
        AgentState.Error => "Erro",
        _ => "Pronto"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer?.Dispose();
    }
}
