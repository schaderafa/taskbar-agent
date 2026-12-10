using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;

namespace TaskbarAgent.Models;

public enum BrandKind
{
    ClaudeCode,
    Claude,
    GeminiCli,
    Gemini,
    ChatGpt,
    Codex,
    Copilot,
    OpenCode,
    Antigravity,
    VsCode,
    Cursor,
    Windsurf,
    VisualStudio,
    Godot,
    Rider,
    IntelliJ,
    PyCharm,
    WebStorm,
    Zed,
    Sublime,
    Terminal,
    GenericIde
}

public sealed record BrandProfile(
    BrandKind Kind,
    string DisplayName,
    string ShortName,
    MediaColor DarkPrimary,
    MediaColor LightPrimary,
    MediaColor DarkSecondary,
    MediaColor LightSecondary,
    string? BadgeMonogram = null)
{
    public MediaColor GetPrimary(bool isDark) => isDark ? DarkPrimary : LightPrimary;
    public MediaColor GetSecondary(bool isDark) => isDark ? DarkSecondary : LightSecondary;
}

public static class BrandCatalog
{
    private static readonly Dictionary<BrandKind, BrandProfile> Profiles = new()
    {
        [BrandKind.ClaudeCode] = new(
            BrandKind.ClaudeCode, "Claude Code", "Claude",
            Rgb(0xD9, 0x77, 0x57), Rgb(0xC2, 0x57, 0x36),
            Rgb(0xE8, 0x99, 0x7E), Rgb(0xA6, 0x43, 0x24)),

        [BrandKind.Claude] = new(
            BrandKind.Claude, "Claude", "Claude",
            Rgb(0xD9, 0x77, 0x57), Rgb(0xC2, 0x57, 0x36),
            Rgb(0xF0, 0xA2, 0x86), Rgb(0xA6, 0x43, 0x24)),

        [BrandKind.GeminiCli] = new(
            BrandKind.GeminiCli, "Gemini CLI", "Gemini",
            Rgb(0x66, 0x9D, 0xF6), Rgb(0x1A, 0x73, 0xE8),
            Rgb(0xA7, 0x8B, 0xFA), Rgb(0x6D, 0x4A, 0xFF)),

        [BrandKind.Gemini] = new(
            BrandKind.Gemini, "Gemini", "Gemini",
            Rgb(0x66, 0x9D, 0xF6), Rgb(0x1A, 0x73, 0xE8),
            Rgb(0xB3, 0x9D, 0xFB), Rgb(0x7C, 0x4D, 0xFF)),

        [BrandKind.ChatGpt] = new(
            BrandKind.ChatGpt, "ChatGPT", "ChatGPT",
            Rgb(0x19, 0xC3, 0x7D), Rgb(0x0D, 0x8A, 0x62),
            Rgb(0x5E, 0xE8, 0xB0), Rgb(0x09, 0x6B, 0x4C)),

        [BrandKind.Codex] = new(
            BrandKind.Codex, "Codex CLI", "Codex",
            Rgb(0x81, 0x8C, 0xF8), Rgb(0x4F, 0x46, 0xE5),
            Rgb(0xA5, 0xB4, 0xFC), Rgb(0x37, 0x30, 0xA3)),

        [BrandKind.Copilot] = new(
            BrandKind.Copilot, "Copilot", "Copilot",
            Rgb(0xA7, 0x8B, 0xFA), Rgb(0x6D, 0x28, 0xD9),
            Rgb(0xC4, 0xB5, 0xFD), Rgb(0x5B, 0x21, 0xB6)),

        [BrandKind.OpenCode] = new(
            BrandKind.OpenCode, "OpenCode", "OpenCode",
            Rgb(0xF4, 0x72, 0xB6), Rgb(0xBE, 0x18, 0x5D),
            Rgb(0xF9, 0xA8, 0xD4), Rgb(0x9D, 0x17, 0x4D)),

        [BrandKind.Antigravity] = new(
            BrandKind.Antigravity, "Antigravity", "Antigravity",
            Rgb(0x38, 0xBD, 0xF8), Rgb(0x02, 0x84, 0xC7),
            Rgb(0x81, 0x8C, 0xF8), Rgb(0x4F, 0x46, 0xE5)),

        [BrandKind.VsCode] = new(
            BrandKind.VsCode, "VS Code", "VS Code",
            Rgb(0x23, 0xA9, 0xF2), Rgb(0x00, 0x7A, 0xCC),
            Rgb(0x5C, 0xC4, 0xFF), Rgb(0x00, 0x5F, 0xA3)),

        [BrandKind.Cursor] = new(
            BrandKind.Cursor, "Cursor", "Cursor",
            Rgb(0xDC, 0xE3, 0xEE), Rgb(0x24, 0x2B, 0x38),
            Rgb(0x8D, 0x9B, 0xB0), Rgb(0x52, 0x5E, 0x73)),

        [BrandKind.Windsurf] = new(
            BrandKind.Windsurf, "Windsurf", "Windsurf",
            Rgb(0x20, 0xE3, 0xB2), Rgb(0x09, 0x85, 0x73),
            Rgb(0x68, 0xF5, 0xD2), Rgb(0x06, 0x6B, 0x5C)),

        [BrandKind.VisualStudio] = new(
            BrandKind.VisualStudio, "Visual Studio", "VS",
            Rgb(0xB1, 0x80, 0xFF), Rgb(0x7C, 0x4D, 0xFF),
            Rgb(0xD0, 0xB3, 0xFF), Rgb(0x5E, 0x35, 0xB1)),

        [BrandKind.Godot] = new(
            BrandKind.Godot, "Godot", "Godot",
            Rgb(0x5C, 0xA9, 0xE6), Rgb(0x34, 0x75, 0xA8),
            Rgb(0x96, 0xCC, 0xF5), Rgb(0x23, 0x58, 0x82)),

        [BrandKind.Rider] = new(
            BrandKind.Rider, "Rider", "Rider",
            Rgb(0xF9, 0x4B, 0x7D), Rgb(0xCC, 0x1F, 0x55),
            Rgb(0xFF, 0x82, 0xA4), Rgb(0x9E, 0x14, 0x40), "RD"),

        [BrandKind.IntelliJ] = new(
            BrandKind.IntelliJ, "IntelliJ", "IntelliJ",
            Rgb(0xFF, 0x6B, 0x4A), Rgb(0xD6, 0x3B, 0x1C),
            Rgb(0xFF, 0x99, 0x80), Rgb(0xA8, 0x2B, 0x12), "IJ"),

        [BrandKind.PyCharm] = new(
            BrandKind.PyCharm, "PyCharm", "PyCharm",
            Rgb(0x21, 0xD7, 0x89), Rgb(0x15, 0x80, 0x3D),
            Rgb(0x76, 0xED, 0xB4), Rgb(0x16, 0x65, 0x34), "PC"),

        [BrandKind.WebStorm] = new(
            BrandKind.WebStorm, "WebStorm", "WebStorm",
            Rgb(0x18, 0xD5, 0xE0), Rgb(0x0E, 0x74, 0x90),
            Rgb(0x6E, 0xEC, 0xF3), Rgb(0x15, 0x5E, 0x75), "WS"),

        [BrandKind.Zed] = new(
            BrandKind.Zed, "Zed", "Zed",
            Rgb(0x56, 0xA0, 0xFF), Rgb(0x1D, 0x4E, 0xD8),
            Rgb(0x93, 0xC5, 0xFD), Rgb(0x1E, 0x40, 0xAF)),

        [BrandKind.Sublime] = new(
            BrandKind.Sublime, "Sublime Text", "Sublime",
            Rgb(0xFF, 0xA3, 0x1A), Rgb(0xC2, 0x6B, 0x00),
            Rgb(0xFF, 0xC2, 0x66), Rgb(0x9A, 0x55, 0x00)),

        [BrandKind.Terminal] = new(
            BrandKind.Terminal, "Terminal", "Terminal",
            Rgb(0x4A, 0xDE, 0x80), Rgb(0x15, 0x80, 0x3D),
            Rgb(0x94, 0xA3, 0xB8), Rgb(0x47, 0x55, 0x69)),

        [BrandKind.GenericIde] = new(
            BrandKind.GenericIde, "IDE", "IDE",
            Rgb(0x60, 0xCD, 0xFF), Rgb(0x00, 0x67, 0xC0),
            Rgb(0x9A, 0xDF, 0xFF), Rgb(0x00, 0x4E, 0x96))
    };

    public static BrandProfile Get(BrandKind kind)
        => Profiles.TryGetValue(kind, out var profile) ? profile : Profiles[BrandKind.GenericIde];

    public static MediaColor GetColor(BrandKind kind, bool isDark) => Get(kind).GetPrimary(isDark);

    public static MediaColor GetSecondaryColor(BrandKind kind, bool isDark) => Get(kind).GetSecondary(isDark);

    public static BrandKind FromCliProvider(ProviderKind provider) => provider switch
    {
        ProviderKind.Claude => BrandKind.ClaudeCode,
        ProviderKind.Antigravity => BrandKind.Antigravity,
        ProviderKind.Gemini => BrandKind.GeminiCli,
        ProviderKind.ChatGpt => BrandKind.ChatGpt,
        ProviderKind.Codex => BrandKind.Codex,
        ProviderKind.Ide => BrandKind.GenericIde,
        _ => BrandKind.GenericIde
    };

    public static BrandKind Resolve(ProviderKind provider, string? hint, bool preferCliVariant = false)
    {
        var parsed = TryParseHint(hint, preferCliVariant);
        if (parsed.HasValue)
            return parsed.Value;

        return provider switch
        {
            ProviderKind.Claude => preferCliVariant ? BrandKind.ClaudeCode : BrandKind.Claude,
            ProviderKind.Antigravity => BrandKind.Antigravity,
            ProviderKind.Gemini => preferCliVariant ? BrandKind.GeminiCli : BrandKind.Gemini,
            ProviderKind.ChatGpt => BrandKind.ChatGpt,
            ProviderKind.Codex => BrandKind.Codex,
            ProviderKind.Ide => BrandKind.GenericIde,
            _ => BrandKind.GenericIde
        };
    }

    public static BrandKind? TryParseHint(string? raw, bool preferCliVariant = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var norm = raw.Trim().ToLowerInvariant();

        if (norm is "claude")
            return preferCliVariant ? BrandKind.ClaudeCode : BrandKind.Claude;

        if (norm is "gemini")
            return preferCliVariant ? BrandKind.GeminiCli : BrandKind.Gemini;

        if (Enum.TryParse<BrandKind>(raw.Trim(), ignoreCase: true, out var exact))
            return exact;

        if (norm is "antigravity" or "ide-antigravity" || norm.Contains("antigravity"))
            return BrandKind.Antigravity;

        if (norm is "claude-code" or "claudecode" or "cli-claude" or "claude code" || norm.Contains("claude code"))
            return BrandKind.ClaudeCode;

        if (norm is "app-claude" or "claude-app" or "claude-web")
            return BrandKind.Claude;

        if (norm is "gemini-cli" or "geminicli" or "cli-gemini" or "gemini cli" || norm.Contains("gemini cli"))
            return BrandKind.GeminiCli;

        if (norm is "google-gemini" or "gemini-web" or "app-gemini")
            return BrandKind.Gemini;

        if (norm is "codex" or "codex-cli" or "cli-codex" or "codex cli" || norm.Contains("codex"))
            return BrandKind.Codex;

        if (norm is "chatgpt" or "app-chatgpt" or "cli-chatgpt" or "openai" || norm.Contains("chatgpt"))
            return BrandKind.ChatGpt;

        if (norm.Contains("copilot"))
            return BrandKind.Copilot;

        if (norm.Contains("opencode"))
            return BrandKind.OpenCode;

        if (norm is "vscode" or "vs code" or "ide-vscode" or "code" || norm.Contains("vs code") || norm.Contains("vscode"))
            return BrandKind.VsCode;

        if (norm is "cursor" or "ide-cursor" || norm.Contains("cursor"))
            return BrandKind.Cursor;

        if (norm is "windsurf" or "ide-windsurf" || norm.Contains("windsurf"))
            return BrandKind.Windsurf;

        if (norm is "visualstudio" or "visual studio" or "ide-vs" or "devenv" || norm.Contains("visual studio"))
            return BrandKind.VisualStudio;

        if (norm is "godot" or "ide-godot" || norm.Contains("godot"))
            return BrandKind.Godot;

        if (norm is "rider" or "rider64" or "ide-rider" || norm.Contains("rider"))
            return BrandKind.Rider;

        if (norm is "intellij" or "idea" or "idea64" or "ide-idea" || norm.Contains("intellij"))
            return BrandKind.IntelliJ;

        if (norm is "pycharm" or "pycharm64" or "ide-pycharm" || norm.Contains("pycharm"))
            return BrandKind.PyCharm;

        if (norm is "webstorm" or "webstorm64" or "ide-webstorm" || norm.Contains("webstorm"))
            return BrandKind.WebStorm;

        if (norm is "zed" or "ide-zed")
            return BrandKind.Zed;

        if (norm is "sublime" or "sublime text" or "sublime_text" or "ide-sublime" || norm.Contains("sublime"))
            return BrandKind.Sublime;

        if (norm is "terminal" or "ide-terminal" or "windowsterminal" or "wt" or "pwsh" or "powershell" || norm.Contains("terminal"))
            return BrandKind.Terminal;

        return null;
    }

    private static MediaColor Rgb(byte r, byte g, byte b) => MediaColor.FromRgb(r, g, b);
}
