using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskbarAgent.Services;

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string? DownloadUrl,
    string? ReleasePageUrl,
    string? Summary,
    bool IsGitRepoUpdate = false,
    string? GitRepoRoot = null,
    string? ChecksumsUrl = null,
    string? AssetFileName = null);

/// <summary>
/// Lightweight, zero-dependency auto-updater supporting both official GitHub Releases (portable .zip)
/// and local Git checkouts (fast-forward pull + Release rebuild). Silent background checks at most once every 6h.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private const string RepoSlug = "schaderafa/taskbar-agent";
    private const string ReleasesApiUrl = $"https://api.github.com/repos/{RepoSlug}/releases/latest";
    private const string MainCommitApiUrl = $"https://api.github.com/repos/{RepoSlug}/commits/main";
    private const string RepoReleasesPage = $"https://github.com/{RepoSlug}/releases";

    private readonly SettingsService _settings;
    private readonly HttpClient _http;
    private bool _disposed;

    public UpdateCheckResult? LatestResult { get; private set; }
    public event Action<UpdateCheckResult>? UpdateAvailabilityChanged;

    public static string CurrentVersionString
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver is null ? "1.2.0" : $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    public UpdateService(SettingsService settings)
    {
        _settings = settings;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"TaskbarAgent/{CurrentVersionString}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool force = false, CancellationToken ct = default)
    {
        var current = CurrentVersionString;

        if (!force)
        {
            if (!_settings.Current.AutoCheckUpdates)
                return new UpdateCheckResult(false, current, current, null, RepoReleasesPage, "Verificação automática desativada.");

            if (DateTimeOffset.UtcNow - _settings.Current.LastUpdateCheckUtc < TimeSpan.FromHours(6) && LatestResult is not null)
                return LatestResult;
        }

        try
        {
            // 1. Prefer official GitHub Releases (works for all public users without git/.NET SDK)
            using var resp = await _http.GetAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? current : current;
                var latestClean = tag.TrimStart('v', 'V');
                var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : RepoReleasesPage;
                var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : tag;

                string? zipUrl = null;
                string? zipName = null;
                string? checksumsUrl = null;
                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        var assetName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                        var dlUrl = asset.TryGetProperty("browser_download_url", out var dl) ? dl.GetString() : null;
                        if (!IsTrustedGitHubDownloadUrl(dlUrl)) continue;

                        if (assetName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            checksumsUrl = dlUrl;
                        }
                        else if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            if (zipUrl is null || assetName.Contains("win", StringComparison.OrdinalIgnoreCase))
                            {
                                zipUrl = dlUrl;
                                zipName = assetName;
                            }
                        }
                    }
                }

                bool newer = IsNewerSemanticVersion(current, latestClean);
                var safeReleaseUrl = IsTrustedGitHubDownloadUrl(htmlUrl) ? htmlUrl : RepoReleasesPage;
                var result = new UpdateCheckResult(
                    newer,
                    current,
                    latestClean,
                    zipUrl,
                    safeReleaseUrl,
                    newer ? $"Nova versão v{latestClean} ({name})" : $"Atualizado (v{current})",
                    ChecksumsUrl: checksumsUrl,
                    AssetFileName: zipName);

                RecordCheckResult(result);
                return result;
            }

            // 2. Fallback for developers running directly from a local git clone before a GitHub Release is tagged
            var repoRoot = FindParentGitRepo(AppContext.BaseDirectory);
            if (repoRoot is not null)
            {
                var gitResult = await CheckGitMainHeadAsync(repoRoot, current, ct).ConfigureAwait(false);
                if (gitResult is not null)
                {
                    RecordCheckResult(gitResult);
                    return gitResult;
                }
            }

            var fallback = new UpdateCheckResult(false, current, current, null, RepoReleasesPage, $"Atualizado (v{current})");
            RecordCheckResult(fallback);
            return fallback;
        }
        catch
        {
            return new UpdateCheckResult(false, current, current, null, RepoReleasesPage, "Sem conexão para verificar atualizações.");
        }
    }

    public async Task<(bool Started, string Message)> ApplyUpdateAndRestartAsync(UpdateCheckResult info, CancellationToken ct = default)
    {
        if (!info.UpdateAvailable)
            return (false, "Você já está na versão mais recente.");

        var currentPid = Environment.ProcessId;
        var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TaskbarAgent.exe");
        var appDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        var updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TaskbarAgent",
            "updates");
        Directory.CreateDirectory(updatesDir);

        // Mode A: Official GitHub Release ZIP download + SHA-256 verification + Zip-Slip guard + atomic swap
        if (!string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            if (!IsTrustedGitHubDownloadUrl(info.DownloadUrl))
                return (false, "URL de atualização bloqueada por política de segurança.");

            try
            {
                var safeVer = SanitizePathSegment(info.LatestVersion);
                var zipPath = Path.Combine(updatesDir, $"TaskbarAgent_{safeVer}.zip");
                var stageDir = Path.Combine(updatesDir, $"stage_{safeVer}");
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);

                using (var dlResp = await _http.GetAsync(info.DownloadUrl, ct).ConfigureAwait(false))
                {
                    dlResp.EnsureSuccessStatusCode();
                    await using var fs = File.Create(zipPath);
                    await dlResp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
                }

                // Verify SHA-256 integrity against official release SHA256SUMS.txt when available
                if (!string.IsNullOrWhiteSpace(info.ChecksumsUrl) && IsTrustedGitHubDownloadUrl(info.ChecksumsUrl))
                {
                    var sumsBody = await _http.GetStringAsync(info.ChecksumsUrl, ct).ConfigureAwait(false);
                    var targetFile = string.IsNullOrWhiteSpace(info.AssetFileName) ? "TaskbarAgent-win-x64.zip" : info.AssetFileName;
                    var expectedHash = ParseExpectedSha256(sumsBody, targetFile);
                    if (!string.IsNullOrWhiteSpace(expectedHash))
                    {
                        var actualHash = ComputeFileSha256(zipPath);
                        if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(zipPath); } catch { }
                            return (false, "Verificação SHA-256 falhou; atualização abortada por segurança.");
                        }
                    }
                }

                ExtractZipSafely(zipPath, stageDir);

                // Support zip archives that contain either root files or a single nested folder
                var sourceDir = stageDir;
                if (!File.Exists(Path.Combine(sourceDir, "TaskbarAgent.exe")))
                {
                    var nested = Directory.GetFiles(stageDir, "TaskbarAgent.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (nested is not null)
                        sourceDir = Path.GetDirectoryName(nested)!;
                }

                if (!File.Exists(Path.Combine(sourceDir, "TaskbarAgent.exe")))
                    return (false, "Pacote de atualização inválido (TaskbarAgent.exe ausente).");

                var autoWakeLock = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TaskbarAgent",
                    "autowake.lock");
                var scriptPath = Path.Combine(updatesDir, "apply-update.cmd");
                var script = $"""
                    @echo off
                    setlocal
                    echo updating>"%LOCALAPPDATA%\TaskbarAgent\autowake.lock"
                    :waitloop
                    tasklist /FI "PID eq {currentPid}" 2>nul | find "{currentPid}" >nul
                    if not errorlevel 1 (
                        timeout /t 1 /nobreak >nul
                        goto waitloop
                    )
                    xcopy /E /Y /I /Q "{sourceDir}\*" "{appDir}\" >nul
                    del /Q "{autoWakeLock}" 2>nul
                    start "" "{exePath}"
                    rmdir /S /Q "{stageDir}" 2>nul
                    del /Q "{zipPath}" 2>nul
                    """;
                File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

                Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                return (true, $"Atualizando para v{info.LatestVersion}...");
            }
            catch (Exception ex)
            {
                return (false, $"Falha ao baixar atualização: {ex.Message}");
            }
        }

        // Mode B: Local Git checkout update (git pull --ff-only + dotnet build Release + relaunch)
        if (info.IsGitRepoUpdate && !string.IsNullOrWhiteSpace(info.GitRepoRoot))
        {
            try
            {
                var scriptPath = Path.Combine(updatesDir, "apply-git-update.cmd");
                var script = $"""
                    @echo off
                    setlocal
                    echo updating>"%LOCALAPPDATA%\TaskbarAgent\autowake.lock"
                    :waitloop
                    tasklist /FI "PID eq {currentPid}" 2>nul | find "{currentPid}" >nul
                    if not errorlevel 1 (
                        timeout /t 1 /nobreak >nul
                        goto waitloop
                    )
                    git -C "{info.GitRepoRoot}" pull --ff-only origin main
                    dotnet build "{info.GitRepoRoot}\TaskbarAgent.sln" -c Release --nologo
                    del /Q "%LOCALAPPDATA%\TaskbarAgent\autowake.lock" 2>nul
                    start "" "{exePath}"
                    """;
                File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

                Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                return (true, $"Atualizando código ({info.LatestVersion}) e reiniciando...");
            }
            catch (Exception ex)
            {
                return (false, $"Falha ao atualizar via Git: {ex.Message}");
            }
        }

        // Fallback: open releases page cleanly
        if (!string.IsNullOrWhiteSpace(info.ReleasePageUrl))
        {
            try
            {
                Process.Start(new ProcessStartInfo(info.ReleasePageUrl) { UseShellExecute = true });
                return (true, "Abrindo página da nova versão no GitHub.");
            }
            catch { }
        }

        return (false, "Pacote de atualização indisponível.");
    }

    public static bool IsNewerSemanticVersion(string currentRaw, string latestRaw)
    {
        var curClean = NormalizeVersion(currentRaw);
        var latClean = NormalizeVersion(latestRaw);
        if (Version.TryParse(curClean, out var curVer) && Version.TryParse(latClean, out var latVer))
            return latVer > curVer;
        return !string.Equals(curClean, latClean, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<UpdateCheckResult?> CheckGitMainHeadAsync(string repoRoot, string currentVersion, CancellationToken ct)
    {
        try
        {
            var localSha = RunGitQuick(repoRoot, "rev-parse HEAD");
            if (string.IsNullOrWhiteSpace(localSha)) return null;

            using var resp = await _http.GetAsync(MainCommitApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var remoteSha = doc.RootElement.TryGetProperty("sha", out var shaEl) ? shaEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(remoteSha)) return null;

            bool differs = !remoteSha.StartsWith(localSha.Trim(), StringComparison.OrdinalIgnoreCase);
            // Only flag as an available update if remote commit is NOT already an ancestor of local HEAD
            bool hasRemoteUpdate = differs && !IsGitAncestor(repoRoot, remoteSha);
            var shortRemote = remoteSha.Length >= 7 ? remoteSha[..7] : remoteSha;

            return new UpdateCheckResult(
                hasRemoteUpdate,
                currentVersion,
                hasRemoteUpdate ? shortRemote : currentVersion,
                null,
                $"https://github.com/{RepoSlug}/commits/main",
                hasRemoteUpdate ? $"Nova atualização em main ({shortRemote})" : $"Atualizado (v{currentVersion})",
                IsGitRepoUpdate: true,
                GitRepoRoot: repoRoot);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindParentGitRepo(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(startDir);
            for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
                    return dir.FullName;
            }
        }
        catch { }
        return null;
    }

    private static string? RunGitQuick(string repoRoot, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("git", $"-C \"{repoRoot}\" {arguments}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(2000);
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsGitAncestor(string repoRoot, string commitSha)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("git", $"-C \"{repoRoot}\" merge-base --is-ancestor {commitSha} HEAD")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return false;
            proc.WaitForExit(2000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeVersion(string raw)
    {
        var trimmed = raw.Trim().TrimStart('v', 'V');
        int dash = trimmed.IndexOf('-');
        if (dash > 0) trimmed = trimmed[..dash];
        return trimmed;
    }

    private void RecordCheckResult(UpdateCheckResult result)
    {
        LatestResult = result;
        _settings.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        _settings.Save(notify: false);
        UpdateAvailabilityChanged?.Invoke(result);
    }

    public static bool IsTrustedGitHubDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "github.com"
            || host == "objects.githubusercontent.com"
            || host == "release-assets.githubusercontent.com"
            || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static string SanitizePathSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "latest";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
                sb.Append(ch);
        }
        var clean = sb.ToString().Trim('.');
        return string.IsNullOrWhiteSpace(clean) ? "latest" : clean;
    }

    private static string? ParseExpectedSha256(string checksumsText, string fileName)
    {
        foreach (var line in checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[^1].TrimStart('*').Equals(fileName, StringComparison.OrdinalIgnoreCase) && parts[0].Length == 64)
                return parts[0];
        }
        return null;
    }

    private static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Entrada ZIP bloqueada por proteção contra path traversal.");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                entry.ExtractToFile(targetPath, overwrite: true);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
