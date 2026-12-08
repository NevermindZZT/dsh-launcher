using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DshLauncher;

internal sealed class TrayMenuEntry
{
    public TrayMenuEntry(string text, Action? action = null, bool separator = false)
    {
        Text = text;
        Action = action;
        IsSeparator = separator;
    }

    public string Text { get; set; }
    public Action? Action { get; }
    public bool IsSeparator { get; }
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// 托盘右键菜单独立弹窗：使用原生 WinForms 按钮保证每行悬停反馈可靠，
/// 并基于目标显示器 DPI 按 96-DPI 逻辑尺寸精确缩放。
/// </summary>
internal sealed class ThemedTrayMenuWindow : Form
{
    private readonly IReadOnlyList<TrayMenuEntry> _entries;
    private readonly FlowLayoutPanel _list = new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        Margin = new Padding(0),
    };
    private ThemeHelper.Palette _palette;
    private Point _anchor;
    private int _dpi = UiScale.BaseDpi;

    public ThemedTrayMenuWindow(IReadOnlyList<TrayMenuEntry> entries, ThemeHelper.Palette palette)
    {
        _entries = entries;
        _palette = palette;
        _anchor = Cursor.Position;
        _dpi = UiScale.GetDpiForPoint(_anchor);

        FormBorderStyle = FormBorderStyle.None;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Font = UiScale.CreateUiFont(9.5f);
        TopMost = true;
        BackColor = palette.SurfaceAlt;
        DoubleBuffered = true;
        Controls.Add(_list);
        Deactivate += (_, _) => { if (!IsDisposed) Close(); };
        Resize += (_, _) => UpdateRegion();
        Paint += OnFormPaint;
        DpiChanged += (_, e) =>
        {
            _dpi = e.DeviceDpiNew;
            RebuildLayout();
        };
        ThemeHelper.PagePaletteChanged += OnPagePaletteChanged;
        FormClosed += (_, _) => ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
        RebuildLayout();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (DeviceDpi > 0) _dpi = DeviceDpi;
        UpdateRegion();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) UpdateRegion();
    }

    public void ShowAt(Point point)
    {
        _anchor = point;
        _dpi = UiScale.GetDpiForPoint(point);
        if (!IsHandleCreated) CreateHandle();
        Location = new Point(point.X, point.Y);
        if (DeviceDpi > 0) _dpi = DeviceDpi;
        RebuildLayout();
        var area = Screen.FromPoint(point).WorkingArea;
        var x = point.X;
        var y = point.Y - Height;
        if (y < area.Top) y = point.Y;
        Location = ClampLocation(new Point(x, y), area);
        Show();
        Activate();
    }

    public void RefreshMenu()
    {
        if (IsDisposed) return;
        RebuildLayout();
        if (Visible) Location = ClampLocation(_anchor, Screen.FromPoint(_anchor).WorkingArea);
    }

    private void OnPagePaletteChanged(ThemeHelper.Palette palette)
    {
        if (IsDisposed) return;
        try
        {
            if (IsHandleCreated && InvokeRequired)
            {
                BeginInvoke(() => OnPagePaletteChanged(palette));
                return;
            }
            _palette = palette;
            BackColor = palette.SurfaceAlt;
            RebuildLayout();
            Invalidate(true);
        }
        catch
        {
            // 菜单关闭与主题切换竞态时忽略
        }
    }

    private void OnFormPaint(object? sender, PaintEventArgs e)
    {
        if (Width <= 2 || Height <= 2) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(_palette.Border, 1f);
        using var path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), UiScale.Px(8, _dpi));
        e.Graphics.DrawPath(pen, path);
    }

    private void RebuildLayout()
    {
        var dpi = _dpi;
        _list.SuspendLayout();
        _list.Controls.Clear();
        _list.Padding = UiScale.Pad(5, 5, 5, 5, dpi);

        var width = CalculateWidth(dpi);
        var rowHeight = UiScale.Px(30, dpi);
        var rowPad = UiScale.Pad(10, 0, 10, 0, dpi);
        var rowMargin = UiScale.Pad(1, 1, 1, 1, dpi);
        var sepMargin = UiScale.Pad(6, 4, 6, 4, dpi);
        var sepWidth = Math.Max(40, width - UiScale.Px(12, dpi));
        var isDark = _palette.WindowBack.GetBrightness() < 0.55f;
        var hover = isDark ? ThemeHelper.Lighten(_palette.Surface, 10) : ThemeHelper.Darken(_palette.Surface, 6);

        foreach (var entry in _entries)
        {
            if (entry.IsSeparator)
            {
                _list.Controls.Add(new Panel
                {
                    Width = sepWidth,
                    Height = 1,
                    Margin = sepMargin,
                    BackColor = _palette.Border,
                });
                continue;
            }

            var button = new Button
            {
                Text = entry.Text,
                Tag = entry,
                Width = width,
                Height = rowHeight,
                AutoSize = false,
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = rowPad,
                Margin = rowMargin,
                TabStop = false,
                Enabled = entry.Enabled,
                BackColor = _palette.SurfaceAlt,
                ForeColor = entry.Enabled ? _palette.Text : _palette.MutedText,
                FlatAppearance = { BorderSize = 0 },
            };
            var normal = _palette.SurfaceAlt;
            button.MouseEnter += (_, _) =>
            {
                if (button.Enabled) button.BackColor = hover;
            };
            button.MouseLeave += (_, _) => button.BackColor = normal;
            button.Click += (_, _) =>
            {
                if (!button.Enabled || entry.Action == null) return;
                Close();
                entry.Action();
            };
            _list.Controls.Add(button);
        }
        _list.ResumeLayout(true);
        PerformLayout();
        UpdateRegion();
    }

    private int CalculateWidth(int dpi)
    {
        var max = 0;
        using var g = IsHandleCreated ? CreateGraphics() : null;
        foreach (var entry in _entries)
        {
            if (entry.IsSeparator) continue;
            var measured = g != null
                ? TextRenderer.MeasureText(g, entry.Text, Font).Width
                : TextRenderer.MeasureText(entry.Text, Font).Width;
            max = Math.Max(max, measured);
        }
        return Math.Max(UiScale.Px(188, dpi), max + UiScale.Px(34, dpi));
    }

    private Point ClampLocation(Point point, Rectangle area)
    {
        return new Point(
            Math.Clamp(point.X, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(point.Y, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    private void UpdateRegion()
    {
        if (!IsHandleCreated || Width <= 2 || Height <= 2) return;
        using var path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), UiScale.Px(8, _dpi));
        var next = new Region(path);
        var previous = Region;
        Region = next;
        previous?.Dispose();
    }

    private static GraphicsPath RoundedPath(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(Math.Max(2, radius * 2), Math.Min(bounds.Width, bounds.Height));
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
