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

    private sealed record KnownAppSpec(string Key, string DisplayName, string[] Tokens, string? CanonicalAppId);

    private static readonly KnownAppSpec[] KnownApps =
    [
        new("antigravity", "Antigravity", ["antigravity"], "electron.app.Antigravity"),
        new("claude", "Claude", ["anthropicclaude", "claude"], "com.squirrel.AnthropicClaude.claude"),
        new("vscode", "Visual Studio Code", ["visualstudiocode"], "Microsoft.VisualStudioCode"),
        new("cursor", "Cursor", ["cursor"], null),
        new("windsurf", "Windsurf", ["windsurf"], "electron.app.Windsurf"),
        new("chatgpt", "ChatGPT", ["chatgpt", "openai"], null),
        new("jetbrains", "JetBrains IDEs", ["jetbrains", "rider", "intellij", "pycharm", "webstorm"], null),
        new("zed", "Zed", ["dev.zed.zed", "zed"], null),
        new("terminal", "Windows Terminal", ["windowsterminal"], null)
    ];

    public sealed record NotificationAppTarget(string Key, string DisplayName, List<string> AppIds);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record BackupEntry(string AppId, bool HadEnabledValue, int PriorEnabledValue, bool CreatedKey = false);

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

    public List<NotificationAppTarget> GetDetectedTargetApps()
    {
        var allIds = GetDetectedTargetAppIds();
        var result = new List<NotificationAppTarget>();
        foreach (var spec in KnownApps)
        {
            var matched = allIds.Where(id => MatchesSpec(id, spec)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (matched.Count > 0)
                result.Add(new NotificationAppTarget(spec.Key, spec.DisplayName, matched));
        }
        return result;
    }

    public bool HasBackup => File.Exists(_backupPath);

    public (bool Success, int AffectedCount, string Message) Enable(IEnumerable<string>? selectedKeysOrAppIds = null)
    {
        try
        {
            var selectedSet = selectedKeysOrAppIds?
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToLowerInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            bool selectAll = selectedSet is null || selectedSet.Count == 0 || selectedSet.Contains("all");

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingIds = GetDetectedTargetAppIds();

            if (selectAll)
            {
                foreach (var id in existingIds)
                    targets.Add(id);
            }
            else
            {
                foreach (var sel in selectedSet!)
                {
                    var spec = KnownApps.FirstOrDefault(k => k.Key.Equals(sel, StringComparison.OrdinalIgnoreCase));
                    if (spec is not null)
                    {
                        var matched = existingIds.Where(id => MatchesSpec(id, spec)).ToList();
                        if (matched.Count > 0)
                        {
                            foreach (var m in matched) targets.Add(m);
                        }
                        else if (!string.IsNullOrWhiteSpace(spec.CanonicalAppId))
                        {
                            targets.Add(spec.CanonicalAppId);
                        }
                    }
                    else if (IsTargetAppId(sel))
                    {
                        targets.Add(sel);
                    }
                }
            }

            if (targets.Count == 0)
            {
                return (true, 0, "Popups de agentes já estão silenciosos (nenhum app selecionado/registrado).");
            }

            // Preserve original user baseline once (never overwrite an existing backup)
            List<BackupEntry> backup = LoadBackup() ?? [];
            var existingBackedUpIds = backup.Select(b => b.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            int changed = 0;
            using var root = Registry.CurrentUser.CreateSubKey(NotificationsRootKey, writable: true);
            if (root is null)
                return (false, 0, "Não foi possível acessar as notificações do Windows.");

            foreach (var appId in targets)
            {
                try
                {
                    bool existed = root.OpenSubKey(appId, writable: false) is not null;
                    using var appKey = existed ? root.OpenSubKey(appId, writable: true) : root.CreateSubKey(appId, writable: true);
                    if (appKey is null) continue;

                    if (!existingBackedUpIds.Contains(appId))
                    {
                        var existingVal = appKey.GetValue("Enabled");
                        bool hadValue = existingVal is int;
                        int prior = existingVal is int iv ? iv : 1;
                        backup.Add(new BackupEntry(appId, hadValue, prior, CreatedKey: !existed));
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
                            if (entry.CreatedKey)
                            {
                                root.DeleteSubKeyTree(entry.AppId, throwOnMissingSubKey: false);
                                restored++;
                                continue;
                            }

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
        foreach (var spec in KnownApps)
        {
            if (MatchesSpec(lower, spec))
                return true;
        }
        return false;
    }

    private static bool MatchesSpec(string appIdLower, KnownAppSpec spec)
    {
        var lower = appIdLower.ToLowerInvariant();
        foreach (var token in spec.Tokens)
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
