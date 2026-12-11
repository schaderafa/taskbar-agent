using System.Text.Json.Serialization;

namespace TaskbarAgent.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderKind
{
    Claude,
    Antigravity,
    Gemini,
    ChatGpt,
    Codex,
    Ide,
    System
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentState
{
    Idle,
    Ready,
    Working,
    Thinking,
    RunningTool,
    WaitingInput,
    Done,
    Error
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TaskbarEdge
{
    Left = 0,
    Top = 1,
    Right = 2,
    Bottom = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IslandPositionMode
{
    AutoWeatherSlot,
    NearTray,
    StartEdge,
    Center,
    Manual
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    Auto,
    Dark,
    Light
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ShellStyleMode
{
    Auto,
    Windows11,
    Windows10
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IslandPresenceMode
{
    AlwaysVisible,
    OnlyWhenAgentActive
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ToolCategory
{
    Cli,
    App,
    Ide
}

public sealed class AgentSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ProviderKind Provider { get; set; } = ProviderKind.Ide;
    public BrandKind? Brand { get; set; }
    public string SourceName { get; set; } = "Taskbar Agent";
    public string ProjectName { get; set; } = "Workspace";
    public string ProjectPath { get; set; } = string.Empty;
    public AgentState State { get; set; } = AgentState.Ready;
    public string Headline { get; set; } = "Pronto";
    public string Detail { get; set; } = "Aguardando prompt";
    public string ActiveTool { get; set; } = string.Empty;
    public int? ProcessId { get; set; }
    [JsonIgnore]
    public nint WindowHandle { get; set; }
    public DateTimeOffset StartedWorkingAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastEventTimestampUtc { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool IsLiveProcess { get; set; }
    public bool IsFromHook { get; set; }
    public bool IsFromBuiltInChat { get; set; }
    public bool UnreadNotification { get; set; }
    public TimeSpan? LastWorkDuration { get; set; }
    public DateTimeOffset? PeekUntilUtc { get; set; }

    public bool IsActiveWork => State is AgentState.Working or AgentState.Thinking or AgentState.RunningTool;
    public bool IsActionableAlert => State is AgentState.WaitingInput or AgentState.Error or AgentState.Done;
    public bool IsUrgentAlert => State is AgentState.WaitingInput or AgentState.Error;

    [JsonIgnore]
    public BrandKind EffectiveBrand => Brand ?? BrandCatalog.Resolve(Provider, SourceName, preferCliVariant: IsFromHook || IsFromBuiltInChat);

    public int Priority => State switch
    {
        AgentState.WaitingInput => 100,
        AgentState.Error => 95,
        AgentState.RunningTool => 90,
        AgentState.Working => 85,
        AgentState.Thinking => 80,
        AgentState.Done => 70,
        AgentState.Ready => 40,
        _ => 10
    };

    public string ProviderLabel => Provider switch
    {
        ProviderKind.Claude => "Claude",
        ProviderKind.Antigravity => "Antigravity",
        ProviderKind.Gemini => "Gemini",
        ProviderKind.ChatGpt => "ChatGPT",
        ProviderKind.Codex => "Codex",
        ProviderKind.Ide => SourceName,
        _ => "Agente"
    };

    public string ShortStateLabel => State switch
    {
        AgentState.WaitingInput => "Aguardando",
        AgentState.RunningTool => "Ação",
        AgentState.Working => "Ativo",
        AgentState.Thinking => "Pensando",
        AgentState.Done => "Pronto",
        AgentState.Error => "Erro",
        _ => "Pronto"
    };
}

public sealed class ProjectWorkspace
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string DiscoveredFrom { get; set; } = "Manual";
    public bool IsPinned { get; set; }
    public bool IsOpenNow { get; set; }
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    public string DisplayName => IsOpenNow ? $"● {Name}" : Name;

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Path : DisplayName;
}

public sealed class ChatMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Role { get; set; } = "user"; // user | assistant | system
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public bool IsStreaming { get; set; }
    public bool IsError { get; set; }
}

public sealed class ChatThread
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Novo chat";
    public ProviderKind Provider { get; set; } = ProviderKind.Claude;
    public string ProjectPath { get; set; } = string.Empty;
    public string ProjectName { get; set; } = "Geral";
    public string? ProviderSessionId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ChatMessage> Messages { get; set; } = [];

    public override string ToString() => string.IsNullOrWhiteSpace(Title) ? "Novo chat" : Title;
}

public sealed class DetectedTool
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public ToolCategory Category { get; set; }
    public ProviderKind Provider { get; set; } = ProviderKind.Ide;
    public BrandKind? Brand { get; set; }
    public string ExecutablePath { get; set; } = string.Empty;
    public string? AppUserModelId { get; set; }
    public string? WebFallbackUrl { get; set; }
    public bool IsInstalled { get; set; }
    public bool IsRunning { get; set; }
    [JsonIgnore]
    public nint RunningWindowHandle { get; set; }

    [JsonIgnore]
    public BrandKind EffectiveBrand => Brand ?? BrandCatalog.Resolve(Provider, string.IsNullOrWhiteSpace(Id) ? Name : Id, preferCliVariant: Category == ToolCategory.Cli);
}

public sealed class HookEventPayload
{
    public string? SessionId { get; set; }
    public string? Provider { get; set; }
    public string? Brand { get; set; }
    public string? Source { get; set; }
    public string? State { get; set; }
    public string? Headline { get; set; }
    public string? Message { get; set; }
    public string? Tool { get; set; }
    public string? Project { get; set; }
    public string? Cwd { get; set; }
    public int? Pid { get; set; }
    public DateTimeOffset? EventTimestampUtc { get; set; }
}

public sealed class HookStatusInfo
{
    public ProviderKind Provider { get; set; }
    public BrandKind Brand { get; set; } = BrandKind.ClaudeCode;
    public string DisplayName { get; set; } = string.Empty;
    public string ConfigPath { get; set; } = string.Empty;
    public bool IsToolDetected { get; set; }
    public bool IsInstalled { get; set; }
    public string StatusNote { get; set; } = string.Empty;
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 2;
    public AppThemeMode Theme { get; set; } = AppThemeMode.Auto;
    public ShellStyleMode ShellStyle { get; set; } = ShellStyleMode.Auto;
    public IslandPositionMode PositionMode { get; set; } = IslandPositionMode.AutoWeatherSlot;
    public IslandPresenceMode PresenceMode { get; set; } = IslandPresenceMode.OnlyWhenAgentActive;
    // Click-to-toggle is primary per Microsoft Fluent / NN/g / Calm Tech research (avoids accidental taskbar sweeps)
    public bool OpenOnHover { get; set; } = false;
    public bool HideInFullscreen { get; set; } = true;
    public bool CoverWeatherWidget { get; set; } = true;
    public bool EnableSubtleSounds { get; set; } = true;
    public bool SilentMode { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool AutoLaunchWithAgent { get; set; } = true;
    public bool ReplaceWindowsNotifications { get; set; } = false;
    public bool NotificationReplacementPrompted { get; set; } = false;
    public bool AutoCheckUpdates { get; set; } = true;
    public DateTimeOffset LastUpdateCheckUtc { get; set; } = DateTimeOffset.MinValue;
    public string? SkippedUpdateTag { get; set; }
    public bool OnboardingDismissed { get; set; } = false;
    public int BridgePort { get; set; } = 47821;
    public double ManualOffsetX { get; set; } = 16;
    public double ManualOffsetY { get; set; } = 0;
    public string? ActiveProjectPath { get; set; }
    public ProviderKind DefaultChatProvider { get; set; } = ProviderKind.Claude;
    public List<ProjectWorkspace> SavedProjects { get; set; } = [];
}

public sealed class TaskbarGeometry
{
    public nint TaskbarHandle { get; set; }
    public nint TrayHandle { get; set; }
    public TaskbarEdge Edge { get; set; } = TaskbarEdge.Bottom;
    public bool IsVertical => Edge is TaskbarEdge.Left or TaskbarEdge.Right;
    public bool IsCenteredWin11 { get; set; }
    public bool IsAutoHide { get; set; }
    public bool IsHiddenByAutoHide { get; set; }
    public bool IsFullscreenActive { get; set; }
    public System.Windows.Rect TaskbarRectPx { get; set; }
    public System.Windows.Rect TrayRectPx { get; set; }
    public System.Windows.Rect MonitorBoundsPx { get; set; }
    public System.Windows.Rect WorkAreaPx { get; set; }
    public double DpiScale { get; set; } = 1.0;
    public bool IsFeedsWidgetVisible { get; set; }
    public int FeedsViewMode { get; set; } = 2; // 0 = Icon+Text, 1 = Icon only, 2 = Off
    public double FeedsSlotWidthDip { get; set; }
    public System.Windows.Media.Color? SampledTaskbarColor { get; set; }
}
