using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace TaskbarAgent.Services;

/// <summary>
/// Safely mutes and restores intrusive Windows desktop toast notifications specifically
/// for detected AI agents and code IDEs (Antigravity, Claude, VS Code, Cursor, Windsurf, ChatGPT, etc.)
/// via per-user HKCU registry keys (no admin needed, 100% reversible via atomic backup).
/// </summary>
public sealed class NotificationReplacementService
{
    private const string NotificationsRootKey = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";

    private static readonly string[] TargetAppIdTokens =
    [
        "antigravity",
        "anthropicclaude",
        "claude",
        "visualstudiocode",
        "cursor",
        "windsurf",
        "chatgpt",
        "openai",
        "jetbrains",
        "zed"
    ];

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record BackupEntry(string AppId, bool HadEnabledValue, int PriorEnabledValue);

    private readonly string _backupPath;

    public NotificationReplacementService(string? dataDirectory = null)
    {
        var dir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TaskbarAgent");
        _backupPath = Path.Combine(dir, "notification_backup.json");
    }

    public List<string> GetDetectedTargetAppIds()
    {
        var matches = new List<string>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(NotificationsRootKey, writable: false);
            if (root is null) return matches;

            foreach (var subKeyName in root.GetSubKeyNames())
            {
                if (IsTargetAppId(subKeyName))
                    matches.Add(subKeyName);
            }
        }
        catch { }

        return matches;
    }

    public bool HasBackup => File.Exists(_backupPath);

    public (bool Success, int AffectedCount, string Message) Enable()
    {
        try
        {
            var targets = GetDetectedTargetAppIds();
            if (targets.Count == 0)
            {
                return (true, 0, "Popups de agentes já estão silenciosos (nenhum app registrado no Windows).");
            }

            // Preserve original user baseline once (never overwrite an existing backup)
            List<BackupEntry> backup = LoadBackup() ?? [];
            var existingBackedUpIds = backup.Select(b => b.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            int changed = 0;
            using var root = Registry.CurrentUser.OpenSubKey(NotificationsRootKey, writable: true);
            if (root is null)
                return (false, 0, "Não foi possível acessar as notificações do Windows.");

            foreach (var appId in targets)
            {
                try
                {
                    using var appKey = root.OpenSubKey(appId, writable: true);
                    if (appKey is null) continue;

                    if (!existingBackedUpIds.Contains(appId))
                    {
                        var existingVal = appKey.GetValue("Enabled");
                        bool hadValue = existingVal is int;
                        int prior = existingVal is int iv ? iv : 1;
                        backup.Add(new BackupEntry(appId, hadValue, prior));
                        existingBackedUpIds.Add(appId);
                    }

                    appKey.SetValue("Enabled", 0, RegistryValueKind.DWord);
                    changed++;
                }
                catch { }
            }

            SaveBackup(backup);
            return (true, changed, $"Popups do Windows silenciados para {changed} {(changed == 1 ? "app" : "apps")} de IA/IDE.");
        }
        catch (Exception ex)
        {
            return (false, 0, $"Erro ao silenciar notificações: {ex.Message}");
        }
    }

    public (bool Success, int RestoredCount, string Message) Disable()
    {
        try
        {
            var backup = LoadBackup();
            int restored = 0;

            using var root = Registry.CurrentUser.OpenSubKey(NotificationsRootKey, writable: true);
            if (root is not null)
            {
                if (backup is { Count: > 0 })
                {
                    foreach (var entry in backup)
                    {
                        try
                        {
                            using var appKey = root.OpenSubKey(entry.AppId, writable: true);
                            if (appKey is null) continue;

                            if (entry.HadEnabledValue)
                                appKey.SetValue("Enabled", entry.PriorEnabledValue, RegistryValueKind.DWord);
                            else
                                appKey.DeleteValue("Enabled", throwOnMissingValue: false);

                            restored++;
                        }
                        catch { }
                    }
                }
                else
                {
                    foreach (var appId in GetDetectedTargetAppIds())
                    {
                        try
                        {
                            using var appKey = root.OpenSubKey(appId, writable: true);
                            appKey?.DeleteValue("Enabled", throwOnMissingValue: false);
                            restored++;
                        }
                        catch { }
                    }
                }
            }

            try
            {
                if (File.Exists(_backupPath))
                    File.Delete(_backupPath);
            }
            catch { }

            return (true, restored, "Notificações originais do Windows restauradas.");
        }
        catch (Exception ex)
        {
            return (false, 0, $"Erro ao restaurar notificações: {ex.Message}");
        }
    }

    public static bool IsTargetAppId(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        var lower = appId.ToLowerInvariant();
        if (lower.Contains("taskbaragent")) return false;
        foreach (var token in TargetAppIdTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private List<BackupEntry>? LoadBackup()
    {
        try
        {
            if (!File.Exists(_backupPath)) return null;
            var json = File.ReadAllText(_backupPath, Utf8NoBom);
            return JsonSerializer.Deserialize<List<BackupEntry>>(json);
        }
        catch
        {
            return null;
        }
    }

    private void SaveBackup(List<BackupEntry> entries)
    {
        var dir = Path.GetDirectoryName(_backupPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var tmp = _backupPath + ".tmp";
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, _backupPath, overwrite: true);
    }
}
