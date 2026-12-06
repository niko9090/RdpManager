using System.Drawing.Drawing2D;

namespace RdpManager.UI;

/// <summary>Come si muove l'icona dell'aggiornamento.</summary>
internal enum UpdateAnimationMode
{
    /// <summary>Ferma, senza segni.</summary>
    Still,
    /// <summary>Versione pronta: la freccia che scende fa qualche saltello, poi si ferma (non distrae per sempre).</summary>
    Offer,
    /// <summary>Al lavoro: l'icona pulsa e un arco le gira intorno, finché non si cambia modo.</summary>
    Working,
    /// <summary>Fatto: segno di spunta verde e due pulsazioni di gioia.</summary>
    Done,
    /// <summary>Non riuscito: punto esclamativo rosso, ferma.</summary>
    Failed,
}

/// <summary>
/// L'icona di RdpManager animata della striscia dell'aggiornamento e della finestra del programma di aggiornamento.
/// Disegnata a mano con il doppio buffer (niente sfarfallii); il timer gira solo quando serve e il controllo si vede.
/// </summary>
internal sealed class UpdateAnimation : Control
{
    /// <summary>Un fotogramma ogni ~33 ms (30 al secondo).</summary>
    private const int FrameMs = 33;
    private const int OfferCycle = 36, OfferCycles = 3; // saltelli della freccia: ~1,2 s l'uno
    private const int PulseCycle = 45;                   // pulsazione al lavoro: ~1,5 s
    private const int DoneCycle = 24, DoneCycles = 2;

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = FrameMs };
    private UpdateAnimationMode _mode = UpdateAnimationMode.Still;
    private int _frame;
    private int _framesLeft; // -1 = senza fine, 0 = fermo
    private Bitmap? _icon;
    private Color _accent = ThemeManager.Light.Accent;

    public UpdateAnimation()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                 | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        AccessibleRole = AccessibleRole.Animation;
        _timer.Tick += (_, _) =>
        {
            _frame++;
            if (_framesLeft > 0 && --_framesLeft == 0)
                _timer.Stop();
            Invalidate();
        };
    }

    public UpdateAnimationMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            _frame = 0;
            _framesLeft = value switch
            {
                UpdateAnimationMode.Working => -1,
                UpdateAnimationMode.Offer => OfferCycle * OfferCycles,
                UpdateAnimationMode.Done => DoneCycle * DoneCycles,
                _ => 0,
            };
            AccessibleName = value switch
            {
                UpdateAnimationMode.Working => "Aggiornamento in corso",
                UpdateAnimationMode.Done => "Aggiornamento riuscito",
                UpdateAnimationMode.Failed => "Aggiornamento non riuscito",
                _ => "Aggiornamento",
            };
            UpdateTimer();
            Invalidate();
        }
    }

    /// <summary>Colore dell'arco e della freccia (l'accento del tema).</summary>
    public Color AccentColor
    {
        get => _accent;
        set { _accent = value; Invalidate(); }
    }

    /// <summary>Per le prove: il timer gira.</summary>
    internal bool Running => _timer.Enabled;

    /// <summary>Per le prove: fotogrammi disegnati dall'ultimo cambio di modo.</summary>
    internal int Frame => _frame;

    private void UpdateTimer()
    {
        if (_framesLeft != 0 && Visible && !IsDisposed)
            _timer.Start();
        else
            _timer.Stop();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateTimer(); // striscia nascosta o finestra nell'area di notifica: niente lavoro inutile
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateTimer();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var back = new SolidBrush(BackColor.A == 255 ? BackColor : Parent?.BackColor ?? SystemColors.Control))
            g.FillRectangle(back, ClientRectangle);
        int side = Math.Min(Width, Height);
        if (side < 8)
            return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var center = new PointF(Width / 2f, Height / 2f);
        bool moving = _timer.Enabled;

        // L'icona al 72% (lo spazio intorno è per l'arco e per il segno), più piccola o più grande quando pulsa.
        double scale = 0.72;
        if (moving && _mode == UpdateAnimationMode.Working)
            scale *= 0.92 + 0.08 * (0.5 + 0.5 * Math.Sin(_frame * 2 * Math.PI / PulseCycle));
        else if (moving && _mode == UpdateAnimationMode.Done)
            scale *= 1 + 0.12 * Math.Sin((_frame % DoneCycle) * Math.PI / DoneCycle);
        int size = Math.Max(8, (int)(side * scale));
        var icon = IconBitmap((int)(side * 0.72));
        g.DrawImage(icon, new RectangleF(center.X - size / 2f, center.Y - size / 2f, size, size));

        if (_mode == UpdateAnimationMode.Working)
        {
            // Arco che gira intorno all'icona: si vede che sta lavorando anche se il testo non cambia.
            float pen = Math.Max(2f, side / 14f);
            float r = side / 2f - pen;
            using var track = new Pen(Color.FromArgb(50, _accent), pen);
            using var arc = new Pen(_accent, pen) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            var box = new RectangleF(center.X - r, center.Y - r, 2 * r, 2 * r);
            g.DrawEllipse(track, box);
            g.DrawArc(arc, box, (_frame * 9) % 360, 100);
        }
        else if (_mode == UpdateAnimationMode.Offer)
            DrawBadge(g, side, _accent, BadgeArrow, moving ? -Math.Abs(Math.Sin(_frame * Math.PI / OfferCycle)) * side * 0.08 : 0);
        else if (_mode == UpdateAnimationMode.Done)
            DrawBadge(g, side, UiColors.Connected, BadgeCheck, 0);
        else if (_mode == UpdateAnimationMode.Failed)
            DrawBadge(g, side, UiColors.Disconnected, BadgeBang, 0);
    }

    private const int BadgeArrow = 0, BadgeCheck = 1, BadgeBang = 2;

    /// <summary>Il segno in basso a destra: cerchio pieno con freccia, spunta o punto esclamativo bianchi.</summary>
    private static void DrawBadge(Graphics g, int side, Color color, int kind, double lift)
    {
        float d = side * 0.42f;
        float x = side - d - 1, y = (float)(side - d - 1 + lift);
        using (var fill = new SolidBrush(color))
            g.FillEllipse(fill, x, y, d, d);
        using var white = new Pen(Color.White, Math.Max(1.6f, d / 7f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float cx = x + d / 2, cy = y + d / 2, u = d / 4;
        switch (kind)
        {
            case BadgeArrow:
                g.DrawLine(white, cx, cy - u * 1.2f, cx, cy + u);
                g.DrawLines(white, new[] { new PointF(cx - u, cy), new PointF(cx, cy + u), new PointF(cx + u, cy) });
                break;
            case BadgeCheck:
                g.DrawLines(white, new[] { new PointF(cx - u * 1.1f, cy), new PointF(cx - u * 0.2f, cy + u * 0.9f), new PointF(cx + u * 1.2f, cy - u * 0.8f) });
                break;
            default:
                g.DrawLine(white, cx, cy - u * 1.2f, cx, cy + u * 0.3f);
                using (var dot = new SolidBrush(Color.White))
                    g.FillEllipse(dot, cx - white.Width / 2, cy + u * 0.8f, white.Width, white.Width);
                break;
        }
    }

    /// <summary>L'icona dell'app alla misura più vicina disponibile nel file .ico (in cache finché la misura non cambia).</summary>
    private Bitmap IconBitmap(int size)
    {
        size = Math.Max(16, size);
        if (_icon is { } cached && cached.Width >= size && cached.Width <= size * 2)
            return cached;
        _icon?.Dispose();
        using var icon = new Icon(AppIcon.Instance, new Size(size, size));
        _icon = icon.ToBitmap();
        return _icon;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _icon?.Dispose();
            _icon = null;
        }
        base.Dispose(disposing);
    }
}
