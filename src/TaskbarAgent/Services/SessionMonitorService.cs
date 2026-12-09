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
    private readonly SettingsService _settings;
    private readonly ConcurrentDictionary<string, AgentSession> _hookSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AgentSession> _chatSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    private List<AgentSession> _snapshotSessions = [];
    private List<ProjectWorkspace> _snapshotProjects = [];
    private System.Threading.Timer? _pollTimer;
    private int _selectedIndex;
    private bool _disposed;

    public event Action? StateChanged;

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

    public void IngestHookEvent(HookEventPayload payload)
    {
        var provider = ParseProvider(payload.Provider);
        var state = ParseState(payload.State);
        var id = string.IsNullOrWhiteSpace(payload.SessionId)
            ? $"hook-{provider.ToString().ToLowerInvariant()}"
            : payload.SessionId!;

        var projectName = !string.IsNullOrWhiteSpace(payload.Project)
            ? payload.Project!
            : (!string.IsNullOrWhiteSpace(payload.Cwd) ? Path.GetFileName(payload.Cwd.TrimEnd('\\', '/')) : DefaultSourceName(provider));

        _hookSessions.TryGetValue(id, out var prior);
        bool wasActive = prior is not null && prior.IsActiveWork;
        bool isActive = state is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
        var startedAt = (wasActive && isActive && prior is not null)
            ? prior.StartedWorkingAt
            : (prior is not null && !isActive ? prior.StartedWorkingAt : DateTimeOffset.UtcNow);

        var session = new AgentSession
        {
            Id = id,
            Provider = provider,
            SourceName = string.IsNullOrWhiteSpace(payload.Source) ? DefaultSourceName(provider) : payload.Source!,
            ProjectName = string.IsNullOrWhiteSpace(projectName) ? DefaultSourceName(provider) : projectName,
            ProjectPath = payload.Cwd ?? prior?.ProjectPath ?? string.Empty,
            State = state,
            Headline = string.IsNullOrWhiteSpace(payload.Headline) ? DefaultHeadline(state) : payload.Headline!,
            Detail = string.IsNullOrWhiteSpace(payload.Message) ? projectName : payload.Message!,
            ActiveTool = payload.Tool ?? string.Empty,
            ProcessId = payload.Pid ?? prior?.ProcessId,
            WindowHandle = prior?.WindowHandle ?? nint.Zero,
            StartedWorkingAt = startedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
            IsLiveProcess = true,
            IsFromHook = true
        };

        _hookSessions[id] = session;

        if (prior is not null || state is AgentState.WaitingInput or AgentState.Error)
        {
            var prevState = prior?.State ?? AgentState.Ready;
            var elapsed = DateTimeOffset.UtcNow - (prior?.StartedWorkingAt ?? DateTimeOffset.UtcNow);
            SoundService.NotifyTransition(prevState, state, elapsed, _settings.Current.EnableSubtleSounds);
        }

        if (state is AgentState.WaitingInput or AgentState.Working or AgentState.Thinking or AgentState.RunningTool or AgentState.Done or AgentState.Error)
        {
            lock (_sync) _selectedIndex = 0;
        }

        RefreshNow();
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
        var startedAt = (wasActive && isActive && prior is not null)
            ? prior.StartedWorkingAt
            : (prior is not null && !isActive ? prior.StartedWorkingAt : DateTimeOffset.UtcNow);

        _chatSessions[id] = new AgentSession
        {
            Id = id,
            Provider = provider,
            SourceName = DefaultSourceName(provider),
            ProjectName = string.IsNullOrWhiteSpace(projectName) ? DefaultSourceName(provider) : projectName,
            ProjectPath = projectPath,
            State = state,
            Headline = headline,
            Detail = detail,
            StartedWorkingAt = startedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
            IsLiveProcess = isActive,
            IsFromBuiltInChat = true
        };

        var prevState = prior?.State ?? AgentState.Ready;
        SoundService.NotifyTransition(prevState, state, DateTimeOffset.UtcNow - startedAt, _settings.Current.EnableSubtleSounds);

        lock (_sync) _selectedIndex = 0;
        RefreshNow();
    }

    public void AddOrPinProject(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var norm = Path.GetFullPath(folderPath);
        var name = Path.GetFileName(norm.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = norm;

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

        RefreshNow();
    }

    public void SetActiveProject(string folderPath)
    {
        _settings.Update(s => s.ActiveProjectPath = folderPath);
        StateChanged?.Invoke();
    }

    public void RefreshNow()
    {
        if (_disposed) return;

        try
        {
            var activeSessions = new List<AgentSession>();
            var discoveredProjects = new Dictionary<string, ProjectWorkspace>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in _settings.Current.SavedProjects)
            {
                if (!string.IsNullOrWhiteSpace(p.Path) && Directory.Exists(p.Path))
                    discoveredProjects[p.Path] = p;
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ScanProjectsOnly(userProfile, discoveredProjects);
            ScanLiveProcessesAndWindows(userProfile, activeSessions, discoveredProjects);

            // Merge live hook and built-in chat sessions (expire stale inactive ones quickly)
            var now = DateTimeOffset.UtcNow;
            foreach (var kv in _hookSessions)
            {
                var s = kv.Value;
                if (s.State == AgentState.Done && now - s.UpdatedAt > TimeSpan.FromSeconds(8))
                {
                    s.State = AgentState.Ready;
                    s.Headline = "Pronto";
                    s.Detail = s.ProjectName;
                }
                if (now - s.UpdatedAt < TimeSpan.FromMinutes(10))
                    activeSessions.Add(s);
            }

            foreach (var kv in _chatSessions)
            {
                var s = kv.Value;
                if (s.State == AgentState.Done && now - s.UpdatedAt > TimeSpan.FromSeconds(8))
                {
                    s.State = AgentState.Ready;
                    s.Headline = "Pronto";
                    s.Detail = s.ProjectName;
                }
                if (s.IsLiveProcess || now - s.UpdatedAt < TimeSpan.FromMinutes(5))
                    activeSessions.Add(s);
            }

            var merged = MergeAndDeduplicateSessions(activeSessions);

            var orderedProjects = discoveredProjects.Values
                .OrderByDescending(p => p.IsPinned)
                .ThenByDescending(p => string.Equals(p.Path, _settings.Current.ActiveProjectPath, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.LastUsedAt)
                .Take(20)
                .ToList();

            lock (_sync)
            {
                _snapshotSessions = merged;
                _snapshotProjects = orderedProjects;
                if (_selectedIndex >= _snapshotSessions.Count)
                    _selectedIndex = 0;
            }

            StateChanged?.Invoke();
        }
        catch
        {
            // Keep prior snapshot resiliently
        }
    }

    private static void ScanProjectsOnly(string userProfile, Dictionary<string, ProjectWorkspace> projects)
    {
        // Claude known project folders
        var claudeProjDir = Path.Combine(userProfile, ".claude", "projects");
        if (Directory.Exists(claudeProjDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(claudeProjDir).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(12))
            {
                var decoded = TryDecodeClaudeProjectFolder(Path.GetFileName(dir));
                if (!string.IsNullOrWhiteSpace(decoded) && Directory.Exists(decoded))
                    UpsertProject(projects, decoded, "Claude", Directory.GetLastWriteTimeUtc(dir));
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
                            UpsertProject(projects, prop.Name, "Gemini", File.GetLastWriteTimeUtc(geminiProjFile));
                    }
                }
            }
            catch { }
        }

        // Real coding project folders inside Documents
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (Directory.Exists(docs))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(docs).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(20))
                {
                    if (LooksLikeProjectFolder(dir))
                        UpsertProject(projects, dir, "Local", Directory.GetLastWriteTimeUtc(dir));
                }
            }
            catch { }
        }
    }

    private static void ScanLiveProcessesAndWindows(
        string userProfile,
        List<AgentSession> sessions,
        Dictionary<string, ProjectWorkspace> projects)
    {
        var pidToName = new Dictionary<int, string>();
        var livePids = new HashSet<int>();
        var nodePids = new List<int>();
        var processOnlySeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    livePids.Add(p.Id);
                    pidToName[p.Id] = p.ProcessName;
                    if (p.ProcessName.Equals("node", StringComparison.OrdinalIgnoreCase))
                        nodePids.Add(p.Id);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // 1. Live Claude Code CLI sessions (only alive PIDs!)
        var claudePidsAccounted = new HashSet<int>();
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

                    claudePidsAccounted.Add(pid);
                    var cwd = root.TryGetProperty("cwd", out var cwdProp) ? cwdProp.GetString() ?? string.Empty : string.Empty;
                    var statusRaw = root.TryGetProperty("status", out var stProp) ? stProp.GetString() ?? "idle" : "idle";
                    var sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() ?? pid.ToString() : pid.ToString();

                    if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
                        UpsertProject(projects, cwd, "Claude", DateTimeOffset.UtcNow);

                    var projName = !string.IsNullOrWhiteSpace(cwd) && !IsJunkProjectPath(cwd)
                        ? Path.GetFileName(cwd.TrimEnd('\\', '/'))
                        : "Claude Code";

                    var state = statusRaw.ToLowerInvariant() switch
                    {
                        "working" or "running" or "busy" => AgentState.Working,
                        "thinking" => AgentState.Thinking,
                        "waiting" or "input" => AgentState.WaitingInput,
                        _ => AgentState.Ready
                    };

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
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
                catch { }
            }
        }

        // 2. Live node.exe CLIs (Gemini CLI, Codex CLI, Claude CLI running via Node)
        foreach (var pid in nodePids)
        {
            var cmd = Win32Native.TryGetProcessCommandLine(pid);
            if (string.IsNullOrWhiteSpace(cmd)) continue;

            if (cmd.Contains("@google/gemini-cli", StringComparison.OrdinalIgnoreCase)
                || cmd.Contains("\\gemini-cli\\", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(cmd, @"[\\/ ]gemini(\.js|\.mjs|\.cmd)?(\s|$|"")", RegexOptions.IgnoreCase))
            {
                sessions.Add(new AgentSession
                {
                    Id = $"cli-gemini-{pid}",
                    Provider = ProviderKind.Gemini,
                    SourceName = "Gemini CLI",
                    ProjectName = "Gemini CLI",
                    State = AgentState.Ready,
                    Headline = "Ativo",
                    Detail = "Terminal",
                    ProcessId = pid,
                    IsLiveProcess = true,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
            else if (cmd.Contains("@openai/codex", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(cmd, @"[\\/ ]codex(\.js|\.mjs|\.cmd)?(\s|$|"")", RegexOptions.IgnoreCase))
            {
                sessions.Add(new AgentSession
                {
                    Id = $"cli-codex-{pid}",
                    Provider = ProviderKind.Codex,
                    SourceName = "Codex CLI",
                    ProjectName = "Codex CLI",
                    State = AgentState.Ready,
                    Headline = "Ativo",
                    Detail = "Terminal",
                    ProcessId = pid,
                    IsLiveProcess = true,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
        }

        // 3. Direct claude.exe processes not yet accounted for
        foreach (var kv in pidToName.Where(x => x.Value.Equals("claude", StringComparison.OrdinalIgnoreCase)))
        {
            if (claudePidsAccounted.Contains(kv.Key)) continue;
            sessions.Add(new AgentSession
            {
                Id = $"cli-claude-{kv.Key}",
                Provider = ProviderKind.Claude,
                SourceName = "Claude Code",
                ProjectName = "Claude Code",
                State = AgentState.Ready,
                Headline = "Ativo",
                Detail = "Terminal",
                ProcessId = kv.Key,
                IsLiveProcess = true,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        // 4. Live visible windows via EnumWindows (catches ALL open IDEs, multi-window editors, AI desktop apps, AI browser tabs & CLI terminals!)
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
            ["ChatGPT"] = ("ChatGPT", ProviderKind.ChatGpt)
        };

        var browserNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "brave", "chrome", "msedge", "firefox", "opera", "vivaldi", "arc" };
        var terminalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "WindowsTerminal", "pwsh", "powershell", "cmd", "alacritty", "wezterm-gui" };

        bool antigravityBusy = IsAntigravityActivelyWriting(userProfile);

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd)) return true;
            var title = Win32Native.GetWindowTitle(hwnd).Trim();
            if (string.IsNullOrWhiteSpace(title)) return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pidToName.TryGetValue((int)pid, out var procName)) return true;

            // Open IDE or AI Desktop App window
            if (ideMap.TryGetValue(procName, out var meta)
                || (procName.StartsWith("Godot", StringComparison.OrdinalIgnoreCase) && (meta = ("Godot", ProviderKind.Ide)).Name is not null))
            {
                processOnlySeen.Add(procName);
                var proj = ExtractCleanProjectName(title, meta.Name);
                bool isAg = procName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase);
                var st = isAg && antigravityBusy ? AgentState.Working : AgentState.Ready;

                sessions.Add(new AgentSession
                {
                    Id = $"win-{procName.ToLowerInvariant()}-{hwnd.ToInt64():X}",
                    Provider = meta.Provider,
                    SourceName = meta.Name,
                    ProjectName = proj,
                    State = st,
                    Headline = isAg && antigravityBusy ? "Trabalhando" : meta.Name,
                    Detail = proj.Equals(meta.Name, StringComparison.OrdinalIgnoreCase) ? "Aberto" : proj,
                    ProcessId = (int)pid,
                    WindowHandle = hwnd,
                    IsLiveProcess = true,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                return true;
            }

            // Open AI web app in an active browser window (ChatGPT / Claude / Gemini)
            if (browserNames.Contains(procName))
            {
                if (title.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase))
                {
                    sessions.Add(new AgentSession
                    {
                        Id = $"web-chatgpt-{hwnd.ToInt64():X}",
                        Provider = ProviderKind.ChatGpt,
                        SourceName = "ChatGPT",
                        ProjectName = "Navegador",
                        State = AgentState.Ready,
                        Headline = "ChatGPT",
                        Detail = "Aberto no navegador",
                        ProcessId = (int)pid,
                        WindowHandle = hwnd,
                        IsLiveProcess = true,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
                else if (Regex.IsMatch(title, @"\bClaude\b", RegexOptions.IgnoreCase))
                {
                    sessions.Add(new AgentSession
                    {
                        Id = $"web-claude-{hwnd.ToInt64():X}",
                        Provider = ProviderKind.Claude,
                        SourceName = "Claude",
                        ProjectName = "Navegador",
                        State = AgentState.Ready,
                        Headline = "Claude",
                        Detail = "Aberto no navegador",
                        ProcessId = (int)pid,
                        WindowHandle = hwnd,
                        IsLiveProcess = true,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
                else if (Regex.IsMatch(title, @"\bGemini\b", RegexOptions.IgnoreCase))
                {
                    sessions.Add(new AgentSession
                    {
                        Id = $"web-gemini-{hwnd.ToInt64():X}",
                        Provider = ProviderKind.Gemini,
                        SourceName = "Gemini",
                        ProjectName = "Navegador",
                        State = AgentState.Ready,
                        Headline = "Gemini",
                        Detail = "Aberto no navegador",
                        ProcessId = (int)pid,
                        WindowHandle = hwnd,
                        IsLiveProcess = true,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
                return true;
            }

            // Open Terminal window explicitly running Claude / Gemini / Codex
            if (terminalNames.Contains(procName))
            {
                ProviderKind? termProv = title.Contains("claude", StringComparison.OrdinalIgnoreCase) ? ProviderKind.Claude
                    : title.Contains("gemini", StringComparison.OrdinalIgnoreCase) ? ProviderKind.Gemini
                    : title.Contains("codex", StringComparison.OrdinalIgnoreCase) ? ProviderKind.Codex
                    : null;

                if (termProv.HasValue)
                {
                    var label = DefaultSourceName(termProv.Value);
                    sessions.Add(new AgentSession
                    {
                        Id = $"term-{termProv.Value.ToString().ToLowerInvariant()}-{hwnd.ToInt64():X}",
                        Provider = termProv.Value,
                        SourceName = label,
                        ProjectName = "Terminal",
                        State = AgentState.Ready,
                        Headline = label,
                        Detail = "Terminal aberto",
                        ProcessId = (int)pid,
                        WindowHandle = hwnd,
                        IsLiveProcess = true,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
            }

            return true;
        }, nint.Zero);

        // 5. Fallback for running IDE processes when EnumWindows has no visible window (e.g. minimized/other desktop)
        foreach (var kv in pidToName)
        {
            if (!ideMap.TryGetValue(kv.Value, out var meta)) continue;
            if (processOnlySeen.Contains(kv.Value)) continue;
            processOnlySeen.Add(kv.Value);

            bool isAg = kv.Value.Equals("Antigravity", StringComparison.OrdinalIgnoreCase);
            var st = isAg && antigravityBusy ? AgentState.Working : AgentState.Ready;

            sessions.Add(new AgentSession
            {
                Id = $"proc-{kv.Value.ToLowerInvariant()}",
                Provider = meta.Provider,
                SourceName = meta.Name,
                ProjectName = meta.Name,
                State = st,
                Headline = isAg && antigravityBusy ? "Trabalhando" : meta.Name,
                Detail = isAg && antigravityBusy ? "Antigravity" : "Aberto",
                ProcessId = kv.Key,
                IsLiveProcess = true,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private static bool IsAntigravityActivelyWriting(string userProfile)
    {
        try
        {
            var brainDir = Path.Combine(userProfile, ".gemini", "antigravity", "brain");
            if (!Directory.Exists(brainDir)) return false;

            var latest = Directory.EnumerateDirectories(brainDir)
                .Where(d => !Path.GetFileName(d).Equals("tempmediaStorage", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (latest is null) return false;

            var logFile = Path.Combine(latest, ".system_generated", "logs", "transcript.jsonl");
            var ts = File.Exists(logFile) ? File.GetLastWriteTimeUtc(logFile) : Directory.GetLastWriteTimeUtc(latest);
            return DateTime.UtcNow - ts < TimeSpan.FromSeconds(10);
        }
        catch
        {
            return false;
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
                if (candidate.Length <= 24 && !candidate.Contains("...", StringComparison.Ordinal))
                    return candidate;
            }
        }

        return appName;
    }

    private static bool IsJunkProjectPath(string path)
    {
        var norm = Path.GetFullPath(path).TrimEnd('\\', '/');
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd('\\', '/');
        var temp = Path.GetTempPath().TrimEnd('\\', '/');

        if (norm.Equals(userProfile, StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.Equals(docs, StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.EndsWith(@"\Temp", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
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

    private static void UpsertProject(Dictionary<string, ProjectWorkspace> map, string path, string source, DateTimeOffset lastUsed)
    {
        var full = Path.GetFullPath(path);
        if (IsJunkProjectPath(full)) return;

        var name = Path.GetFileName(full.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = full;

        if (map.TryGetValue(full, out var existing))
        {
            if (lastUsed > existing.LastUsedAt) existing.LastUsedAt = lastUsed;
        }
        else
        {
            map[full] = new ProjectWorkspace
            {
                Name = name,
                Path = full,
                DiscoveredFrom = source,
                LastUsedAt = lastUsed
            };
        }
    }

    private AgentSession CreateIdleDefaultSession()
    {
        var activeProj = _snapshotProjects.FirstOrDefault(p =>
            string.Equals(p.Path, _settings.Current.ActiveProjectPath, StringComparison.OrdinalIgnoreCase))
            ?? _snapshotProjects.FirstOrDefault();

        return new AgentSession
        {
            Id = "default-ready",
            Provider = _settings.Current.DefaultChatProvider,
            SourceName = DefaultSourceName(_settings.Current.DefaultChatProvider),
            ProjectName = activeProj?.Name ?? string.Empty,
            ProjectPath = activeProj?.Path ?? string.Empty,
            State = AgentState.Ready,
            Headline = "Pronto",
            Detail = activeProj?.Name ?? "Sem atividade"
        };
    }

    private static List<AgentSession> MergeAndDeduplicateSessions(List<AgentSession> rawSessions)
    {
        var dedupById = rawSessions
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.IsFromHook || x.IsFromBuiltInChat).ThenByDescending(x => x.UpdatedAt).First())
            .ToList();

        var richSessions = dedupById.Where(s => s.IsFromHook || s.IsFromBuiltInChat).ToList();
        var passiveSessions = dedupById.Where(s => !s.IsFromHook && !s.IsFromBuiltInChat).ToList();
        var absorbedPassiveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Attach live window handles onto hook/CLI sessions and suppress redundant passive duplicates
        foreach (var rich in richSessions)
        {
            AgentSession? bestMatch = null;
            int bestScore = 0;

            foreach (var p in passiveSessions)
            {
                if (absorbedPassiveIds.Contains(p.Id)) continue;

                int score = 0;
                if (rich.ProcessId.HasValue && p.ProcessId.HasValue && rich.ProcessId.Value == p.ProcessId.Value)
                    score += 100;

                bool sameProvider = rich.Provider == p.Provider;
                if (sameProvider)
                    score += 45;

                // Generic process fallback or untitled app window of the same provider should always merge
                bool isGenericSameProvider = sameProvider
                    && (p.Id.StartsWith("proc-", StringComparison.OrdinalIgnoreCase)
                        || p.ProjectName.Equals(p.SourceName, StringComparison.OrdinalIgnoreCase));
                if (isGenericSameProvider)
                    score += 20;

                bool sameProject = !string.IsNullOrWhiteSpace(rich.ProjectName)
                    && !string.IsNullOrWhiteSpace(p.ProjectName)
                    && (p.ProjectName.Equals(rich.ProjectName, StringComparison.OrdinalIgnoreCase)
                        || p.Detail.Contains(rich.ProjectName, StringComparison.OrdinalIgnoreCase));
                if (sameProject)
                    score += 35;

                // Match CLI hooks (Claude/Gemini/Codex) to open terminal or IDE windows in the same project
                if (!sameProvider && p.WindowHandle != nint.Zero && sameProject && rich.Provider is ProviderKind.Claude or ProviderKind.Gemini or ProviderKind.Codex)
                    score += 25;

                if (p.WindowHandle != nint.Zero)
                    score += 15;

                if (score > bestScore && score >= 55)
                {
                    bestScore = score;
                    bestMatch = p;
                }
            }

            if (bestMatch is not null)
            {
                if (rich.WindowHandle == nint.Zero && bestMatch.WindowHandle != nint.Zero)
                    rich.WindowHandle = bestMatch.WindowHandle;

                // Absorb duplicate passive window/process entry if it represents the same agent provider
                if (bestMatch.Provider == rich.Provider || bestMatch.Id.StartsWith("cli-", StringComparison.OrdinalIgnoreCase) || bestMatch.Id.StartsWith("term-", StringComparison.OrdinalIgnoreCase))
                    absorbedPassiveIds.Add(bestMatch.Id);
            }
        }

        // Also absorb process-only fallback when a real window session exists for the same provider
        var result = richSessions
            .Concat(passiveSessions.Where(p => !absorbedPassiveIds.Contains(p.Id)))
            .OrderByDescending(s => s.Priority)
            .ThenByDescending(s => s.IsFromHook || s.IsFromBuiltInChat)
            .ThenByDescending(s => s.IsLiveProcess)
            .ThenByDescending(s => s.UpdatedAt)
            .Take(12)
            .ToList();

        return result;
    }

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
        AgentState.WaitingInput => "Aguardando",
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
