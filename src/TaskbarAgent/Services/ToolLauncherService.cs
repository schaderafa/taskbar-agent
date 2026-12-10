using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using TaskbarAgent.Models;
using TaskbarAgent.Native;

namespace TaskbarAgent.Services;

public sealed class ToolLauncherService
{
    private List<DetectedTool> _cachedTools = [];
    private DateTimeOffset _lastScan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRunningScan = DateTimeOffset.MinValue;

    public IReadOnlyList<DetectedTool> GetTools(bool forceRefresh = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _cachedTools.Count > 0 && now - _lastScan < TimeSpan.FromSeconds(10))
        {
            if (now - _lastRunningScan >= TimeSpan.FromMilliseconds(1500))
            {
                RefreshRunningStates(_cachedTools);
                _lastRunningScan = now;
            }
            return _cachedTools;
        }

        var tools = new List<DetectedTool>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        // 1. AI CLIs — STRICTLY installed only
        AddIfFound(tools, "cli-claude", "Claude Code", ToolCategory.Cli, ProviderKind.Claude, BrandKind.ClaudeCode,
            ResolveCommand("claude",
                Path.Combine(userProfile, ".local", "bin", "claude.exe"),
                Path.Combine(appData, "npm", "claude.cmd")));

        AddIfFound(tools, "cli-gemini", "Gemini CLI", ToolCategory.Cli, ProviderKind.Gemini, BrandKind.GeminiCli,
            ResolveCommand("gemini",
                Path.Combine(appData, "npm", "gemini.cmd"),
                Path.Combine(appData, "npm", "gemini.ps1")));

        AddIfFound(tools, "cli-codex", "Codex CLI", ToolCategory.Cli, ProviderKind.Codex, BrandKind.Codex,
            ResolveCommand("codex",
                Path.Combine(appData, "npm", "codex.cmd"),
                Path.Combine(userProfile, ".local", "bin", "codex.exe")));

        AddIfFound(tools, "cli-chatgpt", "ChatGPT CLI", ToolCategory.Cli, ProviderKind.ChatGpt, BrandKind.ChatGpt,
            ResolveCommand("chatgpt"));

        AddIfFound(tools, "cli-opencode", "OpenCode", ToolCategory.Cli, ProviderKind.Ide, BrandKind.OpenCode,
            ResolveCommand("opencode",
                Path.Combine(userProfile, ".local", "bin", "opencode.exe"),
                Path.Combine(appData, "npm", "opencode.cmd")));

        AddIfFound(tools, "cli-copilot", "Copilot CLI", ToolCategory.Cli, ProviderKind.Ide, BrandKind.Copilot,
            ResolveCommand("copilot",
                Path.Combine(appData, "npm", "copilot.cmd")));

        // 2. AI Desktop Apps — STRICTLY installed only (MSIX or real .exe, zero fake web entries)
        var claudeAppId = FindMsixAppId("Claude");
        var claudeExe = FirstExisting(
            Path.Combine(localAppData, "AnthropicClaude", "claude.exe"),
            Path.Combine(localAppData, "Programs", "Claude", "Claude.exe"));
        if (claudeAppId is not null || claudeExe is not null)
        {
            tools.Add(new DetectedTool
            {
                Id = "app-claude",
                Name = "Claude",
                Category = ToolCategory.App,
                Provider = ProviderKind.Claude,
                Brand = BrandKind.Claude,
                ExecutablePath = claudeExe ?? string.Empty,
                AppUserModelId = claudeAppId,
                IsInstalled = true
            });
        }

        var chatGptAppId = FindMsixAppId("OpenAI.ChatGPT");
        var chatGptExe = FirstExisting(
            Path.Combine(localAppData, "Programs", "ChatGPT", "ChatGPT.exe"),
            Path.Combine(programFiles, "ChatGPT", "ChatGPT.exe"));
        if (chatGptAppId is not null || chatGptExe is not null)
        {
            tools.Add(new DetectedTool
            {
                Id = "app-chatgpt",
                Name = "ChatGPT",
                Category = ToolCategory.App,
                Provider = ProviderKind.ChatGpt,
                Brand = BrandKind.ChatGpt,
                ExecutablePath = chatGptExe ?? string.Empty,
                AppUserModelId = chatGptAppId,
                IsInstalled = true
            });
        }

        // 3. IDEs — STRICTLY installed only (PATH + standard dirs + sibling tool dirs + registry)
        AddIfFound(tools, "ide-antigravity", "Antigravity", ToolCategory.Ide, ProviderKind.Antigravity, BrandKind.Antigravity,
            ResolveCommand("antigravity",
                Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe"),
                Path.Combine(localAppData, "Programs", "antigravity", "Antigravity.exe")));

        AddIfFound(tools, "ide-vscode", "VS Code", ToolCategory.Ide, ProviderKind.Ide, BrandKind.VsCode,
            ResolveCommand("code",
                Path.Combine(localAppData, "Programs", "Microsoft VS Code", "Code.exe"),
                Path.Combine(programFiles, "Microsoft VS Code", "Code.exe")));

        AddIfFound(tools, "ide-cursor", "Cursor", ToolCategory.Ide, ProviderKind.Ide, BrandKind.Cursor,
            ResolveCommand("cursor",
                Path.Combine(localAppData, "Programs", "cursor", "Cursor.exe")));

        AddIfFound(tools, "ide-windsurf", "Windsurf", ToolCategory.Ide, ProviderKind.Ide, BrandKind.Windsurf,
            ResolveCommand("windsurf",
                Path.Combine(localAppData, "Programs", "Windsurf", "Windsurf.exe")));

        AddIfFound(tools, "ide-zed", "Zed", ToolCategory.Ide, ProviderKind.Ide, BrandKind.Zed,
            ResolveCommand("zed",
                Path.Combine(localAppData, "Programs", "Zed", "Zed.exe")));

        AddIfFound(tools, "ide-vs", "Visual Studio", ToolCategory.Ide, ProviderKind.Ide, BrandKind.VisualStudio, FindVisualStudioDevenv());

        AddJetBrainsIdes(tools, localAppData, programFiles);

        AddIfFound(tools, "ide-godot", "Godot", ToolCategory.Ide, ProviderKind.Ide, BrandKind.Godot, FindGodotExecutable());

        AddIfFound(tools, "ide-sublime", "Sublime Text", ToolCategory.Ide, ProviderKind.Ide, BrandKind.Sublime,
            ResolveCommand("subl", Path.Combine(programFiles, "Sublime Text", "sublime_text.exe")));

        AddIfFound(tools, "ide-terminal", "Terminal", ToolCategory.Ide, ProviderKind.Ide, BrandKind.Terminal,
            ResolveCommand("wt") ?? ResolveCommand("pwsh"));

        RefreshRunningStates(tools);
        _cachedTools = tools;
        _lastScan = DateTimeOffset.UtcNow;
        _lastRunningScan = _lastScan;
        return tools;
    }

    public IReadOnlyList<ProviderKind> GetInstalledChatProviders()
    {
        var tools = GetTools();
        var list = new List<ProviderKind>();
        if (tools.Any(t => t.Category == ToolCategory.Cli && t.Provider == ProviderKind.Claude)) list.Add(ProviderKind.Claude);
        if (tools.Any(t => t.Category == ToolCategory.Cli && t.Provider == ProviderKind.Gemini)) list.Add(ProviderKind.Gemini);
        if (tools.Any(t => t.Category == ToolCategory.Cli && t.Provider == ProviderKind.Codex)) list.Add(ProviderKind.Codex);
        if (tools.Any(t => t.Category == ToolCategory.Cli && t.Provider == ProviderKind.ChatGpt)) list.Add(ProviderKind.ChatGpt);
        return list;
    }

    /// <summary>
    /// Returns ONLY installed chat CLI providers that are actively running right now
    /// (live process / terminal / Node CLI or active live hook/chat session).
    /// Dormant/inactive CLIs never clutter the UI.
    /// </summary>
    public IReadOnlyList<ProviderKind> GetActiveChatProviders(IReadOnlyList<AgentSession>? liveSessions = null)
    {
        var tools = GetTools();
        var list = new List<ProviderKind>();

        bool IsProviderActive(ProviderKind p)
        {
            var cliTool = tools.FirstOrDefault(t => t.Category == ToolCategory.Cli && t.Provider == p && t.IsInstalled);
            if (cliTool is null) return false;
            if (cliTool.IsRunning) return true;
            if (liveSessions is not null && liveSessions.Any(s => s.Provider == p && (s.IsActiveWork || s.IsActionableAlert || s.IsFromBuiltInChat)))
                return true;
            return false;
        }

        if (IsProviderActive(ProviderKind.Claude)) list.Add(ProviderKind.Claude);
        if (IsProviderActive(ProviderKind.Gemini)) list.Add(ProviderKind.Gemini);
        if (IsProviderActive(ProviderKind.Codex)) list.Add(ProviderKind.Codex);
        if (IsProviderActive(ProviderKind.ChatGpt)) list.Add(ProviderKind.ChatGpt);
        return list;
    }

    public string? ResolveCliPath(ProviderKind provider)
    {
        var tools = GetTools();
        return tools.FirstOrDefault(t => t.Category == ToolCategory.Cli && t.Provider == provider && t.IsInstalled)?.ExecutablePath;
    }

    public bool LaunchTool(DetectedTool tool, string? projectPath = null)
    {
        try
        {
            var cwd = (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
                ? projectPath
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (tool.Category == ToolCategory.Cli)
            {
                if (tool.Brand is BrandKind.OpenCode or BrandKind.Copilot)
                    return LaunchCustomCli(tool.Brand == BrandKind.OpenCode ? "opencode" : "copilot", cwd);
                return LaunchInteractiveCli(tool.Provider, cwd);
            }

            if (tool.RunningWindowHandle != nint.Zero)
            {
                Win32Native.FocusWindow(tool.RunningWindowHandle);
                return true;
            }

            if (tool.Category == ToolCategory.App)
            {
                if (!string.IsNullOrWhiteSpace(tool.AppUserModelId))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{tool.AppUserModelId}") { UseShellExecute = true });
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(tool.ExecutablePath) && File.Exists(tool.ExecutablePath))
                {
                    Process.Start(new ProcessStartInfo(tool.ExecutablePath) { UseShellExecute = true, WorkingDirectory = cwd });
                    return true;
                }
                return false;
            }

            if (!string.IsNullOrWhiteSpace(tool.ExecutablePath))
            {
                if (tool.Id == "ide-terminal")
                    return OpenTerminalAt(cwd);

                Process.Start(new ProcessStartInfo
                {
                    FileName = tool.ExecutablePath,
                    Arguments = $"\"{cwd}\"",
                    WorkingDirectory = cwd,
                    UseShellExecute = true
                });
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    public bool LaunchInteractiveCli(ProviderKind provider, string workingDirectory)
    {
        var cmd = provider switch
        {
            ProviderKind.Claude => "claude",
            ProviderKind.Gemini => "gemini",
            ProviderKind.Codex => "codex",
            ProviderKind.ChatGpt => "chatgpt",
            _ => string.Empty
        };

        return LaunchCustomCli(cmd, workingDirectory);
    }

    public bool LaunchCustomCli(string cmd, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return false;

        var wt = ResolveCommand("wt");
        var shell = ResolveCommand("pwsh") ?? "powershell.exe";
        var safeDir = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        try
        {
            if (wt is not null)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = wt,
                    Arguments = $"-d \"{safeDir}\" \"{shell}\" -NoExit -Command \"{cmd}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = shell,
                    Arguments = $"-NoExit -Command \"Set-Location '{safeDir.Replace("'", "''")}'; {cmd}\"",
                    WorkingDirectory = safeDir,
                    UseShellExecute = true
                });
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool OpenTerminalAt(string workingDirectory)
    {
        var safeDir = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var wt = ResolveCommand("wt");
        var shell = ResolveCommand("pwsh") ?? "powershell.exe";

        try
        {
            if (wt is not null)
                Process.Start(new ProcessStartInfo { FileName = wt, Arguments = $"-d \"{safeDir}\"", UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo { FileName = shell, WorkingDirectory = safeDir, UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AddIfFound(List<DetectedTool> list, string id, string name, ToolCategory category, ProviderKind provider, BrandKind brand, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        list.Add(new DetectedTool
        {
            Id = id,
            Name = name,
            Category = category,
            Provider = provider,
            Brand = brand,
            ExecutablePath = path,
            IsInstalled = true
        });
    }

    private static string? FindGodotExecutable()
    {
        var direct = ResolveCommand("godot",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Godot", "Godot.exe"));
        if (direct is not null) return direct;

        // Also check parent directories of PATH entries (e.g. D:\Ferramentas\bin -> D:\Ferramentas\Godot)
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var seenParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var parent = Path.GetDirectoryName(dir.TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(parent) || !seenParents.Add(parent)) continue;
                var godotDir = Path.Combine(parent, "Godot");
                if (!Directory.Exists(godotDir)) continue;
                var candidates = Directory.EnumerateFiles(godotDir, "*Godot*.exe")
                    .Concat(Directory.EnumerateDirectories(godotDir).SelectMany(sub => Directory.EnumerateFiles(sub, "*Godot*.exe")));
                var exe = candidates.FirstOrDefault(f =>
                    !f.Contains("console", StringComparison.OrdinalIgnoreCase)
                    && !f.Contains("export_templates", StringComparison.OrdinalIgnoreCase));
                if (exe is not null) return exe;
            }
            catch { }
        }
        return null;
    }

    private static void AddJetBrainsIdes(List<DetectedTool> list, string localAppData, string programFiles)
    {
        var candidates = new (string Id, string Name, string Exe, BrandKind Brand)[]
        {
            ("ide-rider", "Rider", "rider64.exe", BrandKind.Rider),
            ("ide-idea", "IntelliJ", "idea64.exe", BrandKind.IntelliJ),
            ("ide-pycharm", "PyCharm", "pycharm64.exe", BrandKind.PyCharm),
            ("ide-webstorm", "WebStorm", "webstorm64.exe", BrandKind.WebStorm)
        };

        var roots = new[]
        {
            Path.Combine(localAppData, "Programs"),
            Path.Combine(programFiles, "JetBrains")
        };

        foreach (var (id, name, exe, brand) in candidates)
        {
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    var match = Directory.EnumerateDirectories(root)
                        .Where(d => Path.GetFileName(d).Contains(name, StringComparison.OrdinalIgnoreCase))
                        .Select(d => Path.Combine(d, "bin", exe))
                        .FirstOrDefault(File.Exists);
                    if (match is not null)
                    {
                        AddIfFound(list, id, name, ToolCategory.Ide, ProviderKind.Ide, brand, match);
                        break;
                    }
                }
                catch { }
            }
        }
    }

    private static string? FindVisualStudioDevenv()
    {
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Visual Studio");
        if (!Directory.Exists(baseDir)) return null;
        try
        {
            foreach (var year in Directory.EnumerateDirectories(baseDir).OrderByDescending(x => x))
            {
                foreach (var edition in new[] { "Enterprise", "Professional", "Community", "Preview" })
                {
                    var path = Path.Combine(year, edition, "Common7", "IDE", "devenv.exe");
                    if (File.Exists(path)) return path;
                }
            }
        }
        catch { }
        return null;
    }

    private static string? FindMsixAppId(string prefix)
    {
        try
        {
            using var pkgKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (pkgKey is null) return null;
            foreach (var name in pkgKey.GetSubKeyNames())
            {
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var parts = name.Split('_');
                if (parts.Length >= 5)
                {
                    var family = $"{parts[0]}_{parts[^1]}";
                    var appId = parts[0].Contains("Claude", StringComparison.OrdinalIgnoreCase) ? "Claude" : "App";
                    return $"{family}!{appId}";
                }
            }
        }
        catch { }
        return null;
    }

    private static void RefreshRunningStates(List<DetectedTool> tools)
    {
        var runningProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var windowByProcess = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
        var pidToName = new Dictionary<int, string>();
        var nodePids = new List<int>();
        var runningCliIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cliWindowById = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    runningProcesses.Add(p.ProcessName);
                    pidToName[p.Id] = p.ProcessName;
                    if (p.ProcessName.Equals("node", StringComparison.OrdinalIgnoreCase))
                        nodePids.Add(p.Id);
                    if (p.MainWindowHandle != nint.Zero)
                        windowByProcess.TryAdd(p.ProcessName, p.MainWindowHandle);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // Detect Node-hosted CLIs (Gemini CLI, Codex CLI, Claude Code npm) via PEB command line
        foreach (var npid in nodePids)
        {
            var cmd = Win32Native.TryGetProcessCommandLine(npid);
            if (string.IsNullOrWhiteSpace(cmd)) continue;
            var lower = cmd.ToLowerInvariant();
            if (lower.Contains("@google\\gemini-cli") || lower.Contains("@google/gemini-cli") || lower.Contains("\\gemini-cli") || lower.Contains("\\gemini.js"))
                runningCliIds.Add("cli-gemini");
            else if (lower.Contains("@openai\\codex") || lower.Contains("@openai/codex") || lower.Contains("\\codex"))
                runningCliIds.Add("cli-codex");
            else if (lower.Contains("claude-code") || lower.Contains("@anthropic-ai\\claude"))
                runningCliIds.Add("cli-claude");
        }

        // EnumWindows catches multi-window Electron/GUI apps + terminal windows hosting active CLIs
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd)) return true;
            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pidToName.TryGetValue((int)pid, out var name)) return true;
            var title = Win32Native.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            windowByProcess.TryAdd(name, hwnd);

            if (name is "WindowsTerminal" or "pwsh" or "powershell" or "cmd")
            {
                if (title.Contains("claude", StringComparison.OrdinalIgnoreCase))
                {
                    runningCliIds.Add("cli-claude");
                    cliWindowById.TryAdd("cli-claude", hwnd);
                }
                else if (title.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                {
                    runningCliIds.Add("cli-gemini");
                    cliWindowById.TryAdd("cli-gemini", hwnd);
                }
                else if (title.Contains("codex", StringComparison.OrdinalIgnoreCase))
                {
                    runningCliIds.Add("cli-codex");
                    cliWindowById.TryAdd("cli-codex", hwnd);
                }
                else if (title.Contains("opencode", StringComparison.OrdinalIgnoreCase))
                {
                    runningCliIds.Add("cli-opencode");
                    cliWindowById.TryAdd("cli-opencode", hwnd);
                }
            }
            return true;
        }, nint.Zero);

        foreach (var tool in tools)
        {
            tool.IsRunning = false;
            tool.RunningWindowHandle = nint.Zero;

            if (runningCliIds.Contains(tool.Id))
            {
                tool.IsRunning = true;
                if (cliWindowById.TryGetValue(tool.Id, out var cliHwnd))
                    tool.RunningWindowHandle = cliHwnd;
                continue;
            }

            if (tool.Id == "ide-terminal")
            {
                // Only mark Terminal active if an interactive terminal window is visibly open (ignore background shells)
                foreach (var tn in new[] { "WindowsTerminal", "pwsh", "powershell" })
                {
                    if (windowByProcess.TryGetValue(tn, out var thwnd))
                    {
                        tool.IsRunning = true;
                        tool.RunningWindowHandle = thwnd;
                        break;
                    }
                }
                continue;
            }

            var names = tool.Id switch
            {
                "cli-claude" => new[] { "claude" },
                "cli-codex" => new[] { "codex" },
                "cli-chatgpt" => new[] { "chatgpt" },
                "cli-opencode" => new[] { "opencode" },
                "cli-copilot" => new[] { "copilot" },
                "app-claude" => new[] { "Claude" },
                "app-chatgpt" => new[] { "ChatGPT" },
                "ide-antigravity" => new[] { "Antigravity" },
                "ide-vscode" => new[] { "Code" },
                "ide-cursor" => new[] { "Cursor" },
                "ide-windsurf" => new[] { "Windsurf" },
                "ide-vs" => new[] { "devenv" },
                "ide-rider" => new[] { "rider64" },
                "ide-idea" => new[] { "idea64" },
                "ide-pycharm" => new[] { "pycharm64" },
                "ide-webstorm" => new[] { "webstorm64" },
                "ide-zed" => new[] { "Zed" },
                "ide-godot" => new[] { "Godot", "Godot_v4" },
                "ide-sublime" => new[] { "sublime_text" },
                _ => Array.Empty<string>()
            };

            foreach (var n in names)
            {
                if (windowByProcess.TryGetValue(n, out var hwnd))
                {
                    tool.IsRunning = true;
                    tool.RunningWindowHandle = hwnd;
                    break;
                }
                if (runningProcesses.Contains(n))
                {
                    tool.IsRunning = true;
                    break;
                }
            }
        }
    }

    public static string? ResolveCommand(string commandName, params string[] extraCandidates)
    {
        foreach (var c in extraCandidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = new[] { ".exe", ".cmd", ".bat", ".ps1" };
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var full = Path.Combine(dir, commandName + ext);
                    if (File.Exists(full))
                        return full;
                }
                catch { }
            }
        }
        return null;
    }

    private static string? FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists);
}
