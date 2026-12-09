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

    private HttpListener? _listener;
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
            return false;
        }
    }

    public void Stop()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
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
                using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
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

            // Detect native Claude Code / Gemini CLI / Codex hook payloads first
            if (TryGetString(root, "hook_event_name", out var hookEvent) || TryGetString(root, "type", out hookEvent))
            {
                return NormalizeNativeHook(root, hookEvent!, providerHint);
            }

            var direct = JsonSerializer.Deserialize<HookEventPayload>(rawJson, JsonOptions);
            if (direct is not null)
            {
                if (string.IsNullOrWhiteSpace(direct.Provider) && !string.IsNullOrWhiteSpace(providerHint))
                    direct.Provider = providerHint;
                return direct;
            }
        }
        catch
        {
            // Not JSON
        }

        return null;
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

        var provider = providerHint?.ToLowerInvariant() switch
        {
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
                headline = string.IsNullOrWhiteSpace(toolName) ? "Trabalhando" : toolName;
                detail = string.IsNullOrWhiteSpace(toolName) ? "Executando..." : $"Usando {toolName}";
                break;

            case "PostToolUse":
            case "AfterTool":
                state = "working";
                headline = "Trabalhando";
                detail = string.IsNullOrWhiteSpace(toolName) ? "Continuando..." : toolName;
                break;

            case "Notification":
                bool needsInput = notifType is "permission_prompt" or "elicitation_dialog" or "idle_prompt"
                    || (msg?.Contains("permission", StringComparison.OrdinalIgnoreCase) ?? false)
                    || (msg?.Contains("input", StringComparison.OrdinalIgnoreCase) ?? false);
                state = needsInput ? "waitinginput" : "ready";
                headline = needsInput ? "Aguardando" : "Aviso";
                detail = string.IsNullOrWhiteSpace(msg) ? "Precisa da sua resposta" : Truncate(msg, 56);
                break;

            case "Stop":
            case "AfterAgent":
            case "agent-turn-complete":
                state = "done";
                headline = "Pronto";
                detail = string.IsNullOrWhiteSpace(msg) ? "Aguardando prompt" : Truncate(msg, 56);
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

    public static async Task<bool> SendEventAsync(HookEventPayload payload, int port = 47821)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1200) };
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync($"http://127.0.0.1:{port}/event", content).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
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
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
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
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }

    public void Dispose() => Stop();
}
