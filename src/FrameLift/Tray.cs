using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using FrameLift.Core;
using WinForms = System.Windows.Forms;

namespace FrameLift;

/// <summary>The notification-area icon: Boost on/off, open the window, quit. Dispose removes the icon, so no ghost is left behind.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _boostItem;
    private readonly Icon _idle = Draw(lit: false);
    private readonly Icon _on = Draw(lit: true);
    private bool? _lastBoost;

    public TrayIcon(Action open, Action toggleBoost, Action quit)
    {
        _boostItem = new WinForms.ToolStripMenuItem("Start Boost");
        _boostItem.Click += (_, _) => toggleBoost();
        var openItem = new WinForms.ToolStripMenuItem("Open FrameLift") { Font = new Font(WinForms.Control.DefaultFont, FontStyle.Bold) };
        openItem.Click += (_, _) => open();
        var quitItem = new WinForms.ToolStripMenuItem("Quit");
        quitItem.Click += (_, _) => quit();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.AddRange(new WinForms.ToolStripItem[] { openItem, _boostItem, new WinForms.ToolStripSeparator(), quitItem });

        _icon = new WinForms.NotifyIcon { Icon = _idle, Text = "FrameLift", ContextMenuStrip = menu, Visible = true };
        _icon.BalloonTipClicked += (_, _) => open();
        _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) open(); };
    }

    /// <summary>Keeps the menu text, tooltip and icon in step with Game Boost.</summary>
    public void SetBoost(bool on, string? game)
    {
        if (_lastBoost == on) return;
        _lastBoost = on;
        _boostItem.Text = on ? "Stop Boost" : "Start Boost";
        _icon.Icon = on ? _on : _idle;
        // NotifyIcon.Text is limited to 63 characters.
        _icon.Text = on ? ("FrameLift: boosting " + (game ?? "your PC")).Truncate(63) : "FrameLift";
    }

    /// <summary>Once, the first time the window is hidden: say where FrameLift went.</summary>
    public void ShowFirstHideHint(AppConfig cfg, Action save)
    {
        if (cfg.TrayHintShown) return;
        cfg.TrayHintShown = true;
        save();
        _icon.ShowBalloonTip(4000, "FrameLift is still running",
            "It keeps watching for games from the tray. Right-click the icon to quit.", WinForms.ToolTipIcon.Info);
    }

    /// <summary>Clicking the balloon opens the window, where the red version button leads to the update.</summary>
    public void ShowUpdateHint(Version version) =>
        _icon.ShowBalloonTip(4000, $"FrameLift {version} is out", "Open FrameLift to see what is new and update.", WinForms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _idle.Dispose();
        _on.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

    /// <summary>
    /// Draws the FrameLift mark in-process: a graphite tile with two chamfered corners and a double chevron. Bright red while
    /// boosting, dim red when idle. Same geometry as app.ico, so keep the two in step.
    /// </summary>
    private static Icon Draw(bool lit)
    {
        const int S = 32;
        using var bmp = new Bitmap(S, S);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            const float m = 0.64f, w = S - 2 * m;
            static PointF P(float x, float y) => new(m + x * w, m + y * w);

            using var tile = new GraphicsPath();
            tile.AddPolygon(new[] { P(0, 0), P(0.76f, 0), P(1, 0.24f), P(1, 1), P(0.24f, 1), P(0, 0.76f) });
            using var fill = new LinearGradientBrush(new Rectangle(0, 0, S, S), Color.FromArgb(44, 44, 54), Color.FromArgb(10, 10, 13), 90f);
            g.FillPath(fill, tile);
            using var edge = new Pen(lit ? Color.FromArgb(255, 58, 82) : Color.FromArgb(74, 74, 88), 1.1f) { LineJoin = LineJoin.Miter };
            g.DrawPath(edge, tile);

            void Chevron(float dy, Color c)
            {
                using var pen = new Pen(c, 4.3f) { LineJoin = LineJoin.Miter, MiterLimit = 4 };
                g.DrawLines(pen, new[] { P(0.24f, 0.50f + dy), P(0.50f, 0.25f + dy), P(0.76f, 0.50f + dy) });
            }
            Chevron(0.20f, lit ? Color.FromArgb(214, 16, 44) : Color.FromArgb(110, 14, 30));
            Chevron(0f, lit ? Color.FromArgb(255, 84, 104) : Color.FromArgb(150, 28, 44));
        }
        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string s, int max) => s.Length <= max ? s : s[..max];
}
