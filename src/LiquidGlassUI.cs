using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// ============================================================================
// Obsidian Liquid Glass / Dark Chrome UI Kit for FrameCam 3.0
// Inspired by pure black obsidian + liquid specular chrome glass aesthetic.
// ============================================================================
static class GlassTheme
{
    public static readonly Color BgVoid = Color.FromArgb(6, 7, 10);
    public static readonly Color BgSurface = Color.FromArgb(13, 15, 21);
    public static readonly Color BgElevated = Color.FromArgb(19, 22, 30);
    public static readonly Color Ink = Color.FromArgb(242, 245, 250);
    public static readonly Color InkSoft = Color.FromArgb(178, 186, 200);
    public static readonly Color InkMuted = Color.FromArgb(116, 124, 140);
    public static readonly Color LiveGreen = Color.FromArgb(72, 232, 168);
    public static readonly Color DangerRed = Color.FromArgb(238, 86, 104);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkGlassWindow(Form form)
    {
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int corner = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(form.Handle, 33, ref corner, sizeof(int));
            int border = 0x0026211E; // subtle dark chrome border (BGR)
            DwmSetWindowAttribute(form.Handle, 34, ref border, sizeof(int));
            int caption = 0x000A0706; // #06070A (BGR)
            DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
            int text = 0x00F2ECE8; // silver white (BGR)
            DwmSetWindowAttribute(form.Handle, 36, ref text, sizeof(int));
        }
        catch { }
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Draws liquid chrome glass container: deep translucent fill + top specular sheen + chrome rim highlight
    public static void DrawGlassBox(Graphics g, RectangleF r, float radius, int fillAlphaTop = 26, int fillAlphaBot = 10, int rimAlphaTop = 98, int rimAlphaBot = 24, Color? tint = null)
    {
        if (r.Width < 2 || r.Height < 2) return;
        Color baseTint = tint ?? Color.White;
        using (var path = RoundedRect(r, radius))
        {
            using (var bg = new LinearGradientBrush(r,
                Color.FromArgb(fillAlphaTop, baseTint),
                Color.FromArgb(fillAlphaBot, baseTint),
                LinearGradientMode.Vertical))
            {
                g.FillPath(bg, path);
            }

            // Upper liquid glass specular highlight band
            var sheenRect = new RectangleF(r.X + 1f, r.Y + 1f, r.Width - 2f, Math.Max(4f, r.Height * 0.38f));
            using (var sheenPath = RoundedRect(sheenRect, Math.Max(1f, radius - 1f)))
            using (var sheen = new LinearGradientBrush(sheenRect,
                Color.FromArgb(Math.Min(55, fillAlphaTop + 14), 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.Vertical))
            {
                g.FillPath(sheen, sheenPath);
            }

            // Specular chrome rim border
            using (var rimBrush = new LinearGradientBrush(r,
                Color.FromArgb(rimAlphaTop, 255, 255, 255),
                Color.FromArgb(rimAlphaBot, 255, 255, 255),
                LinearGradientMode.Vertical))
            using (var pen = new Pen(rimBrush, 1.15f))
            {
                g.DrawPath(pen, path);
            }
        }
    }

    // Draws stylized Liquid Chrome Lens logo mark
    public static void DrawChromeLogo(Graphics g, RectangleF r)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Outer liquid chrome ring
        using (var outer = new LinearGradientBrush(r, Color.FromArgb(245, 250, 255), Color.FromArgb(52, 58, 72), 45f))
        using (var pOuter = new Pen(outer, 2.4f))
        {
            g.DrawEllipse(pOuter, r.X + 1.5f, r.Y + 1.5f, r.Width - 3f, r.Height - 3f);
        }
        // Dark obsidian lens interior
        var inner = RectangleF.Inflate(r, -4f, -4f);
        using (var fill = new LinearGradientBrush(inner, Color.FromArgb(38, 44, 58), Color.FromArgb(6, 8, 12), LinearGradientMode.Vertical))
            g.FillEllipse(fill, inner);

        // Specular crescent reflection (liquid chrome look)
        var gloss = new RectangleF(inner.X + 3f, inner.Y + 2f, inner.Width - 6f, inner.Height * 0.45f);
        using (var gb = new LinearGradientBrush(gloss, Color.FromArgb(195, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
            g.FillEllipse(gb, gloss);

        // Center aperture dot
        var core = RectangleF.Inflate(r, -11.5f, -11.5f);
        using (var cb = new LinearGradientBrush(core, Color.White, Color.FromArgb(130, 150, 175), 45f))
            g.FillEllipse(cb, core);
    }
}

sealed class GlassCard : Panel
{
    public int Radius = 16;
    public int FillTop = 20;
    public int FillBot = 8;
    public int RimTop = 72;
    public int RimBot = 18;

    public GlassCard()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = GlassTheme.BgVoid;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent != null ? Parent.BackColor : GlassTheme.BgVoid);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = GlassTheme.RoundedRect(r, Radius))
        using (var solid = new SolidBrush(Color.FromArgb(12, 14, 20)))
            g.FillPath(solid, path);
        GlassTheme.DrawGlassBox(g, r, Radius, FillTop, FillBot, RimTop, RimBot);
    }
}

enum GlassButtonStyle { Glass, ChromePrimary, Danger, Subtle }

sealed class GlassButton : Control
{
    public GlassButtonStyle ButtonStyle = GlassButtonStyle.Glass;
    public int Radius = 11;
    bool hover, down;

    public GlassButton(string text, GlassButtonStyle style = GlassButtonStyle.Glass)
    {
        Text = text;
        ButtonStyle = style;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI Semibold", 9.5f);
        Height = 36;
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);

        using (var path = GlassTheme.RoundedRect(r, Radius))
        {
            if (!Enabled)
            {
                using (var br = new SolidBrush(Color.FromArgb(14, 16, 22))) g.FillPath(br, path);
                using (var pen = new Pen(Color.FromArgb(28, 255, 255, 255), 1f)) g.DrawPath(pen, path);
                TextRenderer.DrawText(g, Text, Font, ClientRectangle, Color.FromArgb(84, 90, 104),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }

            if (ButtonStyle == GlassButtonStyle.ChromePrimary)
            {
                Color top = down ? Color.FromArgb(205, 212, 224) : (hover ? Color.FromArgb(255, 255, 255) : Color.FromArgb(236, 241, 248));
                Color bot = down ? Color.FromArgb(148, 158, 174) : (hover ? Color.FromArgb(196, 206, 222) : Color.FromArgb(166, 176, 194));
                using (var bg = new LinearGradientBrush(r, top, bot, LinearGradientMode.Vertical))
                    g.FillPath(bg, path);

                // Liquid specular top gloss
                var gl = new RectangleF(r.X + 2f, r.Y + 1.5f, r.Width - 4f, r.Height * 0.44f);
                using (var gp = GlassTheme.RoundedRect(gl, Math.Max(1f, Radius - 2f)))
                using (var gb = new LinearGradientBrush(gl, Color.FromArgb(150, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                    g.FillPath(gb, gp);

                using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 1.2f))
                    g.DrawPath(pen, path);

                TextRenderer.DrawText(g, Text, Font, ClientRectangle, Color.FromArgb(10, 12, 18),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            else if (ButtonStyle == GlassButtonStyle.Danger)
            {
                int a1 = down ? 44 : (hover ? 72 : 52);
                int a2 = down ? 18 : (hover ? 32 : 20);
                using (var bg = new LinearGradientBrush(r, Color.FromArgb(a1, 238, 72, 96), Color.FromArgb(a2, 180, 32, 54), LinearGradientMode.Vertical))
                    g.FillPath(bg, path);
                using (var rim = new LinearGradientBrush(r, Color.FromArgb(145, 255, 140, 155), Color.FromArgb(35, 238, 72, 96), LinearGradientMode.Vertical))
                using (var pen = new Pen(rim, 1.15f))
                    g.DrawPath(pen, path);
                TextRenderer.DrawText(g, Text, Font, ClientRectangle, Color.FromArgb(255, 215, 222),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                int fTop = ButtonStyle == GlassButtonStyle.Subtle ? (hover ? 26 : 14) : (down ? 18 : (hover ? 42 : 28));
                int fBot = ButtonStyle == GlassButtonStyle.Subtle ? (hover ? 12 : 6) : (down ? 8 : (hover ? 20 : 12));
                int rTop = hover ? 135 : 88;
                int rBot = hover ? 42 : 22;
                using (var baseBg = new SolidBrush(Color.FromArgb(16, 18, 26))) g.FillPath(baseBg, path);
                GlassTheme.DrawGlassBox(g, r, Radius, fTop, fBot, rTop, rBot);
                TextRenderer.DrawText(g, Text, Font, ClientRectangle, hover ? Color.White : GlassTheme.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
    }
}

sealed class GlassSegmentBar : Control
{
    readonly string[] items;
    int selected;
    int hover = -1;
    public event EventHandler SelectedIndexChanged;

    public int SelectedIndex
    {
        get { return selected; }
        set
        {
            if (value >= 0 && value < items.Length && value != selected)
            {
                selected = value;
                Invalidate();
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            }
        }
    }

    public GlassSegmentBar(string[] labels)
    {
        items = labels;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI Semibold", 9.2f);
        Height = 36;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int idx = items.Length > 0 ? Math.Max(0, Math.Min(items.Length - 1, e.X * items.Length / Math.Max(1, Width))) : -1;
        if (idx != hover) { hover = idx; Invalidate(); }
        base.OnMouseMove(e);
    }
    protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && items.Length > 0)
            SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, e.X * items.Length / Math.Max(1, Width)));
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent != null ? Parent.BackColor : GlassTheme.BgVoid);

        var outer = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var p = GlassTheme.RoundedRect(outer, 12))
        using (var b = new SolidBrush(Color.FromArgb(11, 13, 19)))
            g.FillPath(b, p);
        GlassTheme.DrawGlassBox(g, outer, 12, 16, 6, 60, 18);

        float segW = (Width - 6f) / Math.Max(1, items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var sr = new RectangleF(3f + i * segW, 3f, segW, Height - 6f);
            if (i == selected)
            {
                using (var sp = GlassTheme.RoundedRect(sr, 9))
                using (var sb = new LinearGradientBrush(sr, Color.FromArgb(62, 255, 255, 255), Color.FromArgb(20, 255, 255, 255), LinearGradientMode.Vertical))
                    g.FillPath(sb, sp);
                GlassTheme.DrawGlassBox(g, sr, 9, 44, 16, 155, 45);
            }
            else if (i == hover)
            {
                using (var sp = GlassTheme.RoundedRect(sr, 9))
                using (var sb = new SolidBrush(Color.FromArgb(16, 255, 255, 255)))
                    g.FillPath(sb, sp);
            }
            var tr = Rectangle.Round(sr);
            TextRenderer.DrawText(g, items[i], Font, tr, i == selected ? Color.White : (i == hover ? GlassTheme.InkSoft : GlassTheme.InkMuted),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }
}

sealed class GlassSlider : Control
{
    public string Title;
    public float Min, Max, DefaultValue;
    public Func<float, string> FormatValue;
    float val;
    bool dragging, hover;
    public event EventHandler ValueChanged;

    public float Value
    {
        get { return val; }
        set
        {
            float c = value < Min ? Min : (value > Max ? Max : value);
            if (Math.Abs(c - val) > 0.0005f)
            {
                val = c;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }
    }

    public GlassSlider(string title, float min, float max, float def, Func<float, string> fmt = null)
    {
        Title = title;
        Min = min;
        Max = max;
        DefaultValue = def;
        val = def;
        FormatValue = fmt ?? (v => v.ToString("0"));
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Height = 42;
        Font = new Font("Segoe UI", 8.8f);
    }

    float TrackLeft { get { return 8f; } }
    float TrackRight { get { return Math.Max(TrackLeft + 10f, Width - 8f); } }

    void SetFromX(int x)
    {
        float t = (x - TrackLeft) / (TrackRight - TrackLeft);
        if (t < 0f) t = 0f;
        if (t > 1f) t = 1f;
        Value = Min + t * (Max - Min);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            if (e.Clicks == 2) { Value = DefaultValue; return; }
            dragging = true;
            Capture = true;
            SetFromX(e.X);
        }
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) SetFromX(e.X);
        base.OnMouseMove(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (dragging) { dragging = false; Capture = false; Invalidate(); }
        base.OnMouseUp(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        float step = (Max - Min) / 40f;
        Value = val + (e.Delta > 0 ? step : -step);
        base.OnMouseWheel(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent != null ? Parent.BackColor : GlassTheme.BgSurface);

        // Header row: title left, value right
        var titleRect = new Rectangle(4, 1, Width - 74, 18);
        var valRect = new Rectangle(Width - 76, 1, 72, 18);
        bool isModified = Math.Abs(val - DefaultValue) > (Max - Min) * 0.005f;
        TextRenderer.DrawText(g, Title, Font, titleRect, isModified ? Color.White : GlassTheme.InkSoft, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        using (var vf = new Font("Consolas", 8.8f, isModified ? FontStyle.Bold : FontStyle.Regular))
            TextRenderer.DrawText(g, FormatValue(val), vf, valRect, isModified ? Color.White : GlassTheme.InkMuted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

        // Glass track
        float ty = 28f;
        float th = 5f;
        var track = new RectangleF(TrackLeft, ty - th / 2f, TrackRight - TrackLeft, th);
        using (var tp = GlassTheme.RoundedRect(track, 2.5f))
        {
            using (var tb = new SolidBrush(Color.FromArgb(24, 255, 255, 255))) g.FillPath(tb, tp);
            using (var pen = new Pen(Color.FromArgb(40, 255, 255, 255), 0.8f)) g.DrawPath(pen, tp);
        }

        // Fill from default or left
        float norm = (Max > Min) ? (val - Min) / (Max - Min) : 0f;
        float defNorm = (Max > Min) ? (DefaultValue - Min) / (Max - Min) : 0f;
        float knobX = TrackLeft + norm * (TrackRight - TrackLeft);
        float zeroX = (Min < 0 && Max > 0) ? (TrackLeft + defNorm * (TrackRight - TrackLeft)) : TrackLeft;
        float fx0 = Math.Min(zeroX, knobX);
        float fw = Math.Abs(knobX - zeroX);
        if (fw > 1f)
        {
            var fillRect = new RectangleF(fx0, ty - th / 2f, fw, th);
            using (var fp = GlassTheme.RoundedRect(fillRect, 2.5f))
            using (var fb = new LinearGradientBrush(fillRect, Color.FromArgb(235, 245, 255), Color.FromArgb(145, 165, 190), LinearGradientMode.Horizontal))
                g.FillPath(fb, fp);
        }

        // Liquid chrome spherical knob
        float kr = (dragging || hover) ? 7.2f : 6.2f;
        var knob = new RectangleF(knobX - kr, ty - kr, kr * 2f, kr * 2f);
        using (var kb = new LinearGradientBrush(knob, Color.White, Color.FromArgb(128, 138, 156), LinearGradientMode.Vertical))
            g.FillEllipse(kb, knob);
        using (var kp = new Pen(Color.FromArgb(230, 255, 255, 255), 1.1f))
            g.DrawEllipse(kp, knob);
        // Tiny specular dot
        g.FillEllipse(Brushes.White, knobX - kr * 0.45f, ty - kr * 0.65f, kr * 0.55f, kr * 0.35f);
    }
}

sealed class GlassToggle : Control
{
    bool isChecked;
    bool hover;
    public event EventHandler CheckedChanged;

    public bool Checked
    {
        get { return isChecked; }
        set
        {
            if (value != isChecked)
            {
                isChecked = value;
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }
    }

    public GlassToggle(string text, bool initial = false)
    {
        Text = text;
        isChecked = initial;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Height = 29;
        Font = new Font("Segoe UI", 9.0f);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (Enabled && e.Button == MouseButtons.Left) Checked = !Checked;
        base.OnMouseDown(e);
    }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent != null ? Parent.BackColor : GlassTheme.BgSurface);

        int pillW = 38, pillH = 20;
        var pill = new RectangleF(Width - pillW - 4, (Height - pillH) / 2f, pillW, pillH);

        var textRect = new Rectangle(2, 0, Width - pillW - 12, Height);
        Color tc = !Enabled ? Color.FromArgb(74, 80, 92) : (hover || isChecked ? GlassTheme.Ink : GlassTheme.InkSoft);
        TextRenderer.DrawText(g, Text, Font, textRect, tc, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        using (var path = GlassTheme.RoundedRect(pill, pillH / 2f))
        {
            if (isChecked && Enabled)
            {
                using (var br = new LinearGradientBrush(pill, Color.FromArgb(195, 206, 224), Color.FromArgb(115, 128, 148), LinearGradientMode.Vertical))
                    g.FillPath(br, path);
                using (var pen = new Pen(Color.FromArgb(195, 255, 255, 255), 1.1f))
                    g.DrawPath(pen, path);
            }
            else
            {
                using (var br = new SolidBrush(Color.FromArgb(hover ? 32 : 20, 255, 255, 255)))
                    g.FillPath(br, path);
                using (var pen = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
                    g.DrawPath(pen, path);
            }
        }

        float d = 14f;
        float kx = isChecked ? (pill.Right - d - 3f) : (pill.X + 3f);
        float ky = pill.Y + (pillH - d) / 2f;
        var knob = new RectangleF(kx, ky, d, d);
        using (var kb = new LinearGradientBrush(knob, Color.White, isChecked ? Color.FromArgb(200, 210, 224) : Color.FromArgb(120, 128, 142), LinearGradientMode.Vertical))
            g.FillEllipse(kb, knob);
    }
}

sealed class GlassSelect : Control
{
    public readonly List<string> Items = new List<string>();
    int selected = -1;
    bool hover;
    public event EventHandler SelectedIndexChanged;

    public int SelectedIndex
    {
        get { return selected; }
        set
        {
            if (value >= -1 && value < Items.Count && value != selected)
            {
                selected = value;
                Invalidate();
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            }
        }
    }

    public override string Text
    {
        get { return (selected >= 0 && selected < Items.Count) ? Items[selected] : ""; }
        set { }
    }

    public GlassSelect(string[] initial = null, int sel = 0)
    {
        if (initial != null) Items.AddRange(initial);
        if (Items.Count > 0) selected = Math.Max(0, Math.Min(sel, Items.Count - 1));
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Height = 32;
        Font = new Font("Segoe UI", 9.0f);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!Enabled || e.Button != MouseButtons.Left || Items.Count == 0) return;
        var menu = new ContextMenuStrip();
        menu.BackColor = Color.FromArgb(16, 18, 26);
        menu.ForeColor = GlassTheme.Ink;
        menu.ShowImageMargin = false;
        menu.Renderer = new DarkMenuRenderer();
        menu.Font = Font;
        for (int i = 0; i < Items.Count; i++)
        {
            int idx = i;
            var mi = new ToolStripMenuItem(Items[i]);
            mi.ForeColor = (i == selected) ? Color.White : GlassTheme.InkSoft;
            mi.BackColor = (i == selected) ? Color.FromArgb(34, 38, 52) : Color.FromArgb(16, 18, 26);
            mi.Click += (s, ev) => SelectedIndex = idx;
            menu.Items.Add(mi);
        }
        menu.Show(this, new Point(0, Height + 2));
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent != null ? Parent.BackColor : GlassTheme.BgSurface);

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = GlassTheme.RoundedRect(r, 9))
        using (var bg = new SolidBrush(Color.FromArgb(14, 16, 23)))
            g.FillPath(bg, path);

        GlassTheme.DrawGlassBox(g, r, 9, Enabled ? (hover ? 32 : 20) : 10, Enabled ? 8 : 4, Enabled ? (hover ? 120 : 70) : 30, 18);

        var tr = new Rectangle(10, 0, Width - 30, Height);
        TextRenderer.DrawText(g, Text, Font, tr, Enabled ? GlassTheme.Ink : GlassTheme.InkMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        // Minimalist chevron
        float cx = Width - 15f, cy = Height / 2f - 1.5f;
        using (var pen = new Pen(Enabled ? GlassTheme.InkSoft : GlassTheme.InkMuted, 1.5f))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
            g.DrawLine(pen, cx - 4f, cy, cx, cy + 4f);
            g.DrawLine(pen, cx, cy + 4f, cx + 4f, cy);
        }
    }

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var r = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                using (var br = new SolidBrush(Color.FromArgb(46, 52, 68))) e.Graphics.FillRectangle(br, r);
            }
            else
            {
                using (var br = new SolidBrush(e.Item.BackColor)) e.Graphics.FillRectangle(br, r);
            }
        }
    }

    sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Color.FromArgb(16, 18, 26); } }
        public override Color MenuBorder { get { return Color.FromArgb(72, 78, 94); } }
    }
}

sealed class FilterTile : Control
{
    public readonly FilterPreset Preset;
    bool selected, hover;

    public bool Selected
    {
        get { return selected; }
        set { if (selected != value) { selected = value; Invalidate(); } }
    }

    public FilterTile(FilterPreset preset)
    {
        Preset = preset;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Size = new Size(140, 56);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent != null ? Parent.BackColor : GlassTheme.BgSurface);

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var p = GlassTheme.RoundedRect(r, 11))
        using (var bg = new SolidBrush(Color.FromArgb(selected ? 24 : 15, selected ? 28 : 17, selected ? 38 : 24)))
            g.FillPath(bg, p);

        GlassTheme.DrawGlassBox(g, r, 11, selected ? 44 : (hover ? 28 : 18), selected ? 18 : 8, selected ? 205 : (hover ? 115 : 58), selected ? 72 : 18);

        // Color gradient swatch strip at top
        var sw = new RectangleF(8f, 8f, Width - 16f, 6f);
        using (var sp = GlassTheme.RoundedRect(sw, 3f))
        using (var sb = new LinearGradientBrush(sw, Preset.SwatchA, Preset.SwatchC, LinearGradientMode.Horizontal))
        {
            var cb = new ColorBlend(3);
            cb.Colors = new[] { Preset.SwatchA, Preset.SwatchB, Preset.SwatchC };
            cb.Positions = new[] { 0f, 0.52f, 1f };
            sb.InterpolationColors = cb;
            g.FillPath(sb, sp);
        }

        using (var fn = new Font("Segoe UI Semibold", 8.8f))
            TextRenderer.DrawText(g, Preset.Name, fn, new Rectangle(7, 17, Width - 14, 18),
                selected ? Color.White : GlassTheme.Ink, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        using (var fs = new Font("Segoe UI", 7.8f))
            TextRenderer.DrawText(g, Preset.Subtitle, fs, new Rectangle(7, 34, Width - 14, 16),
                GlassTheme.InkMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
