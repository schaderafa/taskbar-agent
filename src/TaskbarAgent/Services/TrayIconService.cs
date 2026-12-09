using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace TaskbarAgent.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private Icon? _currentIcon;
    private bool _disposed;

    public event Action? ToggleFlyoutRequested;
    public event Action? OpenChatRequested;
    public event Action? OpenSettingsRequested;
    public event Action? ToggleIslandVisibilityRequested;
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

        UpdateIcon(isDark: true);
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ToggleFlyoutRequested?.Invoke();
        };
    }

    public void UpdateIcon(bool isDark)
    {
        try
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                // Minimalist rounded pill + terracotta pixel crab motif
                using var bgBrush = new SolidBrush(isDark ? Color.FromArgb(245, 36, 36, 36) : Color.FromArgb(245, 245, 245, 245));
                using var borderPen = new Pen(isDark ? Color.FromArgb(120, 255, 255, 255) : Color.FromArgb(90, 0, 0, 0), 1.5f);
                using var path = CreateRoundedRect(new Rectangle(2, 6, 28, 20), 6);
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);

                // Pixel crab silhouette
                using var crab = new SolidBrush(Color.FromArgb(217, 119, 87));
                g.FillRectangle(crab, 9, 11, 14, 7);
                g.FillRectangle(crab, 7, 13, 2, 3);
                g.FillRectangle(crab, 23, 13, 2, 3);
                g.FillRectangle(crab, 10, 18, 2, 3);
                g.FillRectangle(crab, 13, 18, 2, 3);
                g.FillRectangle(crab, 17, 18, 2, 3);
                g.FillRectangle(crab, 20, 18, 2, 3);

                using var eye = new SolidBrush(isDark ? Color.FromArgb(32, 32, 32) : Color.White);
                g.FillRectangle(eye, 12, 13, 2, 2);
                g.FillRectangle(eye, 18, 13, 2, 2);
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

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir", null, (_, _) => ToggleFlyoutRequested?.Invoke());
        menu.Items.Add("Novo chat", null, (_, _) => OpenChatRequested?.Invoke());
        menu.Items.Add("Configurações", null, (_, _) => OpenSettingsRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Realinhar na barra", null, (_, _) => RefreshAnchorRequested?.Invoke());
        menu.Items.Add("Mostrar / ocultar", null, (_, _) => ToggleIslandVisibilityRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitRequested?.Invoke());
        return menu;
    }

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
