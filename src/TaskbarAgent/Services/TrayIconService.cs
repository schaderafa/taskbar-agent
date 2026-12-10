using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using TaskbarAgent.Models;
using MediaColor = System.Windows.Media.Color;

namespace TaskbarAgent.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private ToolStripItem? _chatMenuItem;
    private ToolStripMenuItem? _silentMenuItem;
    private Icon? _currentIcon;
    private bool _lastIsDark = true;
    private BrandKind _lastBrand = BrandKind.GenericIde;
    private bool _hasRendered;
    private bool _disposed;

    public event Action? ToggleFlyoutRequested;
    public event Action? OpenChatRequested;
    public event Action? OpenSettingsRequested;
    public event Action? ToggleIslandVisibilityRequested;
    public event Action? ToggleSilentModeRequested;
    public event Action? RefreshAnchorRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _notifyIcon = new NotifyIcon
        {
            Text = "Taskbar Agent",
            Visible = true,
            ContextMenuStrip = BuildMenu()
        };

        UpdateIcon(isDark: true, brand: BrandKind.GenericIde);
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ToggleFlyoutRequested?.Invoke();
        };
    }

    public void UpdateIcon(bool isDark, BrandKind? brand = null)
    {
        var effectiveBrand = brand ?? _lastBrand;
        if (_hasRendered && isDark == _lastIsDark && effectiveBrand == _lastBrand)
            return;

        _lastIsDark = isDark;
        _lastBrand = effectiveBrand;
        _hasRendered = true;

        try
        {
            var profile = BrandCatalog.Get(effectiveBrand);
            var tip = $"Taskbar Agent · {profile.DisplayName}";
            _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;

            var primary = ToDrawingColor(profile.GetPrimary(isDark));
            var secondary = ToDrawingColor(profile.GetSecondary(isDark));

            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                // Minimalist rounded pill + brand border tint + bottom identity accent bar
                using var bgBrush = new SolidBrush(isDark ? Color.FromArgb(245, 32, 32, 32) : Color.FromArgb(245, 246, 246, 246));
                using var borderPen = new Pen(Color.FromArgb(isDark ? 150 : 120, primary), 1.4f);
                using var path = CreateRoundedRect(new Rectangle(2, 4, 28, 24), 6);
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);

                // Persistent bottom brand bar inside tray icon
                using var barBrush = new SolidBrush(primary);
                g.FillRectangle(barBrush, 10, 24, 12, 2);

                DrawBrandGlyph(g, effectiveBrand, isDark, primary, secondary);
            }

            var hIcon = bmp.GetHicon();
            var next = Icon.FromHandle(hIcon);
            var old = _currentIcon;
            _currentIcon = (Icon)next.Clone();
            _notifyIcon.Icon = _currentIcon;
            DestroyIcon(hIcon);
            next.Dispose();
            old?.Dispose();
        }
        catch { }
    }

    private static void DrawBrandGlyph(Graphics g, BrandKind brand, bool isDark, Color primary, Color secondary)
    {
        using var mainBrush = new SolidBrush(primary);
        using var secBrush = new SolidBrush(secondary);
        using var mainPen = new Pen(primary, 2.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var eyeBrush = new SolidBrush(isDark ? Color.FromArgb(32, 32, 32) : Color.White);

        switch (brand)
        {
            case BrandKind.ClaudeCode:
                g.FillRectangle(mainBrush, 9, 9, 14, 7);
                g.FillRectangle(mainBrush, 7, 11, 2, 3);
                g.FillRectangle(mainBrush, 23, 11, 2, 3);
                g.FillRectangle(mainBrush, 10, 16, 2, 3);
                g.FillRectangle(mainBrush, 13, 16, 2, 3);
                g.FillRectangle(mainBrush, 17, 16, 2, 3);
                g.FillRectangle(mainBrush, 20, 16, 2, 3);
                g.FillRectangle(eyeBrush, 12, 11, 2, 2);
                g.FillRectangle(eyeBrush, 18, 11, 2, 2);
                break;

            case BrandKind.Claude:
                g.DrawLine(mainPen, 16, 8, 16, 20);
                g.DrawLine(mainPen, 10, 14, 22, 14);
                g.DrawLine(mainPen, 12, 10, 20, 18);
                g.DrawLine(mainPen, 20, 10, 12, 18);
                g.FillEllipse(mainBrush, 13.5f, 11.5f, 5, 5);
                break;

            case BrandKind.Gemini:
            case BrandKind.GeminiCli:
            {
                var pts = new PointF[]
                {
                    new(16, 7), new(18, 12), new(23, 14), new(18, 16),
                    new(16, 21), new(14, 16), new(9, 14), new(14, 12)
                };
                g.FillPolygon(mainBrush, pts);
                break;
            }

            case BrandKind.Antigravity:
            {
                var arch = new PointF[]
                {
                    new(16, 7.5f), new(22.5f, 19.5f), new(16, 15.2f), new(9.5f, 19.5f)
                };
                g.FillPolygon(mainBrush, arch);
                g.FillEllipse(secBrush, 14.3f, 17.0f, 3.4f, 3.4f);
                break;
            }

            case BrandKind.Godot:
                g.FillEllipse(mainBrush, 9, 8.5f, 14, 12);
                g.FillRectangle(mainBrush, 11, 7, 2.5f, 3);
                g.FillRectangle(mainBrush, 18.5f, 7, 2.5f, 3);
                g.FillEllipse(Brushes.White, 11.2f, 12, 3.2f, 3.2f);
                g.FillEllipse(Brushes.White, 17.6f, 12, 3.2f, 3.2f);
                g.FillEllipse(Brushes.Black, 12.1f, 12.9f, 1.5f, 1.5f);
                g.FillEllipse(Brushes.Black, 18.5f, 12.9f, 1.5f, 1.5f);
                break;

            case BrandKind.ChatGpt:
                g.DrawEllipse(mainPen, 10, 8.5f, 12, 12);
                g.FillEllipse(mainBrush, 14, 12.5f, 4, 4);
                break;

            case BrandKind.VsCode:
            case BrandKind.VisualStudio:
                g.DrawLine(mainPen, 10, 17.5f, 20.5f, 9.5f);
                g.DrawLine(mainPen, 10, 10.5f, 20.5f, 18.5f);
                g.FillRectangle(mainBrush, 19.5f, 8.5f, 3, 11);
                break;

            case BrandKind.Cursor:
            {
                var hex = new PointF[]
                {
                    new(16, 7.5f), new(22, 11), new(22, 17.5f),
                    new(16, 21), new(10, 17.5f), new(10, 11)
                };
                g.FillPolygon(mainBrush, hex);
                break;
            }

            default:
                g.DrawLines(mainPen, new PointF[] { new(10.5f, 11), new(14.5f, 14), new(10.5f, 17) });
                g.FillRectangle(mainBrush, 16, 16, 6, 2);
                break;
        }
    }

    public void SetChatAvailable(bool available)
    {
        if (_chatMenuItem is not null && _chatMenuItem.Visible != available)
            _chatMenuItem.Visible = available;
    }

    public void SetSilentMode(bool silent)
    {
        if (_silentMenuItem is not null && _silentMenuItem.Checked != silent)
            _silentMenuItem.Checked = silent;
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir painel", null, (_, _) => ToggleFlyoutRequested?.Invoke());
        _chatMenuItem = menu.Items.Add("Chat rápido", null, (_, _) => OpenChatRequested?.Invoke());
        _chatMenuItem.Visible = false;
        menu.Items.Add("Configurações e Hooks", null, (_, _) => OpenSettingsRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        _silentMenuItem = new ToolStripMenuItem("Modo foco (silenciar)");
        _silentMenuItem.Click += (_, _) => ToggleSilentModeRequested?.Invoke();
        menu.Items.Add(_silentMenuItem);
        menu.Items.Add("Realinhar na barra", null, (_, _) => RefreshAnchorRequested?.Invoke());
        menu.Items.Add("Mostrar / ocultar Ilha", null, (_, _) => ToggleIslandVisibilityRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitRequested?.Invoke());
        return menu;
    }

    private static Color ToDrawingColor(MediaColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern bool DestroyIcon(nint handle);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }
}
