using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using TaskbarAgent.Models;

namespace TaskbarAgent.Services;

public sealed class ChatRunnerService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _historyPath;
    private readonly ToolLauncherService _launcher;
    private readonly SessionMonitorService _sessions;
    private readonly object _lock = new();
    private List<ChatThread> _threads = [];
    private CancellationTokenSource? _activeTurnCts;

    public bool IsStreaming => _activeTurnCts is not null && !_activeTurnCts.IsCancellationRequested;
    public event Action? ThreadsChanged;

    public ChatRunnerService(SettingsService settings, ToolLauncherService launcher, SessionMonitorService sessions)
    {
        _historyPath = Path.Combine(settings.DataDirectory, "chats.json");
        _launcher = launcher;
        _sessions = sessions;
        Load();
    }

    public IReadOnlyList<ChatThread> GetThreads()
    {
        lock (_lock)
            return _threads.OrderByDescending(t => t.UpdatedAt).ToList();
    }

    public ChatThread CreateThread(ProviderKind provider, string projectPath, string projectName)
    {
        var thread = new ChatThread
        {
            Title = "Novo chat",
            Provider = provider,
            ProjectPath = projectPath,
            ProjectName = string.IsNullOrWhiteSpace(projectName) ? "Geral" : projectName,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        lock (_lock) _threads.Insert(0, thread);
        Save();
        ThreadsChanged?.Invoke();
        return thread;
    }

    public ChatThread? DeleteThread(string threadId)
    {
        ChatThread? removed;
        lock (_lock)
        {
            removed = _threads.FirstOrDefault(t => t.Id == threadId);
            if (removed is not null)
                _threads.Remove(removed);
        }
        Save();
        ThreadsChanged?.Invoke();
        return removed;
    }

    public void RestoreThread(ChatThread thread)
    {
        lock (_lock)
        {
            if (!_threads.Any(t => t.Id == thread.Id))
                _threads.Insert(0, thread);
        }
        Save();
        ThreadsChanged?.Invoke();
    }

    public void CancelActiveTurn()
    {
        try { _activeTurnCts?.Cancel(); } catch { }
    }

    public async Task SendMessageAsync(ChatThread thread, string prompt, Action? onStreamUpdate = null)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;

        CancelActiveTurn();
        var cts = new CancellationTokenSource();
        _activeTurnCts = cts;

        var userMsg = new ChatMessage { Role = "user", Content = prompt.Trim() };
        var assistantMsg = new ChatMessage { Role = "assistant", Content = string.Empty, IsStreaming = true };

        lock (_lock)
        {
            if (thread.Messages.Count == 0)
            {
                var title = prompt.Trim().Replace('\r', ' ').Replace('\n', ' ');
                thread.Title = title.Length > 34 ? title[..33] + "…" : title;
            }
            thread.Messages.Add(userMsg);
            thread.Messages.Add(assistantMsg);
            thread.UpdatedAt = DateTimeOffset.UtcNow;
        }

        Save();
        ThreadsChanged?.Invoke();
        onStreamUpdate?.Invoke();

        var cwd = (!string.IsNullOrWhiteSpace(thread.ProjectPath) && Directory.Exists(thread.ProjectPath))
            ? thread.ProjectPath
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        _sessions.UpsertChatSession(
            thread.Id,
            thread.Provider,
            thread.ProjectName,
            cwd,
            AgentState.Thinking,
            "Pensando",
            thread.ProjectName);

        try
        {
            var cliPath = ResolveExecutableForChat(thread.Provider);
            if (cliPath is null)
            {
                var provName = BrandCatalog.Get(BrandCatalog.FromCliProvider(thread.Provider)).DisplayName;
                if (thread.Provider == ProviderKind.ChatGpt)
                {
                    assistantMsg.Content = "O ChatGPT não possui CLI local nesta máquina. Abra o app em Ferramentas ou troque para outro CLI instalado.";
                    assistantMsg.IsError = true;
                    assistantMsg.IsStreaming = false;
                    _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Ready, "Pronto", thread.ProjectName);
                }
                else
                {
                    assistantMsg.Content = $"{provName} não foi encontrado no PATH. Verifique a instalação ou selecione outro CLI disponível acima.";
                    assistantMsg.IsError = true;
                    assistantMsg.IsStreaming = false;
                    _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Error, "CLI ausente", provName);
                }
                Save();
                ThreadsChanged?.Invoke();
                onStreamUpdate?.Invoke();
                return;
            }

            bool usedResume = !string.IsNullOrWhiteSpace(thread.ProviderSessionId);
            var psi = BuildCliStartInfo(thread.Provider, cliPath, prompt.Trim(), cwd, thread.ProviderSessionId);
            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

            var textChunks = new StringBuilder();
            var rawFallback = new StringBuilder();
            var stderrBuf = new StringBuilder();
            bool parsedAnyJson = false;
            string? finalResultText = null;

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                var line = e.Data.Trim();
                if (string.IsNullOrEmpty(line)) return;

                if (line.StartsWith('{') && TryHandleStreamJsonLine(
                    line, thread, cwd, textChunks, ref finalResultText))
                {
                    parsedAnyJson = true;
                    var current = textChunks.Length > 0 ? textChunks.ToString().TrimEnd() : (finalResultText ?? string.Empty);
                    if (!string.IsNullOrEmpty(current))
                        assistantMsg.Content = current;
                    onStreamUpdate?.Invoke();
                    return;
                }

                // Plain-text fallback for non-JSON CLI output
                rawFallback.AppendLine(e.Data);
                if (!parsedAnyJson)
                {
                    assistantMsg.Content = rawFallback.ToString().TrimEnd();
                    _sessions.UpsertChatSession(
                        thread.Id,
                        thread.Provider,
                        thread.ProjectName,
                        cwd,
                        AgentState.Working,
                        "Respondendo",
                        Truncate(line, 52));
                    onStreamUpdate?.Invoke();
                }
            };

            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                stderrBuf.AppendLine(e.Data);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.StandardInput.Close();

            using var reg = cts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);

            assistantMsg.IsStreaming = false;
            var finalOut = parsedAnyJson
                ? (textChunks.Length > 0 ? textChunks.ToString().Trim() : (finalResultText?.Trim() ?? string.Empty))
                : rawFallback.ToString().Trim();
            var finalErr = stderrBuf.ToString().Trim();

            if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(finalOut))
            {
                // Clear stale session id if --resume failed so next turn recovers cleanly
                if (usedResume)
                    thread.ProviderSessionId = null;

                assistantMsg.IsError = true;
                assistantMsg.Content = string.IsNullOrWhiteSpace(finalErr)
                    ? $"{thread.Provider} retornou código {proc.ExitCode}."
                    : finalErr;
                _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Error, "Erro", thread.ProjectName);
            }
            else
            {
                assistantMsg.Content = string.IsNullOrWhiteSpace(finalOut) ? "(Sem resposta)" : finalOut;
                _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Done, "Concluído", thread.ProjectName);
            }
        }
        catch (OperationCanceledException)
        {
            assistantMsg.IsStreaming = false;
            if (string.IsNullOrWhiteSpace(assistantMsg.Content))
                assistantMsg.Content = "(Cancelado)";
            _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Ready, "Pronto", thread.ProjectName);
        }
        catch (Exception ex)
        {
            assistantMsg.IsStreaming = false;
            assistantMsg.IsError = true;
            assistantMsg.Content = $"Erro: {ex.Message}";
            _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Error, "Erro", thread.ProjectName);
        }
        finally
        {
            if (ReferenceEquals(_activeTurnCts, cts))
                _activeTurnCts = null;
            cts.Dispose();
            thread.UpdatedAt = DateTimeOffset.UtcNow;
            Save();
            ThreadsChanged?.Invoke();
            onStreamUpdate?.Invoke();
        }
    }

    private bool TryHandleStreamJsonLine(
        string line,
        ChatThread thread,
        string cwd,
        StringBuilder textChunks,
        ref string? finalResultText)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            // Capture provider session/thread ID for multi-turn continuity (--resume)
            if (TryGetString(root, "session_id", out var sid) || TryGetString(root, "thread_id", out sid))
            {
                if (!string.IsNullOrWhiteSpace(sid))
                    thread.ProviderSessionId = sid;
            }

            TryGetString(root, "type", out var evType);

            switch (evType)
            {
                case "system":
                    return true;

                case "assistant":
                    if (root.TryGetProperty("message", out var msgEl) &&
                        msgEl.TryGetProperty("content", out var contentArr) &&
                        contentArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in contentArr.EnumerateArray())
                        {
                            TryGetString(block, "type", out var bType);
                            if (bType == "text" && TryGetString(block, "text", out var txt) && !string.IsNullOrEmpty(txt))
                            {
                                if (textChunks.Length > 0) textChunks.AppendLine();
                                textChunks.Append(txt);
                                _sessions.UpsertChatSession(
                                    thread.Id, thread.Provider, thread.ProjectName, cwd,
                                    AgentState.Working, "Respondendo", Truncate(txt, 52));
                            }
                            else if (bType == "tool_use" && TryGetString(block, "name", out var toolName))
                            {
                                string toolInfo = ExtractToolPreview(block, toolName!);
                                _sessions.UpsertChatSession(
                                    thread.Id, thread.Provider, thread.ProjectName, cwd,
                                    AgentState.RunningTool, FormatToolVerb(toolName!), Truncate(toolInfo, 52));
                            }
                        }
                    }
                    return true;

                case "stream_event":
                    if (root.TryGetProperty("event", out var inner) &&
                        inner.TryGetProperty("delta", out var delta) &&
                        TryGetString(delta, "text", out var deltaText) &&
                        !string.IsNullOrEmpty(deltaText))
                    {
                        textChunks.Append(deltaText);
                        _sessions.UpsertChatSession(
                            thread.Id, thread.Provider, thread.ProjectName, cwd,
                            AgentState.Working, "Respondendo", Truncate(textChunks.ToString(), 52));
                    }
                    return true;

                case "message":
                    // Gemini CLI stream-json message chunk
                    if (TryGetString(root, "role", out var role) && role == "assistant" &&
                        TryGetString(root, "content", out var gemContent) && !string.IsNullOrEmpty(gemContent))
                    {
                        textChunks.Append(gemContent);
                        _sessions.UpsertChatSession(
                            thread.Id, thread.Provider, thread.ProjectName, cwd,
                            AgentState.Working, "Respondendo", Truncate(gemContent, 52));
                    }
                    return true;

                case "tool_use":
                    if (TryGetString(root, "tool_name", out var gemTool) || TryGetString(root, "name", out gemTool))
                    {
                        _sessions.UpsertChatSession(
                            thread.Id, thread.Provider, thread.ProjectName, cwd,
                            AgentState.RunningTool, FormatToolVerb(gemTool!), gemTool!);
                    }
                    return true;

                case "item.completed":
                case "item.started":
                    // Codex CLI exec --json events
                    if (root.TryGetProperty("item", out var itemEl))
                    {
                        TryGetString(itemEl, "type", out var iType);
                        if (iType == "agent_message" && TryGetString(itemEl, "text", out var codexText) && !string.IsNullOrEmpty(codexText))
                        {
                            if (textChunks.Length > 0) textChunks.AppendLine();
                            textChunks.Append(codexText);
                        }
                        else if (iType == "command_execution" && TryGetString(itemEl, "command", out var codexCmd))
                        {
                            _sessions.UpsertChatSession(
                                thread.Id, thread.Provider, thread.ProjectName, cwd,
                                AgentState.RunningTool, "Terminal", Truncate(codexCmd!, 52));
                        }
                    }
                    return true;

                case "result":
                    if (TryGetString(root, "result", out var resText) && !string.IsNullOrWhiteSpace(resText))
                        finalResultText = resText;
                    else if (TryGetString(root, "response", out var respText) && !string.IsNullOrWhiteSpace(respText))
                        finalResultText = respText;
                    return true;

                default:
                    // Valid JSON stream metadata line (e.g. user/tool_result/thread.started)
                    return !string.IsNullOrWhiteSpace(evType);
            }
        }
        catch
        {
            return false;
        }
    }

    private string? ResolveExecutableForChat(ProviderKind provider)
    {
        return provider switch
        {
            ProviderKind.Claude => _launcher.ResolveCliPath(ProviderKind.Claude),
            ProviderKind.Gemini or ProviderKind.Antigravity => _launcher.ResolveCliPath(ProviderKind.Gemini),
            ProviderKind.Codex => _launcher.ResolveCliPath(ProviderKind.Codex),
            ProviderKind.ChatGpt => _launcher.ResolveCliPath(ProviderKind.Codex),
            _ => _launcher.ResolveCliPath(ProviderKind.Claude) ?? _launcher.ResolveCliPath(ProviderKind.Gemini)
        };
    }

    private static ProcessStartInfo BuildCliStartInfo(
        ProviderKind provider,
        string cliPath,
        string prompt,
        string cwd,
        string? resumeSessionId)
    {
        var ext = Path.GetExtension(cliPath).ToLowerInvariant();
        string fileName;
        var args = new List<string>();

        if (ext == ".ps1")
        {
            fileName = ToolLauncherService.ResolveCommand("pwsh") ?? "powershell.exe";
            args.AddRange(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", cliPath]);
        }
        else if (ext is ".cmd" or ".bat")
        {
            fileName = "cmd.exe";
            args.AddRange(["/c", cliPath]);
        }
        else
        {
            fileName = cliPath;
        }

        switch (provider)
        {
            case ProviderKind.Claude:
                args.Add("-p");
                args.Add(prompt);
                args.Add("--output-format");
                args.Add("stream-json");
                args.Add("--verbose");
                if (!string.IsNullOrWhiteSpace(resumeSessionId))
                {
                    args.Add("--resume");
                    args.Add(resumeSessionId);
                }
                break;

            case ProviderKind.Gemini:
            case ProviderKind.Antigravity:
                args.Add("-p");
                args.Add(prompt);
                args.Add("--output-format");
                args.Add("stream-json");
                if (!string.IsNullOrWhiteSpace(resumeSessionId))
                {
                    args.Add("--resume");
                    args.Add(resumeSessionId);
                }
                break;

            case ProviderKind.Codex:
            case ProviderKind.ChatGpt:
                args.Add("exec");
                if (!string.IsNullOrWhiteSpace(resumeSessionId))
                {
                    args.Add("resume");
                    args.Add(resumeSessionId);
                }
                args.Add("--json");
                args.Add(prompt);
                break;
        }

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var a in args)
            psi.ArgumentList.Add(a);

        return psi;
    }

    private static string ExtractToolPreview(JsonElement block, string toolName)
    {
        if (block.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(inp, "command", out var cmd)) return $"{toolName}: {cmd}";
            if (TryGetString(inp, "file_path", out var file) || TryGetString(inp, "path", out file))
                return $"{toolName}: {Path.GetFileName(file)}";
            if (TryGetString(inp, "pattern", out var pat)) return $"{toolName}: {pat}";
        }
        return toolName;
    }

    private static string FormatToolVerb(string toolName) => toolName.ToLowerInvariant() switch
    {
        "bash" or "run_command" or "powershell" => "Terminal",
        "edit" or "write" or "edit_file" or "write_file" => "Editando",
        "read" or "read_file" => "Lendo",
        "grep" or "glob" => "Buscando",
        _ => toolName
    };

    private static bool TryGetString(JsonElement obj, string name, out string? value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString();
            return true;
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

    private void Load()
    {
        try
        {
            if (File.Exists(_historyPath))
            {
                var loaded = JsonSerializer.Deserialize<List<ChatThread>>(File.ReadAllText(_historyPath), JsonOptions);
                if (loaded is not null)
                    _threads = loaded;
            }
        }
        catch
        {
            _threads = [];
        }
    }

    private void Save()
    {
        try
        {
            lock (_lock)
            {
                var dir = Path.GetDirectoryName(_historyPath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(_historyPath, JsonSerializer.Serialize(_threads.Take(30).ToList(), JsonOptions));
            }
        }
        catch { }
    }
}
