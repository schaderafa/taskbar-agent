using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TaskbarAgent.Models;

namespace TaskbarAgent.Services;

public sealed class HookManagerService
{
    private const string HookMarker = "TaskbarAgent";

    private static readonly JsonSerializerOptions CleanJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly (string Name, bool WithMatcher)[] ClaudeEvents =
    [
        ("SessionStart", false),
        ("UserPromptSubmit", false),
        ("PreToolUse", true),
        ("PostToolUse", true),
        ("PermissionRequest", true),
        ("Notification", true),
        ("Stop", false),
        ("SessionEnd", false)
    ];

    private static readonly (string Name, bool WithMatcher)[] GeminiEvents =
    [
        ("SessionStart", false),
        ("BeforeAgent", false),
        ("BeforeTool", true),
        ("AfterTool", true),
        ("Notification", false),
        ("AfterAgent", false),
        ("SessionEnd", false)
    ];

    /// <summary>
    /// Prefers lightweight console TaskbarAgent.Hook.exe (~35ms startup + clean stdout/inbox) beside TaskbarAgent.exe.
    /// </summary>
    public string HookExePath
    {
        get
        {
            var beside = Path.Combine(AppContext.BaseDirectory, "TaskbarAgent.Hook.exe");
            if (File.Exists(beside)) return beside;
            return Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TaskbarAgent.exe");
        }
    }

    public List<HookStatusInfo> GetHookStatuses(ToolLauncherService launcher)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<HookStatusInfo>();

        // Antigravity global hooks (~/.gemini/config/hooks.json)
        var agyDir = Path.Combine(userProfile, ".gemini", "antigravity");
        var agyInstalledOnMachine = Directory.Exists(agyDir)
            || launcher.GetTools().Any(t => t.Id == "ide-antigravity" && t.IsInstalled);
        if (agyInstalledOnMachine)
        {
            var agyHooks = Path.Combine(userProfile, ".gemini", "config", "hooks.json");
            bool installed = CheckJsonHookInstalled(agyHooks);
            list.Add(new HookStatusInfo
            {
                Provider = ProviderKind.Antigravity,
                Brand = BrandKind.Antigravity,
                DisplayName = "Antigravity",
                ConfigPath = agyHooks,
                IsToolDetected = true,
                IsInstalled = installed,
                StatusNote = installed ? "Conectado" : "Desconectado"
            });
        }

        if (launcher.ResolveCliPath(ProviderKind.Claude) is not null)
        {
            var claudeSettings = Path.Combine(userProfile, ".claude", "settings.json");
            bool installed = CheckJsonHookInstalled(claudeSettings);
            list.Add(new HookStatusInfo
            {
                Provider = ProviderKind.Claude,
                Brand = BrandKind.ClaudeCode,
                DisplayName = "Claude Code",
                ConfigPath = claudeSettings,
                IsToolDetected = true,
                IsInstalled = installed,
                StatusNote = installed ? "Conectado" : "Desconectado"
            });
        }

        if (launcher.ResolveCliPath(ProviderKind.Gemini) is not null)
        {
            var geminiSettings = Path.Combine(userProfile, ".gemini", "settings.json");
            bool installed = CheckJsonHookInstalled(geminiSettings);
            list.Add(new HookStatusInfo
            {
                Provider = ProviderKind.Gemini,
                Brand = BrandKind.GeminiCli,
                DisplayName = "Gemini CLI",
                ConfigPath = geminiSettings,
                IsToolDetected = true,
                IsInstalled = installed,
                StatusNote = installed ? "Conectado" : "Desconectado"
            });
        }

        if (launcher.ResolveCliPath(ProviderKind.Codex) is not null)
        {
            var codexConfig = Path.Combine(userProfile, ".codex", "config.toml");
            bool installed = CheckCodexHookInstalled(codexConfig);
            list.Add(new HookStatusInfo
            {
                Provider = ProviderKind.Codex,
                Brand = BrandKind.Codex,
                DisplayName = "Codex CLI",
                ConfigPath = codexConfig,
                IsToolDetected = true,
                IsInstalled = installed,
                StatusNote = installed ? "Conectado" : "Desconectado"
            });
        }

        return list;
    }

    public (bool Success, string Message) InstallHook(ProviderKind provider, string? customConfigPath = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return provider switch
        {
            ProviderKind.Antigravity => InstallAntigravityHooks(
                customConfigPath ?? Path.Combine(userProfile, ".gemini", "config", "hooks.json")),
            ProviderKind.Claude => InstallJsonHooks(
                customConfigPath ?? Path.Combine(userProfile, ".claude", "settings.json"),
                ClaudeEvents,
                "claude"),
            ProviderKind.Gemini => InstallJsonHooks(
                customConfigPath ?? Path.Combine(userProfile, ".gemini", "settings.json"),
                GeminiEvents,
                "gemini"),
            ProviderKind.Codex => InstallCodexHook(
                customConfigPath ?? Path.Combine(userProfile, ".codex", "config.toml")),
            _ => (false, "Provedor não suportado para hooks.")
        };
    }

    public (bool Success, string Message) UninstallHook(ProviderKind provider, string? customConfigPath = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return provider switch
        {
            ProviderKind.Antigravity => UninstallAntigravityHooks(
                customConfigPath ?? Path.Combine(userProfile, ".gemini", "config", "hooks.json")),
            ProviderKind.Claude => UninstallJsonHooks(customConfigPath ?? Path.Combine(userProfile, ".claude", "settings.json")),
            ProviderKind.Gemini => UninstallJsonHooks(customConfigPath ?? Path.Combine(userProfile, ".gemini", "settings.json")),
            ProviderKind.Codex => UninstallCodexHook(customConfigPath ?? Path.Combine(userProfile, ".codex", "config.toml")),
            _ => (false, "Provedor não suportado para hooks.")
        };
    }

    public string GetGenericWebhookSnippet(int port)
        => $"Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:{port}/event' -ContentType 'application/json' -Body '{{\"provider\":\"ide\",\"state\":\"working\",\"headline\":\"Compilando\",\"message\":\"Executando build local...\",\"project\":\"MeuProjeto\"}}'";

    private (bool Success, string Message) InstallAntigravityHooks(string configPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            JsonObject root;
            if (File.Exists(configPath))
            {
                BackupFile(configPath);
                root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            // Clean up any prior taskbar-island entry if migrating to unified TaskbarAgent
            root.Remove("taskbar-island");

            JsonObject MakeCmd(string ev) => new()
            {
                ["type"] = "command",
                ["command"] = $"\"{HookExePath}\" --hook antigravity --event {ev}",
                ["timeout"] = 5
            };

            // Avoid PreToolUse so Antigravity's built-in permission policies remain 100% untouched
            root["taskbar-agent"] = new JsonObject
            {
                ["enabled"] = true,
                ["SessionStart"] = new JsonArray { MakeCmd("SessionStart") },
                ["PreInvocation"] = new JsonArray { MakeCmd("PreInvocation") },
                ["PostToolUse"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["matcher"] = "*",
                        ["hooks"] = new JsonArray { MakeCmd("PostToolUse") }
                    }
                },
                ["PostInvocation"] = new JsonArray { MakeCmd("PostInvocation") },
                ["Stop"] = new JsonArray { MakeCmd("Stop") }
            };

            File.WriteAllText(configPath, root.ToJsonString(CleanJsonOptions));
            return (true, "Hooks do Antigravity conectados em hooks.json (backup seguro salvo).");
        }
        catch (Exception ex)
        {
            return (false, $"Não foi possível conectar hooks do Antigravity: {ex.Message}");
        }
    }

    private static (bool Success, string Message) UninstallAntigravityHooks(string configPath)
    {
        try
        {
            if (!File.Exists(configPath))
                return (true, "hooks.json não encontrado; nada para remover.");

            BackupFile(configPath);
            var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            if (root is null) return (true, "Sem hooks configurados.");

            var keysToRemove = root
                .Where(kv => kv.Key.Contains("taskbar-agent", StringComparison.OrdinalIgnoreCase)
                    || (kv.Value?.ToJsonString().Contains(HookMarker, StringComparison.OrdinalIgnoreCase) ?? false))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var k in keysToRemove)
                root.Remove(k);

            File.WriteAllText(configPath, root.ToJsonString(CleanJsonOptions));
            return (true, "Hooks do Antigravity desconectados com segurança.");
        }
        catch (Exception ex)
        {
            return (false, $"Não foi possível desconectar hooks do Antigravity: {ex.Message}");
        }
    }

    private (bool Success, string Message) InstallJsonHooks(string configPath, (string Name, bool WithMatcher)[] events, string providerTag)
    {
        try
        {
            var dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            JsonObject root;
            if (File.Exists(configPath))
            {
                BackupFile(configPath);
                var existing = File.ReadAllText(configPath);
                root = JsonNode.Parse(existing) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            if (root["hooks"] is not JsonObject hooksObj)
            {
                hooksObj = new JsonObject();
                root["hooks"] = hooksObj;
            }

            foreach (var (evName, withMatcher) in events)
            {
                if (hooksObj[evName] is not JsonArray arr)
                {
                    arr = new JsonArray();
                    hooksObj[evName] = arr;
                }

                RemoveExistingEntries(arr);

                var command = $"\"{HookExePath}\" --hook {providerTag} --event {evName}";
                var entry = new JsonObject();
                if (withMatcher)
                    entry["matcher"] = "*";

                entry["hooks"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = command,
                        ["timeout"] = 5
                    }
                };
                arr.Add(entry);
            }

            File.WriteAllText(configPath, root.ToJsonString(CleanJsonOptions));
            return (true, $"Hooks conectados em {Path.GetFileName(configPath)} (backup seguro salvo).");
        }
        catch (Exception ex)
        {
            return (false, $"Não foi possível conectar os hooks: {ex.Message}");
        }
    }

    private static (bool Success, string Message) UninstallJsonHooks(string configPath)
    {
        try
        {
            if (!File.Exists(configPath))
                return (true, "Arquivo de configuração não encontrado; nada para remover.");

            BackupFile(configPath);
            var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            if (root?["hooks"] is not JsonObject hooksObj)
                return (true, "Nenhum hook do Taskbar Agent estava ativo.");

            var emptyKeys = new List<string>();
            foreach (var kvp in hooksObj)
            {
                if (kvp.Value is JsonArray arr)
                {
                    RemoveExistingEntries(arr);
                    if (arr.Count == 0)
                        emptyKeys.Add(kvp.Key);
                }
            }

            foreach (var key in emptyKeys)
                hooksObj.Remove(key);

            if (hooksObj.Count == 0)
                root.Remove("hooks");

            File.WriteAllText(configPath, root.ToJsonString(CleanJsonOptions));
            return (true, "Hooks desconectados com segurança.");
        }
        catch (Exception ex)
        {
            return (false, $"Não foi possível desconectar os hooks: {ex.Message}");
        }
    }

    private (bool Success, string Message) InstallCodexHook(string configPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var lines = File.Exists(configPath) ? File.ReadAllLines(configPath).ToList() : new List<string>();
            if (File.Exists(configPath))
                BackupFile(configPath);

            lines.RemoveAll(l => l.Contains(HookMarker, StringComparison.OrdinalIgnoreCase));
            var escapedExe = HookExePath.Replace("\\", "\\\\");
            lines.Add($"notify = [\"{escapedExe}\", \"--hook\", \"codex\"] # TaskbarAgent");
            File.WriteAllLines(configPath, lines);
            return (true, "Hook de notificação do Codex CLI conectado.");
        }
        catch (Exception ex)
        {
            return (false, $"Não foi possível conectar o hook do Codex: {ex.Message}");
        }
    }

    private static (bool Success, string Message) UninstallCodexHook(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return (true, "Configuração do Codex não encontrada.");
            BackupFile(configPath);
            var lines = File.ReadAllLines(configPath).Where(l => !l.Contains(HookMarker, StringComparison.OrdinalIgnoreCase)).ToList();
            File.WriteAllLines(configPath, lines);
            return (true, "Hook do Codex CLI desconectado.");
        }
        catch (Exception ex)
        {
            return (false, $"Não foi possível desconectar o hook do Codex: {ex.Message}");
        }
    }

    private static void RemoveExistingEntries(JsonArray arr)
    {
        for (int i = arr.Count - 1; i >= 0; i--)
        {
            var raw = arr[i]?.ToJsonString() ?? string.Empty;
            if (raw.Contains(HookMarker, StringComparison.OrdinalIgnoreCase)
                || raw.Contains("TaskbarIsland", StringComparison.OrdinalIgnoreCase))
            {
                arr.RemoveAt(i);
            }
        }
    }

    private static bool CheckJsonHookInstalled(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return false;
            var content = File.ReadAllText(configPath);
            return content.Contains(HookMarker, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool CheckCodexHookInstalled(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return false;
            return File.ReadAllText(configPath).Contains(HookMarker, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void BackupFile(string path)
    {
        try
        {
            var backupPath = path + ".taskbaragent.bak";
            if (!File.Exists(backupPath))
                File.Copy(path, backupPath, overwrite: false);
        }
        catch { }
    }
}
