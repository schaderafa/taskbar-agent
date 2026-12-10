using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskbarAgent.Hook;

internal static class Program
{
    private const string MainAppMutexName = "Local\\TaskbarAgent_SingleInstance_v1";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions CleanJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarAgent");

    private static readonly string InboxDir = Path.Combine(DataDir, "inbox");

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Utf8NoBom; } catch { }
        string provider = GetArg(args, "--hook") ?? GetArg(args, "--source") ?? string.Empty;
        string ev = GetArg(args, "--event") ?? string.Empty;

        try
        {
            if (HasFlag(args, "--run"))
            {
                int idx = Array.FindIndex(args, a => a.Equals("--run", StringComparison.OrdinalIgnoreCase));
                return HandleRunCommand(args[(idx + 1)..]);
            }

            if (HasFlag(args, "--notify"))
            {
                WriteInboxJson(JsonSerializer.Serialize(new
                {
                    provider = GetArg(args, "--provider") ?? "ide",
                    state = GetArg(args, "--state") ?? "ready",
                    headline = GetArg(args, "--headline"),
                    message = GetArg(args, "--message") ?? "Aguardando prompt",
                    project = GetArg(args, "--project") ?? Path.GetFileName(Environment.CurrentDirectory.TrimEnd('\\', '/')),
                    cwd = GetArg(args, "--cwd") ?? Environment.CurrentDirectory,
                    sessionId = GetArg(args, "--session")
                }));
                return 0;
            }

            if (string.IsNullOrWhiteSpace(provider))
                provider = "claude";

            string stdinText = string.Empty;
            if (Console.IsInputRedirected)
            {
                try
                {
                    // Always decode redirected hook stdin as UTF-8 (avoids Windows OEM CP850 mojibake like "tá" -> "t├í")
                    using var stdinStream = Console.OpenStandardInput();
                    using var reader = new StreamReader(stdinStream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                    stdinText = reader.ReadToEnd();
                }
                catch { }
            }

            string rawPayload = stdinText;
            if (string.IsNullOrWhiteSpace(rawPayload) && args.Length > 0)
            {
                // Codex CLI passes JSON payload as final CLI argument
                string last = args[^1];
                if (last.TrimStart().StartsWith('{'))
                    rawPayload = last;
            }

            // Wrap raw hook JSON with provider/event hints so LocalEventBridge normalizes everything identically
            JsonObject envelope;
            if (!string.IsNullOrWhiteSpace(rawPayload))
            {
                try
                {
                    envelope = JsonNode.Parse(rawPayload) as JsonObject ?? new JsonObject();
                }
                catch
                {
                    envelope = new JsonObject();
                }
            }
            else
            {
                envelope = new JsonObject();
            }

            envelope["_providerHint"] = provider;
            envelope["_eventUnixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!string.IsNullOrWhiteSpace(ev))
            {
                if (envelope["hookEventName"] is null && envelope["hook_event_name"] is null && envelope["type"] is null)
                {
                    envelope[provider.Equals("antigravity", StringComparison.OrdinalIgnoreCase) ? "hookEventName" : "hook_event_name"] = ev;
                }
            }

            WriteInboxJson(envelope.ToJsonString(CleanJsonOptions));

            string effectiveEvent = ev;
            if (string.IsNullOrWhiteSpace(effectiveEvent))
            {
                effectiveEvent = envelope["hookEventName"]?.GetValue<string>()
                    ?? envelope["hook_event_name"]?.GetValue<string>()
                    ?? string.Empty;
            }

            // Auto-wake TaskbarAgent.exe silently when an agent becomes active (zero RAM when idle!)
            TryAutoWakeMainApp(effectiveEvent);

            // Antigravity requires strict JSON stdout contract
            if (provider.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(effectiveEvent.Equals("Stop", StringComparison.OrdinalIgnoreCase)
                    ? "{\"decision\":\"stop\"}"
                    : "{}");
            }

            return 0;
        }
        catch
        {
            // Never disrupt any CLI or IDE hook workflow
            if (provider.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(ev.Equals("Stop", StringComparison.OrdinalIgnoreCase)
                    ? "{\"decision\":\"stop\"}"
                    : "{}");
            }
            return 0;
        }
    }

    private static int HandleRunCommand(string[] cmdArgs)
    {
        if (cmdArgs.Length == 0)
        {
            Console.Error.WriteLine("Uso: TaskbarAgent.Hook --run <comando> [args...]");
            return 1;
        }

        string exe = cmdArgs[0];
        string display = string.Join(" ", cmdArgs);
        string cwd = Environment.CurrentDirectory;
        string project = Path.GetFileName(cwd.TrimEnd('\\', '/'));
        string sessionId = $"term-{Environment.ProcessId}";
        var sw = Stopwatch.StartNew();

        WriteInboxJson(JsonSerializer.Serialize(new
        {
            sessionId,
            provider = "ide",
            source = "Terminal",
            state = "runningtool",
            headline = "Rodando",
            message = Truncate(display, 64),
            tool = exe,
            project,
            cwd,
            pid = Environment.ProcessId
        }));

        var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
        for (int i = 1; i < cmdArgs.Length; i++)
            psi.ArgumentList.Add(cmdArgs[i]);

        using var proc = Process.Start(psi);
        if (proc is null) return 1;
        proc.WaitForExit();
        sw.Stop();

        bool ok = proc.ExitCode == 0;
        WriteInboxJson(JsonSerializer.Serialize(new
        {
            sessionId,
            provider = "ide",
            source = "Terminal",
            state = ok ? "done" : "error",
            headline = ok ? "Concluído" : $"Erro ({proc.ExitCode})",
            message = Truncate($"{display} ({sw.Elapsed.TotalSeconds:F1}s)", 64),
            project,
            cwd,
            pid = Environment.ProcessId
        }));

        return proc.ExitCode;
    }

    private static void WriteInboxJson(string json)
    {
        Directory.CreateDirectory(InboxDir);

        // Keep inbox bounded if main UI app is not currently running
        try
        {
            var existing = Directory.GetFiles(InboxDir, "*.json");
            if (existing.Length > 25)
            {
                foreach (var old in existing.OrderBy(File.GetCreationTimeUtc).Take(existing.Length - 20))
                {
                    try { File.Delete(old); } catch { }
                }
            }
        }
        catch { }

        string id = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}";
        string tmp = Path.Combine(InboxDir, id + ".tmp");
        string finalPath = Path.Combine(InboxDir, id + ".json");
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, finalPath, overwrite: true);
    }

    private static void TryAutoWakeMainApp(string eventName)
    {
        try
        {
            if (string.Equals(Environment.GetEnvironmentVariable("TASKBARAGENT_NO_AUTOWAKE"), "1", StringComparison.Ordinal))
                return;

            // Never wake the UI app when a session is just ending
            if (eventName.Equals("SessionEnd", StringComparison.OrdinalIgnoreCase)
                || eventName.Equals("Stop", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Fast-path (<0.3ms): already running?
            if (Mutex.TryOpenExisting(MainAppMutexName, out var existing))
            {
                existing.Dispose();
                return;
            }

            // Respect user's saved AutoLaunchWithAgent preference (defaults to true)
            var settingsPath = Path.Combine(DataDir, "settings.json");
            if (File.Exists(settingsPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath, Utf8NoBom));
                    if (doc.RootElement.TryGetProperty("AutoLaunchWithAgent", out var autoEl)
                        && autoEl.ValueKind == JsonValueKind.False)
                    {
                        return;
                    }
                }
                catch { }
            }

            // Debounce rapid hook bursts so we never spawn duplicate instances
            Directory.CreateDirectory(DataDir);
            var lockPath = Path.Combine(DataDir, "autowake.lock");
            if (File.Exists(lockPath))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath);
                if (age < TimeSpan.FromSeconds(25))
                    return;
            }

            var mainExe = Path.Combine(AppContext.BaseDirectory, "TaskbarAgent.exe");
            if (!File.Exists(mainExe)) return;

            File.WriteAllText(lockPath, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), Utf8NoBom);

            Process.Start(new ProcessStartInfo(mainExe)
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch { }
    }

    private static string Truncate(string s, int max)
    {
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }

    private static bool HasFlag(string[] args, string flag)
        => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
