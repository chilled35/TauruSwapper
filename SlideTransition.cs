using System.Runtime.InteropServices;

namespace TauruSwapper;

/// <summary>
/// macOS-style desktop switching: a full-screen layer over one monitor showing
/// pictures of the current and neighbouring desktops, which follows the fingers
/// and then slides the rest of the way (or springs back) when they lift. The
/// real windows are swapped underneath before the layer is removed.
/// </summary>
internal sealed class SlideController : IDisposable
{
    private const double CommitFraction = 0.33;   // let go past a third of the way: switch
    private const double FlickSpeed = 1.5;        // desktops per second that counts as a flick
    private const long WatchdogMs = 1500;         // no finger news for this long: snap back

    private readonly DesktopManager _desks;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 10 };

    private TransitionForm? _form;
    private int _monitor;
    private int _fromDesk;
    private int _leftDesk = -1;
    private int _rightDesk = -1;
    private double _shown;           // where the layer is, in desktops (+ = towards higher numbers)
    private bool _following;         // fingers are on the touchpad
    private long _lastUpdate;
    private bool _animating;
    private double _animFrom;
    private double _animTo;
    private long _animStart;
    private double _animMs;
    private long _removeAt;
    private bool _switched;
    private int _frames;

    public SlideController(DesktopManager desks)
    {
        _desks = desks;
        _timer.Tick += (_, _) => OnTick();
    }

    public bool Active => _form != null;

    // ---------------------------------------------------------------- following the fingers

    /// <param name="useStoredPicture">
    /// The screen is covered (the overview was just open), so use the stored
    /// picture of the current desktop instead of taking a new one.
    /// </param>
    public void Begin(bool useStoredPicture)
    {
        FinishNow();
        int monitor = _desks.ActiveMonitor();
        _desks.Update();
        int n = Config.NumDesktops;
        int from = _desks.Monitors[monitor].Current;
        int left = from > 0 ? from - 1 : (_desks.Wrap ? n - 1 : -1);
        int right = from < n - 1 ? from + 1 : (_desks.Wrap ? 0 : -1);
        if (!Setup(monitor, left, right, useStoredPicture))
        {
            return;
        }
        _following = true;
        _lastUpdate = Environment.TickCount64;
        _timer.Start(); // for the watchdog
    }

    public void Update(double progress)
    {
        if (_form == null || !_following)
        {
            return;
        }
        _lastUpdate = Environment.TickCount64;
        _shown = Resist(progress);
        _form.SetOffset(_shown);
    }

    public void End(double progress, double velocity)
    {
        if (_form == null || !_following)
        {
            return;
        }
        _following = false;
        int dir = progress > 0.02 ? 1 : progress < -0.02 ? -1 : Math.Sign(velocity);
        int target = dir > 0 ? _rightDesk : dir < 0 ? _leftDesk : -1;
        bool commit = target >= 0 &&
                      (Math.Abs(progress) >= CommitFraction ||
                       (velocity * dir >= FlickSpeed && Math.Abs(progress) > 0.04));
        if (commit)
        {
            Log.Write($"Slide: monitor {_monitor + 1} desktop {_fromDesk + 1} -> {target + 1} " +
                      $"(let go at {Math.Abs(progress):P0}, speed {velocity:F1})");
            SwitchUnderneath(target);
            AnimateTo(dir, 110 + 220 * (1 - Math.Min(1, Math.Abs(_shown))));
        }
        else
        {
            Log.Write($"Slide: monitor {_monitor + 1} stayed on desktop {_fromDesk + 1} " +
                      $"(let go at {Math.Abs(progress):P0}, speed {velocity:F1})");
            AnimateTo(0, 120 + 160 * Math.Min(1, Math.Abs(_shown)));
        }
    }

    // ---------------------------------------------------------------- hotkeys

    /// <summary>Play a whole slide to <paramref name="target"/> (for keyboard switching).</summary>
    public void PlaySwitch(int monitor, int target, int dir, bool useStoredPicture)
    {
        FinishNow();
        int from = _desks.Monitors[monitor].Current;
        if (target == from)
        {
            return;
        }
        if (!Setup(monitor, dir < 0 ? target : -1, dir > 0 ? target : -1, useStoredPicture))
        {
            _desks.SwitchMonitorToDesk(monitor, target, IntPtr.Zero, capture: false);
            return;
        }
        Log.Write($"Slide: monitor {monitor + 1} desktop {from + 1} -> {target + 1} (keyboard)");
        SwitchUnderneath(target);
        AnimateTo(dir, 300);
    }

    // ---------------------------------------------------------------- internals

    private bool Setup(int monitor, int left, int right, bool useStoredPicture)
    {
        var state = _desks.Monitors[monitor];
        var size = state.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return false;
        }
        _monitor = monitor;
        _fromDesk = state.Current;
        _leftDesk = left;
        _rightDesk = right;
        _shown = 0;
        _switched = false;
        _animating = false;
        _removeAt = 0;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Bitmap? current = useStoredPicture ? null : _desks.CaptureSnapshot(monitor, returnFull: true);
        long captured = clock.ElapsedMilliseconds;
        current ??= Picture(state, _fromDesk, size);
        using (current)
        using (var leftPic = left >= 0 ? Picture(state, left, size) : null)
        using (var rightPic = right >= 0 ? Picture(state, right, size) : null)
        {
            long pictures = clock.ElapsedMilliseconds;
            _form = new TransitionForm(state.Bounds, current, leftPic, rightPic);
            long converted = clock.ElapsedMilliseconds;
            _form.ShowOver();
            Log.Write($"Slide: ready in {clock.ElapsedMilliseconds} ms (capture {captured}, pictures {pictures - captured}, " +
                      $"convert {converted - pictures}, show {clock.ElapsedMilliseconds - converted})");
        }
        return true;
    }

    /// <summary>A desktop's stored picture at full monitor size, or a labelled placeholder.</summary>
    private static Bitmap Picture(MonitorState state, int desk, Size size)
    {
        var bmp = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        var snapshot = state.Snapshots[desk];
        if (snapshot != null)
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(snapshot, 0, 0, size.Width, size.Height);
        }
        else
        {
            g.Clear(Color.FromArgb(32, 32, 38));
            using var font = new Font("Segoe UI", Math.Max(16, size.Height / 30f), GraphicsUnit.Pixel);
            TextRenderer.DrawText(g, $"Desktop {desk + 1}", font, new Rectangle(Point.Empty, size),
                Color.FromArgb(150, 150, 160), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        return bmp;
    }

    /// <summary>Follow the fingers; past the first/last desktop, stretch a little then resist.</summary>
    private double Resist(double p)
    {
        bool open = p > 0 ? _rightDesk >= 0 : _leftDesk >= 0;
        if (open)
        {
            return Math.Clamp(p, -1, 1);
        }
        double a = Math.Abs(p);
        return Math.Sign(p) * 0.12 * (1 - 1 / (1 + a * 4));
    }

    private void SwitchUnderneath(int target)
    {
        // swap the real windows now, while the layer hides them, so they've
        // had time to draw by the time it's removed
        _desks.SwitchMonitorToDesk(_monitor, target, IntPtr.Zero, capture: false);
        _switched = true;
    }

    private void AnimateTo(double to, double ms)
    {
        _animFrom = _shown;
        _animTo = to;
        _animStart = Environment.TickCount64;
        _animMs = Math.Max(60, ms);
        _animating = true;
        _timer.Start();
    }

    private void OnTick()
    {
        long now = Environment.TickCount64;
        if (_form == null)
        {
            _timer.Stop();
            return;
        }
        if (_following)
        {
            if (now - _lastUpdate > WatchdogMs)
            {
                // lost track of the fingers: put things back
                Log.Write("Slide: no touchpad updates, springing back");
                _following = false;
                AnimateTo(0, 150);
            }
            return;
        }
        if (_animating)
        {
            double t = Math.Min(1, (now - _animStart) / _animMs);
            double eased = 1 - Math.Pow(1 - t, 3); // ease out
            _shown = _animFrom + (_animTo - _animFrom) * eased;
            _form.SetOffset(_shown);
            _frames++;
            if (t >= 1)
            {
                Log.Write($"Slide: animation {_animMs:F0} ms, {_frames} frames");
                _frames = 0;
                _animating = false;
                // a moment for the real windows to finish drawing underneath
                _removeAt = now + (_switched ? 60 : 0);
            }
            return;
        }
        if (now >= _removeAt)
        {
            RemoveLayer();
        }
    }

    private void RemoveLayer()
    {
        _timer.Stop();
        var form = _form;
        _form = null;
        _following = false;
        _animating = false;
        form?.Close();
        form?.Dispose();
    }

    /// <summary>Jump any running slide to its end (a new one is starting).</summary>
    public void FinishNow()
    {
        if (_form == null)
        {
            return;
        }
        if (_following)
        {
            _following = false; // abandoned mid-swipe: nothing was switched
        }
        RemoveLayer();
    }

    public void Dispose()
    {
        FinishNow();
        _timer.Dispose();
    }
}

/// <summary>The full-screen layer itself. Draws with BitBlt so it keeps up with the fingers.</summary>
internal sealed class TransitionForm : Form
{
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SRCCOPY = 0x00CC0020;

    private readonly Rectangle _bounds;
    private readonly GdiPicture _current;
    private readonly GdiPicture? _left;
    private readonly GdiPicture? _right;
    private readonly IntPtr _gapBrush;
    private double _offset;

    public TransitionForm(Rectangle bounds, Bitmap current, Bitmap? left, Bitmap? right)
    {
        _bounds = bounds;
        _current = new GdiPicture(current);
        _left = left != null ? new GdiPicture(left) : null;
        _right = right != null ? new GdiPicture(right) : null;
        _gapBrush = CreateSolidBrush(0x00141414);

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Text = "TauruSwapper slide";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque, true);
        DoubleBuffered = false;
        Bounds = bounds;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public void ShowOver()
    {
        Show();
        Bounds = _bounds;
        Update();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        e.Cancel = true;
        base.OnDpiChanged(e);
        Bounds = _bounds;
    }

    public void SetOffset(double offset)
    {
        _offset = offset;
        Invalidate();
        Update(); // paint now rather than when the message queue gets round to it
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        int gap = Math.Max(8, w / 60);           // dark gap between desktops, as on a Mac
        int step = w + gap;
        int x = (int)Math.Round(-_offset * step);
        IntPtr hdc = e.Graphics.GetHdc();
        try
        {
            BitBlt(hdc, x, 0, _current.Width, _current.Height, _current.Dc, 0, 0, SRCCOPY);
            if (x < 0)
            {
                Fill(hdc, x + w, x + w + gap, h);
                if (_right != null)
                {
                    BitBlt(hdc, x + step, 0, _right.Width, _right.Height, _right.Dc, 0, 0, SRCCOPY);
                }
                else
                {
                    Fill(hdc, x + step, w, h);
                }
            }
            else if (x > 0)
            {
                Fill(hdc, x - gap, x, h);
                if (_left != null)
                {
                    BitBlt(hdc, x - step, 0, _left.Width, _left.Height, _left.Dc, 0, 0, SRCCOPY);
                }
                else
                {
                    Fill(hdc, 0, x - gap, h);
                }
            }
        }
        finally
        {
            e.Graphics.ReleaseHdc(hdc);
        }
    }

    private void Fill(IntPtr hdc, int left, int right, int height)
    {
        left = Math.Max(0, left);
        right = Math.Min(ClientSize.Width, right);
        if (right <= left)
        {
            return;
        }
        var rect = new RECT { Left = left, Top = 0, Right = right, Bottom = height };
        FillRect(hdc, ref rect, _gapBrush);
    }

    private bool _released;

    protected override void Dispose(bool disposing)
    {
        if (!_released)
        {
            _released = true;
            _current.Dispose();
            _left?.Dispose();
            _right?.Dispose();
            DeleteObject(_gapBrush);
        }
        base.Dispose(disposing);
    }

    /// <summary>A picture held as a GDI bitmap in a memory DC, ready to BitBlt.</summary>
    private sealed class GdiPicture : IDisposable
    {
        private readonly IntPtr _bitmap;
        private readonly IntPtr _old;

        public GdiPicture(Bitmap source)
        {
            Width = source.Width;
            Height = source.Height;
            _bitmap = source.GetHbitmap();
            Dc = CreateCompatibleDC(IntPtr.Zero);
            _old = SelectObject(Dc, _bitmap);
        }

        public IntPtr Dc { get; }
        public int Width { get; }
        public int Height { get; }

        public void Dispose()
        {
            SelectObject(Dc, _old);
            DeleteObject(_bitmap);
            DeleteDC(Dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr src, int x1, int y1, uint rop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);
}
