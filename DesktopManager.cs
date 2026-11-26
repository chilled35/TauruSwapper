using static TauruSwapper.Native;

namespace TauruSwapper;

[Flags]
internal enum WinFlags
{
    None = 0,
    WasIconic = 1,       // the window was already minimised when its desktop was left
    ForcedMinimized = 2, // we minimised it ("show windows from all desktops" mode)
    Hidden = 4,          // we hid it
    WasMaximized = 8,    // it was maximised when we minimised it
}

internal sealed class MonitorState
{
    public MonitorState(IntPtr handle, Rectangle bounds)
    {
        Handle = handle;
        Bounds = bounds;
        for (int i = 0; i < Desktops.Length; i++)
        {
            Desktops[i] = new List<IntPtr>();
        }
    }

    public IntPtr Handle { get; }

    /// <summary>Monitor area in physical pixels.</summary>
    public Rectangle Bounds { get; }

    /// <summary>What each desktop looked like when it was last left (in memory only).</summary>
    public Bitmap?[] Snapshots { get; } = new Bitmap?[Config.NumDesktops];

    public void DisposeSnapshots()
    {
        for (int i = 0; i < Snapshots.Length; i++)
        {
            Snapshots[i]?.Dispose();
            Snapshots[i] = null;
        }
    }
    public List<IntPtr>[] Desktops { get; } = new List<IntPtr>[Config.NumDesktops];
    public int Current { get; set; }
    public IntPtr[] LastActive { get; } = new IntPtr[Config.NumDesktops];
    public List<IntPtr>?[] ZOrder { get; } = new List<IntPtr>?[Config.NumDesktops];
    public long SuppressForegroundUntil { get; set; }
}

/// <summary>
/// Window management: each monitor has its own set of desktops, and switching a
/// desktop only hides/shows windows on that monitor. (Approach adapted from the
/// original project credited in README.md.)
/// </summary>
internal sealed class DesktopManager
{
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
    };

    private readonly Dictionary<IntPtr, WinFlags> _flags = new();
    private readonly string _hiddenListPath;
    private readonly object _lock = new();
    private readonly WinEventProc _foregroundProc;
    private IntPtr _foregroundHook;
    private bool _suppressForeground;
    private bool _showAllTaskbar;

    public DesktopManager(string hiddenListPath)
    {
        _hiddenListPath = hiddenListPath;
        _foregroundProc = OnForegroundChanged;
        InitMonitors();
    }

    public List<MonitorState> Monitors { get; } = new();

    public event Action? Changed;

    public bool ShowAllTaskbar
    {
        get => _showAllTaskbar;
        set
        {
            if (_showAllTaskbar == value)
            {
                return;
            }
            _showAllTaskbar = value;
            UpdateForegroundHook();
            ApplyAll();
        }
    }

    private void InitMonitors()
    {
        foreach (var old in Monitors)
        {
            old.DisposeSnapshots();
        }
        Monitors.Clear();
        foreach (var screen in Screen.AllScreens.OrderBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top))
        {
            var centre = new POINT
            {
                X = screen.Bounds.Left + screen.Bounds.Width / 2,
                Y = screen.Bounds.Top + screen.Bounds.Height / 2,
            };
            var handle = MonitorFromPoint(centre, MONITOR_DEFAULTTONEAREST);
            if (Monitors.All(m => m.Handle != handle))
            {
                Monitors.Add(new MonitorState(handle, screen.Bounds));
            }
        }
        if (Monitors.Count == 0)
        {
            var primary = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            Monitors.Add(new MonitorState(MonitorFromPoint(default, MONITOR_DEFAULTTONEAREST), primary));
        }
    }

    /// <summary>
    /// Take a picture of the monitor as it is now and keep it as the preview for
    /// its current desktop. Kept in memory only, scaled down. With
    /// <paramref name="returnFull"/>, also hands back the full-size picture
    /// (the caller disposes it).
    /// </summary>
    public Bitmap? CaptureSnapshot(int monitor, bool returnFull = false)
    {
        if (monitor < 0 || monitor >= Monitors.Count)
        {
            return null;
        }
        var state = Monitors[monitor];
        var b = state.Bounds;
        if (b.Width <= 0 || b.Height <= 0)
        {
            return null;
        }
        Bitmap? full = null;
        try
        {
            full = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(full))
            {
                g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
            }
            // big enough to slide in without looking blurry, small enough to keep 4 per monitor
            int w = Math.Min(1600, b.Width);
            int h = Math.Max(1, b.Height * w / b.Width);
            var small = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(full, 0, 0, w, h);
            }
            state.Snapshots[state.Current]?.Dispose();
            state.Snapshots[state.Current] = small;
            if (returnFull)
            {
                var result = full;
                full = null;
                return result;
            }
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException or ArgumentException)
        {
            // e.g. the screen is locked; keep the old preview
            Log.Write($"Snapshot: monitor {monitor + 1} failed: {ex.Message}");
            return null;
        }
        finally
        {
            full?.Dispose();
        }
    }

    /// <summary>
    /// Where a step left/right would go on the monitor under the pointer:
    /// (monitor, target desktop), or null at the first/last desktop without wrapping.
    /// </summary>
    public (int Monitor, int Target)? StepTarget(int delta)
    {
        if (Monitors.Count == 0 || delta == 0)
        {
            return null;
        }
        int monitor = ActiveMonitor();
        int n = Config.NumDesktops;
        int target = Monitors[monitor].Current + delta;
        if (Wrap)
        {
            target = (target % n + n) % n;
        }
        else if (target < 0 || target >= n)
        {
            Log.Write($"Step: monitor {monitor + 1} already on desktop {Monitors[monitor].Current + 1}, nothing further that way");
            return null;
        }
        return (monitor, target);
    }

    /// <summary>The windows on a desktop, for the overview.</summary>
    public List<IntPtr> WindowsOn(int monitor, int desk)
    {
        lock (_lock)
        {
            return Monitors[monitor].Desktops[desk].Where(IsWindow).ToList();
        }
    }

    /// <summary>Move a window to another desktop on the same monitor, showing or hiding it as needed.</summary>
    public void MoveWindowToDesk(IntPtr hwnd, int desk)
    {
        if (desk < 0 || desk >= Config.NumDesktops)
        {
            return;
        }
        lock (_lock)
        {
            if (!Find(hwnd, out int monitor, out int from) || from == desk)
            {
                return;
            }
            var state = Monitors[monitor];
            state.Desktops[from].Remove(hwnd);
            state.Desktops[desk].Add(hwnd);
            if (state.LastActive[from] == hwnd)
            {
                state.LastActive[from] = IntPtr.Zero;
            }
            if (desk == state.Current)
            {
                SetVisibility(hwnd, true);
            }
            else if (from == state.Current)
            {
                SetVisibility(hwnd, false);
            }
            Log.Write($"Move: {Describe(hwnd)} monitor {monitor + 1} desktop {from + 1} -> {desk + 1} (overview)");
            SaveHiddenList();
        }
        Changed?.Invoke();
    }

    /// <summary>Monitors were added, removed or rearranged: show everything and start again.</summary>
    public void ResetMonitors()
    {
        RestoreAll();
        InitMonitors();
        Update();
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- tracking

    private static bool IsValidWindow(IntPtr hwnd)
    {
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if ((style & WS_VISIBLE) == 0 || (exStyle & WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }
        // windows the shell keeps cloaked (suspended store apps, other Windows virtual desktops)
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return false;
        }
        if (ShellClasses.Contains(ClassName(hwnd)))
        {
            return false;
        }
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != (uint)Environment.ProcessId;
    }

    private bool Find(IntPtr hwnd, out int monitor, out int desk)
    {
        for (int m = 0; m < Monitors.Count; m++)
        {
            for (int d = 0; d < Config.NumDesktops; d++)
            {
                if (Monitors[m].Desktops[d].Contains(hwnd))
                {
                    monitor = m;
                    desk = d;
                    return true;
                }
            }
        }
        monitor = -1;
        desk = -1;
        return false;
    }

    private int MonitorIndex(IntPtr monitorHandle) => Monitors.FindIndex(m => m.Handle == monitorHandle);

    private int MonitorFromHwnd(IntPtr hwnd)
    {
        int idx = MonitorIndex(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST));
        return idx < 0 ? 0 : idx;
    }

    /// <summary>The monitor under the mouse pointer (falling back to the active window's monitor).</summary>
    public int ActiveMonitor()
    {
        if (GetCursorPos(out var pt))
        {
            int idx = MonitorIndex(MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST));
            if (idx >= 0)
            {
                return idx;
            }
        }
        var fg = GetForegroundWindow();
        return fg != IntPtr.Zero && IsValidWindow(fg) ? MonitorFromHwnd(fg) : 0;
    }

    private WinFlags GetFlags(IntPtr hwnd) => _flags.TryGetValue(hwnd, out var f) ? f : WinFlags.None;

    private void SetFlags(IntPtr hwnd, WinFlags flags)
    {
        if (flags == WinFlags.None)
        {
            _flags.Remove(hwnd);
        }
        else
        {
            _flags[hwnd] = flags;
        }
    }

    /// <summary>Drop closed windows, follow windows dragged to another monitor, and pick up new windows.</summary>
    public void Update()
    {
        lock (_lock)
        {
            for (int m = 0; m < Monitors.Count; m++)
            {
                var state = Monitors[m];
                for (int d = 0; d < Config.NumDesktops; d++)
                {
                    var desk = state.Desktops[d];
                    for (int i = 0; i < desk.Count;)
                    {
                        var hwnd = desk[i];
                        var flags = GetFlags(hwnd);
                        if (!IsWindow(hwnd))
                        {
                            desk.RemoveAt(i);
                            _flags.Remove(hwnd);
                            continue;
                        }
                        if (d == state.Current && !IsWindowVisible(hwnd))
                        {
                            Log.Write($"Track: dropped {Describe(hwnd)} from monitor {m + 1} desktop {d + 1} (it hid itself)");
                            desk.RemoveAt(i);
                            _flags.Remove(hwnd);
                            continue;
                        }
                        int newMonitor = MonitorFromHwnd(hwnd);
                        bool reshownByUser = d != state.Current &&
                                             (flags & (WinFlags.Hidden | WinFlags.ForcedMinimized)) == 0 &&
                                             IsWindowVisible(hwnd) && !IsIconic(hwnd);
                        if (newMonitor != m || reshownByUser)
                        {
                            Log.Write($"Track: {Describe(hwnd)} {(reshownByUser ? "was shown again by the app/user" : "moved to monitor " + (newMonitor + 1))}" +
                                      $", now on monitor {newMonitor + 1} desktop {Monitors[newMonitor].Current + 1}");
                            desk.RemoveAt(i);
                            var target = Monitors[newMonitor];
                            target.Desktops[target.Current].Add(hwnd);
                            SetVisibility(hwnd, true);
                            continue;
                        }
                        i++;
                    }
                }
            }
            EnumWindows((hwnd, lParam) =>
            {
                if (IsValidWindow(hwnd) && !Find(hwnd, out _, out _))
                {
                    int mi = MonitorFromHwnd(hwnd);
                    var target = Monitors[mi];
                    target.Desktops[target.Current].Add(hwnd);
                    SetFlags(hwnd, WinFlags.None);
                    Log.Write($"Track: new {Describe(hwnd)} on monitor {mi + 1} desktop {target.Current + 1}");
                }
                return true;
            }, IntPtr.Zero);
        }
    }

    // ---------------------------------------------------------------- show / hide

    private static void Show(IntPtr hwnd, int cmd)
    {
        // never block on an application that has stopped responding
        if (IsHungAppWindow(hwnd))
        {
            ShowWindowAsync(hwnd, cmd);
        }
        else
        {
            ShowWindow(hwnd, cmd);
        }
    }

    private void SetVisibility(IntPtr hwnd, bool active)
    {
        if (!IsWindow(hwnd))
        {
            return;
        }
        var flags = GetFlags(hwnd);
        bool iconic = IsIconic(hwnd);
        if (active)
        {
            if ((flags & WinFlags.Hidden) != 0)
            {
                // keeps a maximised window maximised
                Show(hwnd, SW_SHOWNA);
            }
            else if ((flags & WinFlags.ForcedMinimized) != 0 && iconic)
            {
                Show(hwnd, (flags & WinFlags.WasMaximized) != 0 ? SW_SHOWMAXIMIZED : SW_SHOWNOACTIVATE);
            }
            SetFlags(hwnd, flags & ~(WinFlags.Hidden | WinFlags.ForcedMinimized | WinFlags.WasMaximized));
            return;
        }
        if (iconic && (flags & WinFlags.ForcedMinimized) == 0)
        {
            // already minimised by the user: leave it on the taskbar as it is
            SetFlags(hwnd, flags | WinFlags.WasIconic);
            return;
        }
        flags &= ~WinFlags.WasIconic;
        if (_showAllTaskbar)
        {
            if (!iconic)
            {
                if (IsZoomed(hwnd))
                {
                    flags |= WinFlags.WasMaximized;
                }
                Show(hwnd, SW_SHOWMINNOACTIVE);
            }
            flags |= WinFlags.ForcedMinimized;
        }
        else
        {
            if (IsWindowVisible(hwnd))
            {
                Show(hwnd, SW_HIDE);
            }
            flags |= WinFlags.Hidden;
        }
        SetFlags(hwnd, flags);
    }

    private List<IntPtr> CollectZOrder(MonitorState state, int desk)
    {
        var result = new List<IntPtr>();
        var members = state.Desktops[desk];
        for (var hwnd = GetTopWindow(IntPtr.Zero); hwnd != IntPtr.Zero; hwnd = GetWindow(hwnd, GW_HWNDNEXT))
        {
            if (members.Contains(hwnd))
            {
                result.Add(hwnd); // top to bottom
            }
        }
        return result;
    }

    private void ApplyDesktop(MonitorState state, int desk, bool active, IntPtr preferred)
    {
        var members = state.Desktops[desk];
        if (active)
        {
            foreach (var hwnd in members.ToArray())
            {
                if (hwnd != preferred)
                {
                    SetVisibility(hwnd, true);
                }
            }
            if (preferred != IntPtr.Zero)
            {
                SetVisibility(preferred, true);
            }
            var order = state.ZOrder[desk];
            if (order != null)
            {
                // bottom to top, each placed on top, so the first in the list ends up highest
                for (int i = order.Count - 1; i >= 0; i--)
                {
                    var hwnd = order[i];
                    if (hwnd != preferred && members.Contains(hwnd) && IsWindow(hwnd))
                    {
                        SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
                    }
                }
            }
            state.ZOrder[desk] = null;
            return;
        }
        state.ZOrder[desk] = CollectZOrder(state, desk);
        foreach (var hwnd in members.ToArray())
        {
            SetVisibility(hwnd, false);
        }
    }

    private void ApplyAll()
    {
        lock (_lock)
        {
            foreach (var state in Monitors)
            {
                for (int d = 0; d < Config.NumDesktops; d++)
                {
                    ApplyDesktop(state, d, d == state.Current, state.LastActive[d]);
                }
            }
            SaveHiddenList();
        }
    }

    public static void ActivateWindow(IntPtr hwnd) => Activate(hwnd);

    private static void Activate(IntPtr hwnd)
    {
        if (!IsWindow(hwnd) || IsIconic(hwnd))
        {
            return;
        }
        // a background app may not take the foreground on its own; borrow the
        // current foreground thread's input state so the switch is allowed
        var fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        SetForegroundWindow(hwnd);
        if (attached)
        {
            AttachThreadInput(me, fgThread, false);
        }
    }

    // ---------------------------------------------------------------- switching

    /// <param name="capture">Snapshot the desktop being left (off when the overview is on screen).</param>
    public void SwitchMonitorToDesk(int monitor, int desk, IntPtr preferred, bool capture = true)
    {
        if (monitor < 0 || monitor >= Monitors.Count || desk < 0 || desk >= Config.NumDesktops)
        {
            return;
        }
        lock (_lock)
        {
            var state = Monitors[monitor];
            if (state.Current == desk)
            {
                return;
            }
            Update();
            if (capture)
            {
                CaptureSnapshot(monitor);
            }
            bool prevSuppress = _suppressForeground;
            _suppressForeground = true;
            int old = state.Current;
            if (!prevSuppress)
            {
                var fg = GetForegroundWindow();
                if (Find(fg, out int fm, out int fd) && fm == monitor && fd == old)
                {
                    state.LastActive[old] = fg;
                }
            }
            ApplyDesktop(state, desk, true, preferred);
            state.Current = desk;
            ApplyDesktop(state, old, false, IntPtr.Zero);
            _suppressForeground = prevSuppress;
            if (!prevSuppress)
            {
                // ignore the burst of activation events our own hiding/showing causes
                state.SuppressForegroundUntil = Environment.TickCount64 + 250;
            }

            if (preferred == IntPtr.Zero)
            {
                preferred = state.LastActive[desk];
            }
            if (preferred != IntPtr.Zero &&
                (IsIconic(preferred) || !Find(preferred, out int tm, out int td) || tm != monitor || td != desk))
            {
                preferred = IntPtr.Zero;
            }
            if (preferred == IntPtr.Zero)
            {
                preferred = state.Desktops[desk].FirstOrDefault(h => IsWindow(h) && !IsIconic(h) && IsWindowVisible(h));
            }
            if (preferred != IntPtr.Zero)
            {
                Activate(preferred);
                state.LastActive[desk] = preferred;
            }
            else if (!IsWindowVisible(GetForegroundWindow()))
            {
                // empty desktop: don't leave the keyboard on a window that's now hidden
                Activate(GetShellWindow());
            }
            SaveHiddenList();
        }
        Changed?.Invoke();
    }

    public void GoToDesk(int desk, bool capture = true) =>
        SwitchMonitorToDesk(ActiveMonitor(), desk, IntPtr.Zero, capture);

    /// <summary>Wrap from the last desktop back to the first (and vice versa) when stepping.</summary>
    public bool Wrap { get; set; }

    /// <summary>Step left/right on the monitor under the pointer; stops at the ends unless <see cref="Wrap"/>.</summary>
    public void StepDesktop(int delta, bool capture = true)
    {
        if (Monitors.Count == 0 || delta == 0)
        {
            return;
        }
        int monitor = ActiveMonitor();
        int n = Config.NumDesktops;
        int current = Monitors[monitor].Current;
        int target = current + delta;
        if (Wrap)
        {
            target = (target % n + n) % n;
        }
        else if (target < 0 || target >= n)
        {
            Log.Write($"Step: monitor {monitor + 1} already on desktop {current + 1}, nothing further that way");
            return; // already at the first/last desktop, like macOS
        }
        Log.Write($"Step: monitor {monitor + 1} desktop {current + 1} -> {target + 1}");
        SwitchMonitorToDesk(monitor, target, IntPtr.Zero, capture);
    }

    /// <summary>Send the active window to another desktop on its monitor.</summary>
    public void MoveActiveWindowToDesk(int desk)
    {
        if (desk < 0 || desk >= Config.NumDesktops)
        {
            return;
        }
        lock (_lock)
        {
            Update();
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || !IsValidWindow(hwnd))
            {
                Log.Write($"Move: to desktop {desk + 1} ignored, active window {Describe(hwnd)} isn't one TauruSwapper manages");
                return;
            }
            int mi = MonitorFromHwnd(hwnd);
            var state = Monitors[mi];
            if (state.Current == desk)
            {
                Log.Write($"Move: {Describe(hwnd)} is already on monitor {mi + 1} desktop {desk + 1}");
                return;
            }
            Log.Write($"Move: {Describe(hwnd)} monitor {mi + 1} desktop {state.Current + 1} -> {desk + 1}");
            state.Desktops[state.Current].Remove(hwnd);
            state.Desktops[desk].Add(hwnd);
            SetVisibility(hwnd, false);
            SaveHiddenList();
        }
    }

    // ---------------------------------------------------------------- "show all on taskbar" mode

    private void UpdateForegroundHook()
    {
        if (_showAllTaskbar && _foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
                _foregroundProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
        else if (!_showAllTaskbar && _foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
    }

    /// <summary>Clicking a window from another desktop on the taskbar switches to that desktop.</summary>
    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint eventThread, uint eventTime)
    {
        if (idObject != OBJID_WINDOW || idChild != 0 || !_showAllTaskbar || _suppressForeground)
        {
            return;
        }
        if (!IsValidWindow(hwnd) || !Find(hwnd, out int monitor, out int desk))
        {
            return;
        }
        var state = Monitors[monitor];
        if (Environment.TickCount64 < state.SuppressForegroundUntil || state.Current == desk)
        {
            return;
        }
        _suppressForeground = true;
        try
        {
            SwitchMonitorToDesk(monitor, desk, hwnd);
        }
        finally
        {
            _suppressForeground = false;
        }
    }

    // ---------------------------------------------------------------- safety net

    /// <summary>
    /// Record which windows are hidden and on which desktop, plus each monitor's
    /// current desktop. If TauruSwapper is restarted or killed, the next run picks the
    /// layout up again (or, if the monitors have changed, shows the windows).
    /// </summary>
    private void SaveHiddenList()
    {
        try
        {
            var lines = new List<string>();
            for (int m = 0; m < Monitors.Count; m++)
            {
                for (int d = 0; d < Config.NumDesktops; d++)
                {
                    foreach (var hwnd in Monitors[m].Desktops[d])
                    {
                        if ((GetFlags(hwnd) & WinFlags.Hidden) == 0 || !IsWindow(hwnd))
                        {
                            continue;
                        }
                        GetWindowThreadProcessId(hwnd, out uint pid);
                        lines.Add($"{hwnd.ToInt64()}\t{pid}\t{m}\t{d}\t{ClassName(hwnd)}");
                    }
                }
            }
            if (lines.Count == 0 && Monitors.All(s => s.Current == 0))
            {
                File.Delete(_hiddenListPath);
                return;
            }
            lines.Insert(0, "monitors\t" + Monitors.Count + "\t" + string.Join("\t", Monitors.Select(s => s.Current)));
            File.WriteAllLines(_hiddenListPath, lines);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Pick up the layout left by a previous run that didn't exit through Quit
    /// (restarted, killed or crashed). Returns how many hidden windows were put
    /// back on their desktops and how many had to be shown instead.
    /// </summary>
    public (int Kept, int Shown) RestorePreviousRun()
    {
        int kept = 0;
        int shown = 0;
        try
        {
            if (!File.Exists(_hiddenListPath))
            {
                return (0, 0);
            }
            var lines = File.ReadAllLines(_hiddenListPath);
            bool sameMonitors = false;
            if (lines.Length > 0 && lines[0].StartsWith("monitors\t"))
            {
                var head = lines[0].Split('\t');
                if (head.Length == 2 + Monitors.Count && int.TryParse(head[1], out int count) && count == Monitors.Count)
                {
                    sameMonitors = true;
                    for (int m = 0; m < Monitors.Count; m++)
                    {
                        if (int.TryParse(head[2 + m], out int cur) && cur >= 0 && cur < Config.NumDesktops)
                        {
                            Monitors[m].Current = cur;
                        }
                    }
                }
            }
            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                if (parts.Length < 3 || !long.TryParse(parts[0], out long raw) || !uint.TryParse(parts[1], out uint pid))
                {
                    continue;
                }
                var hwnd = new IntPtr(raw);
                string cls = parts[^1];
                // only if it is still the same window (handles can be reused)
                if (!IsWindow(hwnd) || IsWindowVisible(hwnd))
                {
                    continue;
                }
                GetWindowThreadProcessId(hwnd, out uint currentPid);
                if (currentPid != pid || ClassName(hwnd) != cls)
                {
                    continue;
                }
                if (sameMonitors && parts.Length == 5 &&
                    int.TryParse(parts[2], out int mon) && mon >= 0 && mon < Monitors.Count &&
                    int.TryParse(parts[3], out int desk) && desk >= 0 && desk < Config.NumDesktops &&
                    desk != Monitors[mon].Current)
                {
                    Monitors[mon].Desktops[desk].Add(hwnd);
                    SetFlags(hwnd, WinFlags.Hidden);
                    kept++;
                }
                else
                {
                    Show(hwnd, SW_SHOWNA);
                    shown++;
                }
            }
            if (!sameMonitors)
            {
                foreach (var s in Monitors)
                {
                    s.Current = 0;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        Log.Write($"Layout: kept {kept} hidden window(s) on their desktops, showed {shown}");
        return (kept, shown);
    }

    /// <summary>Bring every window back (used when exiting).</summary>
    public void RestoreAll()
    {
        lock (_lock)
        {
            if (_foregroundHook != IntPtr.Zero)
            {
                UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }
            foreach (var state in Monitors)
            {
                for (int d = 0; d < Config.NumDesktops; d++)
                {
                    foreach (var hwnd in state.Desktops[d])
                    {
                        if (IsWindow(hwnd) && (GetFlags(hwnd) & WinFlags.Hidden) != 0)
                        {
                            Show(hwnd, SW_SHOWNA);
                        }
                    }
                    state.Desktops[d].Clear();
                    state.ZOrder[d] = null;
                    state.LastActive[d] = IntPtr.Zero;
                }
                state.Current = 0;
            }
            _flags.Clear();
            SaveHiddenList();
            if (_showAllTaskbar)
            {
                UpdateForegroundHook();
            }
        }
    }
}
