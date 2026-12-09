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

    public void DeleteThread(string threadId)
    {
        lock (_lock) _threads.RemoveAll(t => t.Id == threadId);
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
                if (thread.Provider == ProviderKind.ChatGpt)
                {
                    assistantMsg.Content = "ChatGPT não possui CLI local aqui. Clique em 'Abrir App' acima ou troque para Claude / Gemini.";
                    assistantMsg.IsStreaming = false;
                    _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Ready, "Pronto", thread.ProjectName);
                }
                else
                {
                    assistantMsg.Content = $"{thread.Provider} CLI não encontrado no PATH. Troque para um CLI instalado (Claude ou Gemini).";
                    assistantMsg.IsError = true;
                    assistantMsg.IsStreaming = false;
                    _sessions.UpsertChatSession(thread.Id, thread.Provider, thread.ProjectName, cwd, AgentState.Error, "CLI ausente", thread.Provider.ToString());
                }
                Save();
                ThreadsChanged?.Invoke();
                onStreamUpdate?.Invoke();
                return;
            }

            var psi = BuildCliStartInfo(thread.Provider, cliPath, prompt.Trim(), cwd);
            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var stdoutBuf = new StringBuilder();
            var stderrBuf = new StringBuilder();

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                stdoutBuf.AppendLine(e.Data);
                assistantMsg.Content = stdoutBuf.ToString().TrimEnd();
                var preview = e.Data.Trim();
                if (!string.IsNullOrWhiteSpace(preview))
                {
                    _sessions.UpsertChatSession(
                        thread.Id,
                        thread.Provider,
                        thread.ProjectName,
                        cwd,
                        AgentState.Working,
                        "Respondendo",
                        preview.Length > 52 ? preview[..51] + "…" : preview);
                }
                onStreamUpdate?.Invoke();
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
            var finalOut = stdoutBuf.ToString().Trim();
            var finalErr = stderrBuf.ToString().Trim();

            if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(finalOut))
            {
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

    private string? ResolveExecutableForChat(ProviderKind provider)
    {
        return provider switch
        {
            ProviderKind.Claude => _launcher.ResolveCliPath(ProviderKind.Claude),
            ProviderKind.Gemini => _launcher.ResolveCliPath(ProviderKind.Gemini),
            ProviderKind.Codex => _launcher.ResolveCliPath(ProviderKind.Codex),
            ProviderKind.ChatGpt => _launcher.ResolveCliPath(ProviderKind.Codex),
            _ => _launcher.ResolveCliPath(ProviderKind.Claude) ?? _launcher.ResolveCliPath(ProviderKind.Gemini)
        };
    }

    private static ProcessStartInfo BuildCliStartInfo(ProviderKind provider, string cliPath, string prompt, string cwd)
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
                break;

            case ProviderKind.Gemini:
                args.Add("-p");
                args.Add(prompt);
                break;

            case ProviderKind.Codex:
            case ProviderKind.ChatGpt:
                args.Add("exec");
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
