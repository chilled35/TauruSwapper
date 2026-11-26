using System.Drawing.Drawing2D;

namespace TauruSwapper;

/// <summary>
/// Full-screen overview of one monitor's desktops (opened with a four-finger swipe up).
/// Each desktop shows a snapshot of how it looked when last left, and the apps on it.
/// Click a desktop or app to go there; drag an app onto another desktop to move it.
/// </summary>
internal sealed class OverviewForm : Form
{
    private const int Desks = Config.NumDesktops;

    private static readonly Color Background = Color.FromArgb(28, 28, 32);
    private static readonly Color TileEmpty = Color.FromArgb(44, 44, 50);
    private static readonly Color TextMain = Color.FromArgb(235, 235, 240);
    private static readonly Color TextDim = Color.FromArgb(150, 150, 160);
    private static readonly Color Accent = Color.FromArgb(76, 160, 255);
    private static readonly Color RowHover = Color.FromArgb(58, 58, 66);

    private readonly DesktopManager _desks;
    private readonly int _monitor;
    private readonly Rectangle _monitorBounds;
    private readonly Dictionary<IntPtr, Bitmap?> _icons = new();
    private readonly List<IntPtr>[] _windows = new List<IntPtr>[Desks];
    private readonly Rectangle[] _tiles = new Rectangle[Desks];
    private readonly Rectangle[] _columns = new Rectangle[Desks];
    private readonly int[] _overflow = new int[Desks];
    private readonly List<(IntPtr Hwnd, int Desk, Rectangle Rect)> _rows = new();

    private Font _headerFont = null!;
    private Font _labelFont = null!;
    private Font _itemFont = null!;
    private int _rowHeight;

    private Point _mouse;
    private IntPtr _pressItem;
    private int _pressDesk = -1;
    private Point _pressPoint;
    private bool _pressed;
    private bool _dragging;
    private int _dropDesk = -1;
    private bool _closing;

    public OverviewForm(DesktopManager desks, int monitor)
    {
        _desks = desks;
        _monitor = monitor;
        _monitorBounds = desks.Monitors[monitor].Bounds;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        BackColor = Background;
        Text = "TauruSwapper overview";
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        Bounds = _monitorBounds;

        LoadWindows();
        BuildFonts();
    }

    public int Monitor => _monitor;

    // ---------------------------------------------------------------- data and layout

    private void LoadWindows()
    {
        for (int d = 0; d < Desks; d++)
        {
            _windows[d] = _desks.WindowsOn(_monitor, d);
        }
    }

    private Bitmap? IconFor(IntPtr hwnd)
    {
        if (!_icons.TryGetValue(hwnd, out var icon))
        {
            icon = Native.WindowIcon(hwnd);
            _icons[hwnd] = icon;
        }
        return icon;
    }

    private void BuildFonts()
    {
        // sized from the monitor rather than DPI, so it looks the same on every screen
        float h = Math.Max(600, ClientSize.Height);
        _headerFont?.Dispose();
        _labelFont?.Dispose();
        _itemFont?.Dispose();
        _headerFont = new Font("Segoe UI", h / 48f, FontStyle.Regular, GraphicsUnit.Pixel);
        _labelFont = new Font("Segoe UI Semibold", h / 60f, FontStyle.Regular, GraphicsUnit.Pixel);
        _itemFont = new Font("Segoe UI", h / 70f, FontStyle.Regular, GraphicsUnit.Pixel);
        _rowHeight = (int)(h / 70f * 2.1f);
    }

    private void DoLayout()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        int margin = w / 32;
        int gap = w / 64;
        int top = (int)(h * 0.1);
        int tileW = (w - 2 * margin - (Desks - 1) * gap) / Desks;
        int tileH = _monitorBounds.Width > 0 ? tileW * _monitorBounds.Height / _monitorBounds.Width : tileW * 9 / 16;
        int labelH = (int)(_labelFont.Height * 1.8);

        _rows.Clear();
        for (int d = 0; d < Desks; d++)
        {
            int x = margin + d * (tileW + gap);
            _tiles[d] = new Rectangle(x, top, tileW, tileH);
            _columns[d] = new Rectangle(x - gap / 2, top - gap / 2, tileW + gap, h - top);

            int y = top + tileH + labelH;
            int shown = 0;
            foreach (var hwnd in _windows[d])
            {
                if (y + _rowHeight > h - margin)
                {
                    break;
                }
                _rows.Add((hwnd, d, new Rectangle(x, y, tileW, _rowHeight)));
                y += _rowHeight;
                shown++;
            }
            _overflow[d] = _windows[d].Count - shown;
        }
    }

    private int ColumnAt(Point p)
    {
        for (int d = 0; d < Desks; d++)
        {
            if (_columns[d].Contains(p))
            {
                return d;
            }
        }
        return -1;
    }

    private (IntPtr Hwnd, int Desk) RowAt(Point p)
    {
        foreach (var row in _rows)
        {
            if (row.Rect.Contains(p))
            {
                return (row.Hwnd, row.Desk);
            }
        }
        return (IntPtr.Zero, -1);
    }

    // ---------------------------------------------------------------- window behaviour

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = _monitorBounds;
        BuildFonts();
        DoLayout();
        Invalidate();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // stay exactly over the monitor instead of letting Windows resize us
        e.Cancel = true;
        base.OnDpiChanged(e);
        Bounds = _monitorBounds;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_labelFont != null)
        {
            BuildFonts();
            DoLayout();
            Invalidate();
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // clicked somewhere else (e.g. another monitor): get out of the way
        if (!_dragging)
        {
            CloseOverview();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            CloseOverview();
        }
        else if (e.KeyCode >= Keys.D1 && e.KeyCode < Keys.D1 + Desks)
        {
            GoTo(e.KeyCode - Keys.D1, IntPtr.Zero);
        }
    }

    public void CloseOverview()
    {
        if (_closing)
        {
            return;
        }
        _closing = true;
        Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        foreach (var icon in _icons.Values)
        {
            icon?.Dispose();
        }
        _icons.Clear();
        _headerFont.Dispose();
        _labelFont.Dispose();
        _itemFont.Dispose();
        base.OnFormClosed(e);
    }

    private void GoTo(int desk, IntPtr window)
    {
        if (_closing)
        {
            return;
        }
        _closing = true; // before Hide(), so losing focus doesn't close us early
        Hide();
        if (desk == _desks.Monitors[_monitor].Current)
        {
            if (window != IntPtr.Zero)
            {
                DesktopManager.ActivateWindow(window);
            }
        }
        else
        {
            // the snapshot was taken when the overview opened, so don't take one now
            _desks.SwitchMonitorToDesk(_monitor, desk, window, capture: false);
        }
        if (!IsDisposed)
        {
            Close();
        }
    }

    // ---------------------------------------------------------------- mouse

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        _pressed = true;
        _pressPoint = e.Location;
        (_pressItem, int rowDesk) = RowAt(e.Location);
        _pressDesk = _pressItem != IntPtr.Zero ? rowDesk : ColumnAt(e.Location);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mouse = e.Location;
        if (_pressed && _pressItem != IntPtr.Zero && !_dragging)
        {
            var drag = SystemInformation.DragSize;
            if (Math.Abs(e.X - _pressPoint.X) > drag.Width || Math.Abs(e.Y - _pressPoint.Y) > drag.Height)
            {
                _dragging = true;
                Capture = true;
                Cursor = Cursors.SizeAll;
            }
        }
        if (_dragging)
        {
            _dropDesk = ColumnAt(e.Location);
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_pressed)
        {
            return;
        }
        _pressed = false;
        if (_dragging)
        {
            _dragging = false;
            Capture = false;
            Cursor = Cursors.Default;
            int target = ColumnAt(e.Location);
            if (target >= 0 && target != _pressDesk)
            {
                _desks.MoveWindowToDesk(_pressItem, target);
                LoadWindows();
                DoLayout();
            }
            _pressItem = IntPtr.Zero;
            _dropDesk = -1;
            Invalidate();
            return;
        }
        if (_pressItem != IntPtr.Zero)
        {
            var (hwnd, desk) = RowAt(e.Location);
            if (hwnd == _pressItem)
            {
                GoTo(desk, hwnd);
            }
            _pressItem = IntPtr.Zero;
            return;
        }
        int column = ColumnAt(e.Location);
        if (column >= 0 && column == _pressDesk)
        {
            GoTo(column, IntPtr.Zero);
        }
        else if (column < 0 && _pressDesk < 0)
        {
            CloseOverview(); // clicked the background
        }
    }

    // ---------------------------------------------------------------- painting

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        if (_tiles[0].Width == 0)
        {
            DoLayout();
        }

        int current = _desks.Monitors[_monitor].Current;
        int margin = ClientSize.Width / 32;
        TextRenderer.DrawText(g,
            $"Monitor {_monitor + 1}   ·   click a desktop to go there   ·   drag an app to move it   ·   Esc to close",
            _headerFont, new Point(margin, (int)(ClientSize.Height * 0.035)), TextDim);

        int hoverColumn = _dragging ? -1 : ColumnAt(_mouse);
        var (hoverRow, _) = _dragging ? (IntPtr.Zero, -1) : RowAt(_mouse);

        for (int d = 0; d < Desks; d++)
        {
            var tile = _tiles[d];

            if (_dragging && d == _dropDesk && d != _pressDesk)
            {
                using var drop = new SolidBrush(Color.FromArgb(50, Accent));
                g.FillRectangle(drop, _columns[d]);
            }

            var snapshot = _desks.Monitors[_monitor].Snapshots[d];
            if (snapshot != null)
            {
                g.DrawImage(snapshot, tile);
            }
            else
            {
                using var empty = new SolidBrush(TileEmpty);
                g.FillRectangle(empty, tile);
                string note = _windows[d].Count == 0 ? "Empty" : "No preview yet";
                TextRenderer.DrawText(g, note, _labelFont, tile, TextDim,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (d == current)
            {
                using var pen = new Pen(Accent, Math.Max(3, ClientSize.Height / 300f));
                g.DrawRectangle(pen, tile);
            }
            else if (d == hoverColumn && hoverRow == IntPtr.Zero)
            {
                using var pen = new Pen(Color.FromArgb(200, 200, 210), Math.Max(2, ClientSize.Height / 450f));
                g.DrawRectangle(pen, tile);
            }

            string label = $"Desktop {d + 1}" + (d == current ? "   ·   current" : "") +
                           (_windows[d].Count > 0 ? $"   ·   {_windows[d].Count} app{(_windows[d].Count == 1 ? "" : "s")}" : "");
            TextRenderer.DrawText(g, label, _labelFont,
                new Point(tile.Left, tile.Bottom + _labelFont.Height / 3), d == current ? Accent : TextMain);

            if (_overflow[d] > 0)
            {
                var last = _rows.LastOrDefault(r => r.Desk == d);
                int y = last.Hwnd != IntPtr.Zero ? last.Rect.Bottom : tile.Bottom + _labelFont.Height * 2;
                TextRenderer.DrawText(g, $"+{_overflow[d]} more", _itemFont, new Point(tile.Left, y), TextDim);
            }
        }

        foreach (var row in _rows)
        {
            bool beingDragged = _dragging && row.Hwnd == _pressItem;
            if (row.Hwnd == hoverRow && !beingDragged)
            {
                using var hover = new SolidBrush(RowHover);
                g.FillRectangle(hover, row.Rect);
            }
            DrawItem(g, row.Hwnd, row.Rect, beingDragged ? TextDim : TextMain);
        }

        if (_dragging && _pressItem != IntPtr.Zero)
        {
            // ghost of the app being dragged, under the pointer
            int width = Math.Min(_tiles[0].Width, ClientSize.Width / 4);
            var ghost = new Rectangle(_mouse.X - width / 6, _mouse.Y - _rowHeight / 2, width, _rowHeight);
            using var back = new SolidBrush(Color.FromArgb(230, 70, 70, 80));
            using var border = new Pen(Accent, 2);
            g.FillRectangle(back, ghost);
            g.DrawRectangle(border, ghost);
            DrawItem(g, _pressItem, ghost, TextMain);
        }
    }

    private void DrawItem(Graphics g, IntPtr hwnd, Rectangle rect, Color color)
    {
        int pad = _rowHeight / 6;
        int iconSize = _rowHeight - 2 * pad;
        var icon = IconFor(hwnd);
        if (icon != null)
        {
            g.DrawImage(icon, new Rectangle(rect.Left + pad, rect.Top + pad, iconSize, iconSize));
        }
        var textRect = new Rectangle(rect.Left + iconSize + 3 * pad, rect.Top, rect.Width - iconSize - 4 * pad, rect.Height);
        TextRenderer.DrawText(g, Native.WindowTitle(hwnd), _itemFont, textRect, color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }
}
