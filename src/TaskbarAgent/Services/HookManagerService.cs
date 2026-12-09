using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using TaskbarAgent.Models;

namespace TaskbarAgent.Services;

public sealed class HookManagerService
{
    private const string HookMarker = "TaskbarAgent";

    private static readonly string[] ClaudeEvents =
    [
        "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Notification", "Stop", "SessionEnd"
    ];

    private static readonly string[] GeminiEvents =
    [
        "SessionStart", "BeforeAgent", "BeforeTool", "AfterTool", "Notification", "AfterAgent", "SessionEnd"
    ];

    public string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TaskbarAgent.exe");

    public List<HookStatusInfo> GetHookStatuses(ToolLauncherService launcher)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<HookStatusInfo>();

        if (launcher.ResolveCliPath(ProviderKind.Claude) is not null)
        {
            var claudeSettings = Path.Combine(userProfile, ".claude", "settings.json");
            bool installed = CheckJsonHookInstalled(claudeSettings);
            list.Add(new HookStatusInfo
            {
                Provider = ProviderKind.Claude,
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
            _ => (false, "Unsupported provider.")
        };
    }

    public (bool Success, string Message) UninstallHook(ProviderKind provider, string? customConfigPath = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return provider switch
        {
            ProviderKind.Claude => UninstallJsonHooks(customConfigPath ?? Path.Combine(userProfile, ".claude", "settings.json")),
            ProviderKind.Gemini => UninstallJsonHooks(customConfigPath ?? Path.Combine(userProfile, ".gemini", "settings.json")),
            ProviderKind.Codex => UninstallCodexHook(customConfigPath ?? Path.Combine(userProfile, ".codex", "config.toml")),
            _ => (false, "Unsupported provider.")
        };
    }

    public string GetGenericWebhookSnippet(int port)
        => $"Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:{port}/event' -ContentType 'application/json' -Body '{{\"provider\":\"ide\",\"state\":\"working\",\"headline\":\"Building\",\"message\":\"Compiling project...\",\"project\":\"MyApp\"}}'";

    private (bool Success, string Message) InstallJsonHooks(string configPath, string[] eventNames, string providerTag)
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

            var command = $"\"{ExePath}\" --hook {providerTag}";

            foreach (var evName in eventNames)
            {
                if (hooksObj[evName] is not JsonArray arr)
                {
                    arr = new JsonArray();
                    hooksObj[evName] = arr;
                }

                RemoveExistingEntries(arr);

                var entry = new JsonObject
                {
                    ["hooks"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "command",
                            ["command"] = command
                        }
                    }
                };
                arr.Add(entry);
            }

            var output = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configPath, output);
            return (true, $"Hooks installed in {Path.GetFileName(configPath)}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to install hooks: {ex.Message}");
        }
    }

    private static (bool Success, string Message) UninstallJsonHooks(string configPath)
    {
        try
        {
            if (!File.Exists(configPath))
                return (true, "Config file does not exist.");

            BackupFile(configPath);
            var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            if (root?["hooks"] is not JsonObject hooksObj)
                return (true, "No hooks configured.");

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

            File.WriteAllText(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return (true, "Hooks removed cleanly.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to uninstall hooks: {ex.Message}");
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
            var escapedExe = ExePath.Replace("\\", "\\\\");
            lines.Add($"notify = [\"{escapedExe}\", \"--hook\", \"codex\"] # TaskbarAgent");
            File.WriteAllLines(configPath, lines);
            return (true, "Codex notify hook installed.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to install Codex hook: {ex.Message}");
        }
    }

    private static (bool Success, string Message) UninstallCodexHook(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return (true, "Codex config not found.");
            BackupFile(configPath);
            var lines = File.ReadAllLines(configPath).Where(l => !l.Contains(HookMarker, StringComparison.OrdinalIgnoreCase)).ToList();
            File.WriteAllLines(configPath, lines);
            return (true, "Codex hook removed.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to uninstall Codex hook: {ex.Message}");
        }
    }

    private static void RemoveExistingEntries(JsonArray arr)
    {
        for (int i = arr.Count - 1; i >= 0; i--)
        {
            var raw = arr[i]?.ToJsonString() ?? string.Empty;
            if (raw.Contains(HookMarker, StringComparison.OrdinalIgnoreCase))
                arr.RemoveAt(i);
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
