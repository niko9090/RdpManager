using System.Drawing.Drawing2D;
using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// Disegno degli schermi collegati, in proporzione e nella loro posizione vera, numerati da sinistra come in Windows.
/// Gli schermi che la sessione usa sono pieni del colore d'accento; con più schermi si cliccano per sceglierli.
/// </summary>
internal sealed class MonitorPreview : Control
{
    private readonly IReadOnlyList<ScreenInfo> _screens;
    private readonly List<ScreenInfo> _ordered;
    private IReadOnlySet<int> _used = new HashSet<int>();
    private bool _clickable;
    private int _hover = -1;

    public MonitorPreview(IReadOnlyList<ScreenInfo> screens)
    {
        _screens = screens;
        _ordered = MonitorLayout.Ordered(screens);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Size = new Size(380, 120);
        Margin = new Padding(0, 0, 0, 4);
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleName = "Disegno degli schermi";
    }

    /// <summary>Clic su uno schermo: la sua posizione nell'elenco rilevato.</summary>
    public event Action<int>? ScreenClicked;

    /// <summary>Schermi usati (posizioni nell'elenco rilevato) e se si possono cliccare.</summary>
    public void SetUsed(IReadOnlySet<int> used, bool clickable)
    {
        _used = used;
        _clickable = clickable;
        Cursor = clickable ? Cursors.Hand : Cursors.Default;
        AccessibleDescription = _screens.Count == 0 ? "Nessuno schermo rilevato"
            : $"{_screens.Count} schermi collegati, {used.Count} usati dalla sessione";
        Invalidate();
    }

    internal IReadOnlySet<int> Used => _used;

    /// <summary>Rettangoli in cui si disegnano gli schermi (stesso ordine dell'elenco rilevato).</summary>
    internal IReadOnlyList<Rectangle> ScreenRects()
    {
        if (_screens.Count == 0)
            return [];
        var all = MonitorLayout.VirtualBounds(_screens);
        int pad = TouchUi.Px(this, 6);
        var box = Rectangle.Inflate(ClientRectangle, -pad, -pad);
        if (box.Width <= 0 || box.Height <= 0 || all.Width <= 0 || all.Height <= 0)
            return _screens.Select(_ => Rectangle.Empty).ToList();
        double scale = Math.Min((double)box.Width / all.Width, (double)box.Height / all.Height);
        int offsetX = box.X + (int)((box.Width - all.Width * scale) / 2);
        int offsetY = box.Y + (int)((box.Height - all.Height * scale) / 2);
        int gap = TouchUi.Px(this, 3);
        return _screens.Select(s =>
        {
            var r = new Rectangle(
                offsetX + (int)((s.Bounds.X - all.X) * scale), offsetY + (int)((s.Bounds.Y - all.Y) * scale),
                (int)(s.Bounds.Width * scale), (int)(s.Bounds.Height * scale));
            return Rectangle.Inflate(r, -gap, -gap);
        }).ToList();
    }

    private int HitTest(Point p)
    {
        var rects = ScreenRects();
        for (int i = 0; i < rects.Count; i++)
            if (rects[i].Contains(p))
                return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hit = _clickable ? HitTest(e.Location) : -1;
        if (hit != _hover)
        {
            _hover = hit;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1)
        {
            _hover = -1;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (_clickable && e.Button == MouseButtons.Left && HitTest(e.Location) is int i and >= 0)
            ScreenClicked?.Invoke(i);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var p = ThemeManager.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var back = new SolidBrush(p.IsDark ? p.Input : Color.FromArgb(240, 242, 246)))
        using (var path = UiMetrics.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), TouchUi.Px(this, 6)))
            g.FillPath(back, path);

        var rects = ScreenRects();
        var accent = p.IsDark ? UiColors.ImmersiveSelected : p.Accent;
        using var numberFont = new Font(Font.FontFamily, Font.Size * 1.6f, FontStyle.Bold);
        using var smallFont = new Font(Font.FontFamily, Math.Max(6f, Font.Size * 0.85f));
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            if (r.Width < 4 || r.Height < 4)
                continue;
            bool used = _used.Contains(i);
            bool hover = i == _hover;
            var fill = used ? accent : p.IsDark ? p.Control : Color.White;
            if (hover)
                fill = used ? ControlPaint.Light(accent, 0.25f) : p.Hover;
            using (var brush = new SolidBrush(fill))
            using (var path = UiMetrics.RoundedRect(r, TouchUi.Px(this, 4)))
            {
                g.FillPath(brush, path);
                using var pen = new Pen(used ? accent : p.Border, used ? 2f : 1f);
                g.DrawPath(pen, path);
            }
            var s = _screens[i];
            var text = used ? Color.White : p.Text;
            var sub = used ? Color.FromArgb(225, 235, 250) : p.GrayText;
            string number = (_ordered.IndexOf(s) + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
            string detail = $"{s.Bounds.Width}×{s.Bounds.Height}" + (s.Primary ? " · principale" : "");
            var numberSize = TextRenderer.MeasureText(number, numberFont);
            var detailSize = TextRenderer.MeasureText(detail, smallFont);
            bool showDetail = detailSize.Width <= r.Width - 4 && numberSize.Height + detailSize.Height <= r.Height;
            int top = r.Y + (r.Height - numberSize.Height - (showDetail ? detailSize.Height : 0)) / 2;
            TextRenderer.DrawText(g, number, numberFont, new Rectangle(r.X, top, r.Width, numberSize.Height), text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            if (showDetail)
                TextRenderer.DrawText(g, detail, smallFont, new Rectangle(r.X, top + numberSize.Height, r.Width, detailSize.Height), sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
        }
        if (rects.Count == 0)
            TextRenderer.DrawText(g, "Nessuno schermo rilevato", Font, ClientRectangle, p.GrayText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}
