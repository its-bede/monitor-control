using System.Drawing.Drawing2D;

namespace MonitorControl;

/// <summary>
/// Click-through, always-on-top colored frame around a whole monitor, with the monitor
/// name in a small badge. Used to show which monitor a Stream Deck dial is bound to.
/// </summary>
internal sealed class IdentifyOverlay : Form
{
    private static readonly Color KeyColor = Color.FromArgb(1, 2, 3);
    private readonly System.Windows.Forms.Timer _hideTimer = new();
    private Color _frameColor;
    private int _thickness;
    private string _label = "";
    private Rectangle _physicalBounds;

    public IdentifyOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = KeyColor;
        TransparencyKey = KeyColor;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); Hide(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                          | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    /// <summary>Show the frame on <paramref name="bounds"/> (physical pixels).</summary>
    /// <param name="duration">Auto-hide delay; <see cref="TimeSpan.Zero"/> keeps it visible until <see cref="Hide"/>.</param>
    public void ShowFrame(Rectangle bounds, Color color, int thickness, string label, TimeSpan duration)
    {
        _physicalBounds = bounds;
        _frameColor = color;
        _thickness = Math.Max(2, thickness);
        _label = label;

        if (!Visible) Show();
        // SetWindowPos with physical coordinates; avoids WinForms DPI rescaling across monitors.
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        Invalidate();

        _hideTimer.Stop();
        if (duration > TimeSpan.Zero)
        {
            _hideTimer.Interval = (int)Math.Max(100, duration.TotalMilliseconds);
            _hideTimer.Start();
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_DPICHANGED)
        {
            // Keep our physical bounds; don't let WinForms rescale the window.
            if (_physicalBounds != Rectangle.Empty)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, _physicalBounds.X, _physicalBounds.Y,
                    _physicalBounds.Width, _physicalBounds.Height, Native.SWP_NOACTIVATE);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(KeyColor);
        var rect = ClientRectangle;

        using (var brush = new SolidBrush(_frameColor))
        {
            g.FillRectangle(brush, 0, 0, rect.Width, _thickness);
            g.FillRectangle(brush, 0, rect.Height - _thickness, rect.Width, _thickness);
            g.FillRectangle(brush, 0, 0, _thickness, rect.Height);
            g.FillRectangle(brush, rect.Width - _thickness, 0, _thickness, rect.Height);
        }

        if (string.IsNullOrEmpty(_label)) return;

        // Badge with the monitor name, attached to the top edge. No anti-aliasing:
        // blended edge pixels would show up as dark fringes against the transparency key.
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
        using var font = new Font("Segoe UI", 20f, FontStyle.Bold, GraphicsUnit.Pixel);
        var size = TextRenderer.MeasureText(g, _label, font);
        var badge = new Rectangle((rect.Width - size.Width) / 2 - 16, _thickness - 1, size.Width + 32, size.Height + 12);
        using (var brush = new SolidBrush(_frameColor)) g.FillRectangle(brush, badge);
        var textColor = _frameColor.GetBrightness() > 0.6f ? Color.Black : Color.White;
        TextRenderer.DrawText(g, _label, font, badge, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hideTimer.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Keeps one overlay per monitor id. Must be used on the UI thread.</summary>
internal sealed class OverlayManager : IDisposable
{
    private readonly Dictionary<string, IdentifyOverlay> _overlays = [];
    private readonly SettingsStore _store;
    private AppSettings _settings => _store.Current;

    public OverlayManager(SettingsStore store) => _store = store;

    /// <param name="label">Text in the badge; defaults to the monitor name.</param>
    /// <param name="thickness">Frame thickness; defaults to the configured value (used for previews).</param>
    public void Show(MonitorState monitor, Color? color, TimeSpan duration, string? label = null, int? thickness = null)
    {
        if (!_overlays.TryGetValue(monitor.Id, out var overlay) || overlay.IsDisposed)
        {
            overlay = new IdentifyOverlay();
            _overlays[monitor.Id] = overlay;
        }
        overlay.ShowFrame(monitor.Bounds, color ?? DefaultColor, thickness ?? _settings.FrameThickness,
            label ?? monitor.Name, duration);
    }

    public void Hide(string? monitorId)
    {
        foreach (var (id, overlay) in _overlays)
        {
            if (monitorId == null || id.Equals(monitorId, StringComparison.OrdinalIgnoreCase))
                overlay.Hide();
        }
    }

    public Color DefaultColor => TryParseColor(_settings.FrameColor) ?? Color.DeepSkyBlue;

    public static Color? TryParseColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return ColorTranslator.FromHtml(text.Trim()); }
        catch { return null; }
    }

    public void Dispose()
    {
        foreach (var overlay in _overlays.Values) overlay.Dispose();
        _overlays.Clear();
    }
}
