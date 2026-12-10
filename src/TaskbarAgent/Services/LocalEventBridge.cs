using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using TaskbarAgent.Models;

namespace TaskbarAgent.Services;

public sealed class LocalEventBridge : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string InboxDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarAgent",
        "inbox");

    private HttpListener? _listener;
    private FileSystemWatcher? _inboxWatcher;
    private System.Threading.Timer? _inboxPollTimer;
    private readonly SemaphoreSlim _inboxDrainLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private readonly Func<IReadOnlyList<AgentSession>> _sessionsProvider;

    public int Port { get; private set; }
    public bool IsRunning { get; private set; }
    public event Action<HookEventPayload>? EventReceived;
    public event Action? OpenRequested;

    public LocalEventBridge(Func<IReadOnlyList<AgentSession>> sessionsProvider)
    {
        _sessionsProvider = sessionsProvider;
    }

    public bool Start(int port)
    {
        Stop();
        Port = port;

        StartInboxWatcher();
        _ = Task.Run(() => DrainInboxQueueAsync(purgeStale: true));

        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            IsRunning = true;
            _cts = new CancellationTokenSource();
            _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
            return true;
        }
        catch
        {
            IsRunning = false;
            _listener?.Close();
            _listener = null;
            // File-inbox watcher remains active even if localhost port is occupied/restricted
            return false;
        }
    }

    public void Stop()
    {
        IsRunning = false;
        try { _inboxPollTimer?.Dispose(); } catch { }
        _inboxPollTimer = null;
        try { _inboxWatcher?.Dispose(); } catch { }
        _inboxWatcher = null;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    private void StartInboxWatcher()
    {
        try
        {
            Directory.CreateDirectory(InboxDirectory);
            // Filter="*" avoids the Windows FSW quirk where .tmp -> .json renames can miss "*.json" filters
            _inboxWatcher = new FileSystemWatcher(InboxDirectory, "*")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            void OnInboxFsEvent(string fullPath)
            {
                if (fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    _ = Task.Run(() => DrainInboxQueueAsync(purgeStale: false));
            }
            _inboxWatcher.Created += (_, e) => OnInboxFsEvent(e.FullPath);
            _inboxWatcher.Renamed += (_, e) => OnInboxFsEvent(e.FullPath);
            _inboxWatcher.Changed += (_, e) => OnInboxFsEvent(e.FullPath);

            // Lightweight safety-net poll guarantees zero missed inbox events even if FSW drops a notification
            _inboxPollTimer = new System.Threading.Timer(
                _ => _ = Task.Run(() => DrainInboxQueueAsync(purgeStale: false)),
                null,
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromMilliseconds(1200));
        }
        catch { }
    }

    /// <summary>
    /// Drains inbox JSON files strictly in chronological filename order ({unixMs}_{guid}.json),
    /// preventing PostInvocation/Stop race conditions and discarding stale leftover files on startup.
    /// </summary>
    private async Task DrainInboxQueueAsync(bool purgeStale)
    {
        await _inboxDrainLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(InboxDirectory)) return;

            var files = Directory.GetFiles(InboxDirectory, "*.json")
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
                .ToList();

            var nowUtc = DateTime.UtcNow;
            foreach (var file in files)
            {
                try
                {
                    if (!File.Exists(file)) continue;

                    if (purgeStale)
                    {
                        var age = nowUtc - File.GetLastWriteTimeUtc(file);
                        if (age > TimeSpan.FromSeconds(45))
                        {
                            try { File.Delete(file); } catch { }
                            continue;
                        }
                    }

                    await ProcessInboxFileSequentiallyAsync(file).ConfigureAwait(false);
                }
                catch
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            _inboxDrainLock.Release();
        }
    }

    private async Task ProcessInboxFileSequentiallyAsync(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                var raw = await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(false);
                try { File.Delete(path); } catch { }

                var payload = ParseIncomingPayload(raw);
                if (payload is not null)
                    EventReceived?.Invoke(payload);
                return;
            }
            catch (IOException)
            {
                await Task.Delay(30).ConfigureAwait(false);
            }
            catch
            {
                try { File.Delete(path); } catch { }
                return;
            }
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath?.TrimEnd('/').ToLowerInvariant() ?? string.Empty;

            if (ctx.Request.HttpMethod == "GET" && (path == "/health" || path == string.Empty))
            {
                await WriteJsonAsync(ctx.Response, 200, new { ok = true, app = "TaskbarAgent", port = Port }).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path == "/sessions")
            {
                var sessions = _sessionsProvider();
                await WriteJsonAsync(ctx.Response, 200, sessions).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path == "/open")
            {
                OpenRequested?.Invoke();
                await WriteJsonAsync(ctx.Response, 200, new { opened = true }).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && (path == "/event" || path == "/hook" || path == "/notify"))
            {
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                var providerHint = ctx.Request.QueryString["provider"];
                var payload = ParseIncomingPayload(body, providerHint);
                if (payload is not null)
                {
                    EventReceived?.Invoke(payload);
                    await WriteJsonAsync(ctx.Response, 200, new { accepted = true, provider = payload.Provider, state = payload.State }).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(ctx.Response, 400, new { accepted = false, error = "Invalid JSON payload" }).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(ctx.Response, 404, new { error = "Not found" }).ConfigureAwait(false);
        }
        catch
        {
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
        }
    }

    public static HookEventPayload? ParseIncomingPayload(string rawJson, string? providerHint = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (string.IsNullOrWhiteSpace(providerHint) && TryGetString(root, "_providerHint", out var envHint))
                providerHint = envHint;

            DateTimeOffset? eventTimestamp = null;
            if (root.TryGetProperty("_eventUnixMs", out var tsProp) && tsProp.ValueKind == JsonValueKind.Number && tsProp.TryGetInt64(out var unixMs))
                eventTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);

            HookEventPayload? result = null;

            // 1. Detect Antigravity camelCase lifecycle hooks (hookEventName)
            if (TryGetString(root, "hookEventName", out var agyEvent))
            {
                result = NormalizeAntigravityHook(root, agyEvent!);
            }
            // 2. Detect native Claude Code / Gemini CLI / Codex hook payloads
            else if (TryGetString(root, "hook_event_name", out var hookEvent) || TryGetString(root, "type", out hookEvent))
            {
                result = NormalizeNativeHook(root, hookEvent!, providerHint);
            }
            else
            {
                // 3. Direct HookEventPayload JSON
                var direct = JsonSerializer.Deserialize<HookEventPayload>(rawJson, JsonOptions);
                if (direct is not null)
                {
                    if (string.IsNullOrWhiteSpace(direct.Provider) && !string.IsNullOrWhiteSpace(providerHint))
                        direct.Provider = providerHint;
                    result = direct;
                }
            }

            if (result is not null && !result.EventTimestampUtc.HasValue && eventTimestamp.HasValue)
                result.EventTimestampUtc = eventTimestamp;

            return result;
        }
        catch
        {
            // Ignore malformed JSON
        }

        return null;
    }

    private static HookEventPayload NormalizeAntigravityHook(JsonElement root, string hookEvent)
    {
        TryGetString(root, "conversationId", out var convId);
        TryGetString(root, "cwd", out var cwd);
        if (string.IsNullOrWhiteSpace(cwd) && root.TryGetProperty("workspacePaths", out var ws) && ws.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ws.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    cwd = item.GetString();
                    break;
                }
            }
        }

        TryGetString(root, "lastUserInput", out var lastInput);
        TryGetString(root, "error", out var errorMsg);
        TryGetString(root, "terminationReason", out var termReason);

        string? toolName = null;
        string? toolSummary = null;
        string? askQuestionPrompt = null;
        if (root.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
        {
            TryGetString(tc, "name", out toolName);
            if (tc.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
            {
                if (string.Equals(toolName, "update_focus", StringComparison.OrdinalIgnoreCase) &&
                    TryGetString(argsEl, "focus", out var focusText))
                {
                    toolSummary = focusText;
                }
                else if (string.Equals(toolName, "update_steps", StringComparison.OrdinalIgnoreCase) &&
                    argsEl.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var step in stepsEl.EnumerateArray())
                    {
                        if (TryGetString(step, "status", out var st) && st == "in_progress" &&
                            TryGetString(step, "title", out var stTitle))
                        {
                            toolSummary = stTitle;
                            break;
                        }
                    }
                }
                else if (string.Equals(toolName, "ask_question", StringComparison.OrdinalIgnoreCase) &&
                    argsEl.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var q in qArr.EnumerateArray())
                    {
                        if (TryGetString(q, "question", out var qText))
                        {
                            askQuestionPrompt = qText;
                            break;
                        }
                    }
                }
                else if (TryGetString(argsEl, "toolSummary", out var summary))
                    toolSummary = summary;
                else if (TryGetString(argsEl, "CommandLine", out var cmd))
                    toolSummary = cmd;
                else if (TryGetString(argsEl, "Path", out var path))
                    toolSummary = Path.GetFileName(path);
                else if (TryGetString(argsEl, "query", out var query))
                    toolSummary = query;
            }
        }

        string state;
        string headline;
        string detail;

        switch (hookEvent.Trim())
        {
            case "SessionStart":
                state = "ready";
                headline = "Pronto";
                detail = "Antigravity conectado";
                break;

            case "PreInvocation":
                state = "thinking";
                headline = "Pensando";
                detail = !string.IsNullOrWhiteSpace(lastInput) ? Truncate(lastInput, 60) : "Processando pedido...";
                break;

            case "PostToolUse":
                if (!string.IsNullOrWhiteSpace(errorMsg))
                {
                    // Mid-turn tool errors are typically self-recovered by the agent; don't cry wolf with urgent red alerts!
                    // Only a fatal Stop (terminationReason == "ERROR") triggers a red human-attention Error alert.
                    state = "working";
                    headline = "Ajustando";
                    detail = Truncate($"{FormatToolLabel(toolName)} · tentando novamente", 60);
                }
                else if (string.Equals(toolName, "ask_question", StringComparison.OrdinalIgnoreCase))
                {
                    // PostToolUse runs AFTER the user already answered ask_question — never raise a stale "Pergunta!" alert!
                    state = "thinking";
                    headline = "Pensando";
                    detail = "Processando resposta...";
                }
                else if (string.Equals(toolName, "update_focus", StringComparison.OrdinalIgnoreCase))
                {
                    state = "thinking";
                    headline = "Pensando";
                    detail = Truncate(toolSummary ?? "Processando...", 60);
                }
                else if (string.Equals(toolName, "update_steps", StringComparison.OrdinalIgnoreCase))
                {
                    state = "working";
                    headline = "Executando";
                    detail = Truncate(toolSummary ?? "Avançando etapa...", 60);
                }
                else
                {
                    state = "runningtool";
                    headline = FormatToolLabel(toolName);
                    detail = Truncate(toolSummary ?? FormatToolLabel(toolName), 60);
                }
                break;

            case "PostInvocation":
                state = "working";
                headline = "Analisando";
                detail = "Revisando resultado...";
                break;

            case "Stop":
                if (termReason == "ERROR" || !string.IsNullOrWhiteSpace(errorMsg))
                {
                    state = "error";
                    headline = "Erro";
                    detail = Truncate(errorMsg ?? "Execução falhou", 60);
                }
                else if (termReason == "USER_CANCELED")
                {
                    state = "ready";
                    headline = "Cancelado";
                    detail = "Aguardando prompt";
                }
                else
                {
                    state = "done";
                    headline = "Concluído";
                    detail = "Pronto para o próximo prompt";
                }
                break;

            default:
                state = "working";
                headline = "Trabalhando";
                detail = Truncate(lastInput ?? hookEvent, 60);
                break;
        }

        string? project = !string.IsNullOrWhiteSpace(cwd) && !cwd.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(cwd.TrimEnd('\\', '/'))
            : null;
        string shortId = !string.IsNullOrWhiteSpace(convId) && convId.Length > 12 ? convId[..12] : (convId ?? "main");

        return new HookEventPayload
        {
            SessionId = $"agy-{shortId}",
            Provider = "antigravity",
            Source = "Antigravity",
            State = state,
            Headline = headline,
            Message = detail,
            Tool = toolName,
            Project = project,
            Cwd = cwd
        };
    }

    private static HookEventPayload NormalizeNativeHook(JsonElement root, string hookEvent, string? providerHint)
    {
        var ev = hookEvent.Trim();
        TryGetString(root, "session_id", out var sessionId);
        if (string.IsNullOrWhiteSpace(sessionId))
            TryGetString(root, "thread-id", out sessionId);
        TryGetString(root, "cwd", out var cwd);
        TryGetString(root, "tool_name", out var toolName);
        TryGetString(root, "message", out var msg);
        if (string.IsNullOrWhiteSpace(msg))
            TryGetString(root, "last-assistant-message", out msg);
        if (string.IsNullOrWhiteSpace(msg))
            TryGetString(root, "prompt", out msg);
        TryGetString(root, "notification_type", out var notifType);

        string? toolDetail = ExtractClaudeToolDetail(root, toolName);

        var provider = providerHint?.ToLowerInvariant() switch
        {
            "antigravity" => "antigravity",
            "gemini" => "gemini",
            "codex" => "codex",
            "chatgpt" => "chatgpt",
            "ide" => "ide",
            _ => ev is "BeforeAgent" or "AfterAgent" or "BeforeTool" or "AfterTool" ? "gemini"
                : ev is "agent-turn-complete" ? "codex"
                : "claude"
        };

        string state;
        string headline;
        string detail;

        switch (ev)
        {
            case "UserPromptSubmit":
            case "BeforeAgent":
                state = "thinking";
                headline = "Pensando";
                detail = string.IsNullOrWhiteSpace(msg) ? "Processando..." : Truncate(msg, 56);
                break;

            case "PreToolUse":
            case "BeforeTool":
                state = "runningtool";
                headline = FormatToolLabel(toolName);
                detail = Truncate(toolDetail ?? (string.IsNullOrWhiteSpace(toolName) ? "Executando..." : $"Usando {toolName}"), 56);
                break;

            case "PostToolUse":
            case "AfterTool":
                state = "working";
                headline = "Trabalhando";
                detail = Truncate(toolDetail ?? (string.IsNullOrWhiteSpace(toolName) ? "Continuando..." : $"Analisando {toolName}"), 56);
                break;

            case "PermissionRequest":
                state = "waitinginput";
                headline = "Aprovação!";
                detail = Truncate($"Permitir {toolDetail ?? toolName ?? "ação"}?", 56);
                break;

            case "Notification":
                bool isIdle = notifType is "idle_prompt";
                bool needsInput = !isIdle && (notifType is "permission_prompt" or "elicitation_dialog"
                    || (msg?.Contains("permission", StringComparison.OrdinalIgnoreCase) ?? false)
                    || (msg?.Contains("input", StringComparison.OrdinalIgnoreCase) ?? false));
                state = needsInput ? "waitinginput" : "ready";
                headline = needsInput ? "Aprovação!" : "Pronto";
                detail = string.IsNullOrWhiteSpace(msg)
                    ? (needsInput ? "Precisa da sua confirmação" : "Aguardando prompt")
                    : Truncate(msg, 56);
                break;

            case "Stop":
            case "AfterAgent":
            case "agent-turn-complete":
                state = "done";
                headline = "Concluído";
                detail = string.IsNullOrWhiteSpace(msg) ? "Pronto para o próximo prompt" : Truncate(msg, 56);
                break;

            case "SessionStart":
                state = "ready";
                headline = "Pronto";
                detail = "Aguardando prompt";
                break;

            case "SessionEnd":
                state = "idle";
                headline = "Pronto";
                detail = "Aguardando prompt";
                break;

            default:
                state = "working";
                headline = "Trabalhando";
                detail = string.IsNullOrWhiteSpace(msg) ? ev : Truncate(msg, 56);
                break;
        }

        string? project = null;
        if (!string.IsNullOrWhiteSpace(cwd))
            project = Path.GetFileName(cwd.TrimEnd('\\', '/'));

        return new HookEventPayload
        {
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? $"{provider}-hook" : sessionId,
            Provider = provider,
            Source = provider switch
            {
                "antigravity" => "Antigravity",
                "gemini" => "Gemini CLI",
                "codex" => "Codex CLI",
                _ => "Claude Code"
            },
            State = state,
            Headline = headline,
            Message = detail,
            Tool = toolName,
            Project = project,
            Cwd = cwd
        };
    }

    private static string? ExtractClaudeToolDetail(JsonElement root, string? toolName)
    {
        if (!root.TryGetProperty("tool_input", out var ti) || ti.ValueKind != JsonValueKind.Object)
            return null;

        if (TryGetString(ti, "command", out var cmd))
            return string.IsNullOrWhiteSpace(toolName) ? cmd : $"{toolName}: {cmd}";
        if (TryGetString(ti, "file_path", out var file) || TryGetString(ti, "path", out file))
            return string.IsNullOrWhiteSpace(toolName) ? Path.GetFileName(file) : $"{toolName}: {Path.GetFileName(file)}";
        if (TryGetString(ti, "pattern", out var pat))
            return string.IsNullOrWhiteSpace(toolName) ? pat : $"{toolName}: {pat}";
        return null;
    }

    private static string FormatToolLabel(string? toolName) => (toolName ?? string.Empty).ToLowerInvariant() switch
    {
        "bash" or "run_command" or "powershell" => "Terminal",
        "edit" or "edit_file" or "write" or "write_file" => "Editando",
        "read" or "read_file" or "view_file" => "Lendo",
        "grep" or "glob" or "search_web" => "Buscando",
        "browser" => "Browser",
        "" => "Executando",
        _ => toolName!
    };

    public static void WriteInboxFallback(string rawJson)
    {
        try
        {
            Directory.CreateDirectory(InboxDirectory);
            string id = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}";
            string tmp = Path.Combine(InboxDirectory, id + ".tmp");
            string dst = Path.Combine(InboxDirectory, id + ".json");
            File.WriteAllText(tmp, rawJson, new UTF8Encoding(false));
            File.Move(tmp, dst, overwrite: true);
        }
        catch { }
    }

    public static async Task<bool> SendEventAsync(HookEventPayload payload, int port = 47821)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1200) };
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync($"http://127.0.0.1:{port}/event", content).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return true;
        }
        catch { }

        WriteInboxFallback(json);
        return false;
    }

    public static async Task<bool> SendOpenRequestAsync(int port = 47821)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
            using var resp = await client.PostAsync($"http://127.0.0.1:{port}/open", null).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> SendRawHookAsync(string rawJson, string providerHint, int port = 47821)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1200) };
            using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync($"http://127.0.0.1:{port}/hook?provider={Uri.EscapeDataString(providerHint)}", content).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return true;
        }
        catch { }

        // Fallback to inbox so sandboxed hooks never lose events
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(rawJson) as System.Text.Json.Nodes.JsonObject;
            if (node is not null)
            {
                node["_providerHint"] = providerHint;
                WriteInboxFallback(node.ToJsonString());
            }
        }
        catch { }
        return false;
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
    {
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static bool TryGetString(JsonElement obj, string name, out string? value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString();
            return !string.IsNullOrWhiteSpace(value);
        }
        value = null;
        return false;
    }

    private static string Truncate(string s, int max)
    {
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (clean.Contains("  ")) clean = clean.Replace("  ", " ");
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }

    public void Dispose() => Stop();
}
