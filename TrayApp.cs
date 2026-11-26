using System.Diagnostics;
using System.Drawing.Text;
using Microsoft.Win32;
using static TauruSwapper.Native;

namespace TauruSwapper;

internal sealed class TrayApp : ApplicationContext
{
    private const int HotkeySwitchBase = 0;
    private const int HotkeyMoveBase = Config.NumDesktops;
    private const int HotkeyExit = Config.NumDesktops * 2;
    private const int HotkeyToggle = HotkeyExit + 1;
    private const int HotkeyPrev = HotkeyExit + 2;
    private const int HotkeyNext = HotkeyExit + 3;
    private const int HotkeyOverview = HotkeyExit + 4;
    private const int LastHotkey = HotkeyOverview;

    private static readonly (string Label, int Percent)[] SwipeDistances =
    {
        ("Very short (6%)", 6), ("Short (9%)", 9), ("Medium (12%)", 12), ("Long (16%)", 16), ("Very long (20%)", 20),
    };

    private readonly string _configPath;
    private readonly MessageWindow _window;
    private readonly NotifyIcon _tray;
    private readonly DesktopManager _desks;
    private readonly TouchpadGestures _gestures = new();
    private readonly System.Windows.Forms.Timer _displayTimer = new() { Interval = 1500 };
    private readonly ToolStripMenuItem _showAllItem;
    private readonly ToolStripMenuItem _gesturesItem;
    private readonly ToolStripMenuItem _naturalItem;
    private readonly ToolStripMenuItem _distanceItem;
    private readonly ToolStripMenuItem _wrapItem;
    private readonly ToolStripMenuItem _hotkeysItem;
    private readonly ToolStripMenuItem _overviewSwipeItem;
    private readonly ToolStripMenuItem _animateItem;
    private readonly ToolStripMenuItem _touchpadMenu;
    private readonly ToolStripMenuItem _touchpadStatus;
    private readonly ToolStripMenuItem _touchpadSetup;
    private readonly ToolStripMenuItem _touchpadRestore;
    private readonly ToolStripMenuItem _touchpadFixItem;
    private readonly ToolStripSeparator _touchpadFixSeparator = new();
    private readonly Bitmap _warningImage = SystemIcons.Warning.ToBitmap();
    private bool _gestureConflict;
    private readonly SlideController _slider;
    private OverviewForm? _overview;
    private Config _config;
    private bool _hotkeysOn = true;
    private bool _shutDown;

    public TrayApp()
    {
        string dir = AppContext.BaseDirectory;
        Log.Init(Path.Combine(dir, "tauruswapper.log"));
        Log.Write("---- TauruSwapper starting ----");
        _configPath = Path.Combine(dir, "tauruswapper.cfg");
        _config = Config.Load(_configPath);
        if (!File.Exists(_configPath))
        {
            TrySaveConfig();
        }

        _desks = new DesktopManager(Path.Combine(dir, "tauruswapper-hidden.txt"));
        Log.Write($"Monitors (left to right): {_desks.Monitors.Count}");
        var (_, restored) = _desks.RestorePreviousRun();
        _desks.ShowAllTaskbar = _config.ShowAllTaskbar;
        _desks.Wrap = _config.Wrap;
        _desks.Changed += RefreshIcon;
        _slider = new SlideController(_desks);

        _window = new MessageWindow(this);

        var menu = new ContextMenuStrip();
        _showAllItem = new ToolStripMenuItem("Show windows from all desktops on the taskbar", null, (_, _) =>
        {
            _config.ShowAllTaskbar = !_config.ShowAllTaskbar;
            _desks.ShowAllTaskbar = _config.ShowAllTaskbar;
            TrySaveConfig();
        });
        _gesturesItem = new ToolStripMenuItem("Four-finger swipe switches desktop", null, (_, _) =>
        {
            _config.Gestures = !_config.Gestures;
            ApplyGestureSettings();
            TrySaveConfig();
        });
        _naturalItem = new ToolStripMenuItem("Natural swipe direction (like macOS)", null, (_, _) =>
        {
            _config.GestureNatural = !_config.GestureNatural;
            ApplyGestureSettings();
            TrySaveConfig();
        });
        _distanceItem = new ToolStripMenuItem("Swipe distance");
        foreach (var (label, percent) in SwipeDistances)
        {
            _distanceItem.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) =>
            {
                _config.GestureThreshold = percent;
                ApplyGestureSettings();
                TrySaveConfig();
            }) { Tag = percent });
        }
        _wrapItem = new ToolStripMenuItem("Wrap round from desktop 4 to 1", null, (_, _) =>
        {
            _config.Wrap = !_config.Wrap;
            _desks.Wrap = _config.Wrap;
            TrySaveConfig();
        });
        _hotkeysItem = new ToolStripMenuItem("Hotkeys and swipes enabled", null, (_, _) => ToggleHotkeys());
        _overviewSwipeItem = new ToolStripMenuItem("Four-finger swipe up opens overview", null, (_, _) =>
        {
            _config.Overview = !_config.Overview;
            SetConflict(_gestures.Registered && _config.TouchpadClash); // swipe up may now need setting up too
            ApplyGestureSettings();
            TrySaveConfig();
        });
        _animateItem = new ToolStripMenuItem("Slide desktops with your fingers (like macOS)", null, (_, _) =>
        {
            _config.Animate = !_config.Animate;
            ApplyGestureSettings();
            TrySaveConfig();
        });
        // shown at the very top, only while Windows' own swipes would fight TauruSwapper's
        _touchpadFixItem = new ToolStripMenuItem("Windows' touchpad swipes clash with TauruSwapper – click to fix",
            _warningImage, (_, _) => SetUpWindowsGestures())
        {
            Font = new Font(menu.Font, FontStyle.Bold),
            ForeColor = Color.FromArgb(150, 70, 0),
            BackColor = Color.FromArgb(255, 238, 200),
            ToolTipText = "Sets Windows' own four-finger swipe left, right and up to Nothing. " +
                          "Undo any time from Windows touchpad gestures.",
            Visible = false,
        };
        _touchpadFixSeparator.Visible = false;
        menu.Items.Add(_touchpadFixItem);
        menu.Items.Add(_touchpadFixSeparator);
        menu.Items.Add(new ToolStripMenuItem("Show desktop overview", null, (_, _) => ToggleOverview())
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_showAllItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_gesturesItem);
        menu.Items.Add(_animateItem);
        menu.Items.Add(_overviewSwipeItem);
        menu.Items.Add(_naturalItem);
        menu.Items.Add(_distanceItem);
        menu.Items.Add(_wrapItem);
        menu.Items.Add(new ToolStripSeparator());
        _touchpadStatus = new ToolStripMenuItem("") { Enabled = false };
        _touchpadSetup = new ToolStripMenuItem("Set Windows' four-finger swipes to work with TauruSwapper", null,
            (_, _) => SetUpWindowsGestures());
        _touchpadRestore = new ToolStripMenuItem("Restore my original Windows swipes", null,
            (_, _) => RestoreWindowsGestures());
        _touchpadMenu = new ToolStripMenuItem("Windows touchpad gestures");
        _touchpadMenu.DropDownItems.Add(_touchpadStatus);
        _touchpadMenu.DropDownItems.Add(new ToolStripSeparator());
        _touchpadMenu.DropDownItems.Add(_touchpadSetup);
        _touchpadMenu.DropDownItems.Add(_touchpadRestore);
        _touchpadMenu.DropDownItems.Add("Open Windows touchpad settings", null,
            (_, _) => Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad") { UseShellExecute = true }));
        menu.Items.Add(_touchpadMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_hotkeysItem);
        menu.Items.Add("Edit config file", null, (_, _) => Process.Start("notepad.exe", $"\"{_configPath}\""));
        menu.Items.Add("Reload config file", null, (_, _) => ReloadConfig());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("About TauruSwapper…", null, (_, _) => ShowAbout());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        menu.Opening += (_, _) => UpdateMenu();

        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                // show the same menu on left click
                typeof(NotifyIcon).GetMethod("ShowContextMenu",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?.Invoke(_tray, null);
            }
        };

        _gestures.Swipe += delta =>
        {
            if (_hotkeysOn)
            {
                bool hadOverview = CloseOverview();
                _desks.StepDesktop(delta, capture: !hadOverview);
            }
            else
            {
                Log.Write("Step: ignored, hotkeys and swipes are switched off (Ctrl+Alt+Shift+S)");
            }
        };
        _gestures.SwipeUp += () =>
        {
            if (_hotkeysOn)
            {
                _slider.FinishNow();
                ToggleOverview();
            }
        };
        _gestures.PanBegin += () =>
        {
            if (_hotkeysOn)
            {
                bool hadOverview = CloseOverview();
                _slider.Begin(useStoredPicture: hadOverview);
            }
        };
        _gestures.PanUpdate += progress => _slider.Update(progress);
        _gestures.PanEnd += (progress, velocity) => _slider.End(progress, velocity);
        _gestures.Register(_window.Handle);
        ApplyGestureSettings();

        _desks.Update();
        _gestureConflict = _gestures.Registered && _config.TouchpadClash;
        RefreshIcon();

        var problems = new List<string>();
        problems.AddRange(RegisterHotkeys());
        if (!_gestures.Registered)
        {
            problems.Add("Could not listen to the touchpad, so swipes won't work.");
        }
        if (restored > 0)
        {
            problems.Add($"Brought back {restored} window(s) hidden by a previous run that didn't exit cleanly.");
        }
        if (problems.Count > 0)
        {
            _tray.ShowBalloonTip(8000, "TauruSwapper", string.Join(Environment.NewLine, problems), ToolTipIcon.Info);
        }

        _displayTimer.Tick += (_, _) =>
        {
            _displayTimer.Stop();
            CloseOverview();
            _desks.ResetMonitors();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // once the tray icon is up, offer to sort out Windows' own swipes (first run only)
        _window.BeginInvoke(OfferGestureSetup);
    }

    // ---------------------------------------------------------------- about / credits

    private static void ShowAbout()
    {
        var version = typeof(TrayApp).Assembly.GetName().Version?.ToString(3) ?? "";
        MessageBox.Show(
            $"TauruSwapper {version}\n" +
            "Per-monitor virtual desktops for Windows, with macOS-style touchpad gestures.\n\n" +
            "Copyright (c) 2026 TauruSwapper contributors.\n\n" +
            "Credits: the window management (one set of desktops per monitor, switched by\n" +
            "hiding and showing windows) is adapted from virgo by Michael Henke,\n" +
            "Copyright (c) 2013, via a community fork, used under the MIT licence.\n\n" +
            "Released under the MIT licence: see LICENSE.txt and README.md next to TauruSwapper.dll.",
            "About TauruSwapper", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    // ---------------------------------------------------------------- Windows' own gestures

    /// <summary>Remember whether there's a clash, and redraw the tray icon if that changed.</summary>
    private void SetConflict(bool conflict)
    {
        if (conflict == _gestureConflict)
        {
            return;
        }
        _gestureConflict = conflict;
        RefreshIcon();
    }

    /// <summary>First run: offer to stop Windows reacting to the same swipes.</summary>
    private void OfferGestureSetup()
    {
        if (_config.TouchpadPrompted || !_gestures.Registered || !_config.TouchpadClash)
        {
            return;
        }
        _config.TouchpadPrompted = true;
        TrySaveConfig();
        var answer = MessageBox.Show(
            "Windows has its own four-finger touchpad swipes, which would react at the same time as TauruSwapper's.\n\n" +
            "Shall TauruSwapper set Windows' four-finger swipe left, right and up to \"Nothing\"? " +
            "Swipe down is left as it is.\n\n" +
            "You can undo this at any time from TauruSwapper's tray menu → Windows touchpad gestures.",
            "TauruSwapper", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1,
            MessageBoxOptions.DefaultDesktopOnly);
        if (answer == DialogResult.Yes)
        {
            SetUpWindowsGestures();
        }
    }

    private bool _touchpadBusy;

    /// <summary>
    /// Change Windows' gestures through the Settings app. That takes a few
    /// seconds, so it runs in the background and TauruSwapper keeps working meanwhile.
    /// </summary>
    private void SetUpWindowsGestures()
    {
        if (_touchpadBusy)
        {
            return;
        }
        _touchpadBusy = true;
        bool includeUp = _config.Overview;
        _tray.ShowBalloonTip(3000, "TauruSwapper",
            "Updating Windows' touchpad settings – the Settings window will open briefly…", ToolTipIcon.Info);
        Task.Run(() => TouchpadSettings.Apply(includeUp)).ContinueWith(task => _window.BeginInvoke(() =>
        {
            _touchpadBusy = false;
            if (task.Exception?.GetBaseException() is { } ex)
            {
                Log.Write("Touchpad settings: couldn't change them: " + ex.Message);
                _tray.ShowBalloonTip(10000, "TauruSwapper",
                    "Couldn't change Windows' touchpad settings: " + ex.Message + ". " +
                    "Use tray menu → Windows touchpad gestures → Open Windows touchpad settings, " +
                    "and set four-finger swipe left, right and up to Nothing under Advanced gestures.",
                    ToolTipIcon.Warning);
                return;
            }
            if (_config.TouchpadBackup.Length == 0)
            {
                _config.TouchpadBackup = task.Result; // keep the very first, real originals
            }
            _config.TouchpadPrompted = true;
            _config.TouchpadConfigured = includeUp ? 2 : 1;
            TrySaveConfig();
            SetConflict(_config.TouchpadClash);
            _tray.ShowBalloonTip(6000, "TauruSwapper",
                "Done: Windows' four-finger swipe left, right" + (includeUp ? " and up" : "") +
                " are now set to Nothing. To undo: tray menu → Windows touchpad gestures.", ToolTipIcon.Info);
        }));
    }

    private void RestoreWindowsGestures()
    {
        if (_touchpadBusy || _config.TouchpadBackup.Length == 0)
        {
            return;
        }
        _touchpadBusy = true;
        string backup = _config.TouchpadBackup;
        _tray.ShowBalloonTip(3000, "TauruSwapper",
            "Restoring Windows' touchpad settings – the Settings window will open briefly…", ToolTipIcon.Info);
        Task.Run(() => TouchpadSettings.Restore(backup)).ContinueWith(task => _window.BeginInvoke(() =>
        {
            _touchpadBusy = false;
            if (task.Exception?.GetBaseException() is { } ex)
            {
                Log.Write("Touchpad settings: couldn't restore them: " + ex.Message);
                _tray.ShowBalloonTip(10000, "TauruSwapper", "Couldn't restore Windows' touchpad settings: " + ex.Message,
                    ToolTipIcon.Warning);
                return;
            }
            _config.TouchpadBackup = "";
            _config.TouchpadConfigured = 0;
            TrySaveConfig();
            SetConflict(_config.TouchpadClash);
            _tray.ShowBalloonTip(6000, "TauruSwapper",
                "Windows' four-finger swipes are back as they were. Windows and TauruSwapper will now both react to them.",
                ToolTipIcon.Info);
        }));
    }

    // ---------------------------------------------------------------- overview

    /// <summary>Open the overview on the monitor under the pointer, or close it if it's open.</summary>
    private void ToggleOverview()
    {
        if (CloseOverview())
        {
            return;
        }
        int monitor = _desks.ActiveMonitor();
        _desks.Update();
        _desks.CaptureSnapshot(monitor); // the current desktop, just before the overlay covers it
        var overview = new OverviewForm(_desks, monitor);
        overview.FormClosed += (_, _) =>
        {
            if (_overview == overview)
            {
                _overview = null;
            }
        };
        _overview = overview;
        overview.Show();
        DesktopManager.ActivateWindow(overview.Handle); // so Esc and clicks go to it straight away
        Log.Write($"Overview: opened on monitor {monitor + 1}");
    }

    /// <summary>Close the overview if it's open; returns whether it was.</summary>
    private bool CloseOverview()
    {
        var overview = _overview;
        _overview = null;
        if (overview == null || overview.IsDisposed)
        {
            return false;
        }
        overview.CloseOverview();
        return true;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // monitors plugged in / unplugged: wait for things to settle, then start again
        _window.BeginInvoke(() =>
        {
            _displayTimer.Stop();
            _displayTimer.Start();
        });
    }

    private void TrySaveConfig()
    {
        try
        {
            _config.Save(_configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _tray?.ShowBalloonTip(5000, "TauruSwapper", "Couldn't save tauruswapper.cfg: " + ex.Message, ToolTipIcon.Warning);
        }
    }

    private void ApplyGestureSettings()
    {
        _gestures.Enabled = _config.Gestures;
        _gestures.Natural = _config.GestureNatural;
        _gestures.ThresholdPercent = _config.GestureThreshold;
        _gestures.VerticalEnabled = _config.Overview;
        _gestures.Animate = _config.Animate;
    }

    private void UpdateMenu()
    {
        _showAllItem.Checked = _config.ShowAllTaskbar;
        _gesturesItem.Checked = _config.Gestures;
        _gesturesItem.Enabled = _gestures.Registered;
        _naturalItem.Checked = _config.GestureNatural;
        _overviewSwipeItem.Checked = _config.Overview;
        _animateItem.Checked = _config.Animate;
        bool conflicts = _gestures.Registered && _config.TouchpadClash;
        SetConflict(conflicts);
        _touchpadFixItem.Visible = conflicts;
        _touchpadFixSeparator.Visible = conflicts;
        _touchpadStatus.Text = conflicts
            ? "Windows also reacts to four-finger swipes"
            : "✓ Windows' swipes are set up for TauruSwapper";
        _touchpadStatus.Image = conflicts ? _warningImage : null;
        _touchpadMenu.Image = conflicts ? _warningImage : null;
        _touchpadMenu.ForeColor = conflicts ? Color.FromArgb(150, 70, 0) : SystemColors.ControlText;
        _touchpadSetup.Enabled = !_touchpadBusy;
        _touchpadRestore.Enabled = _config.TouchpadBackup.Length > 0;
        _overviewSwipeItem.Enabled = _gestures.Registered;
        foreach (ToolStripMenuItem item in _distanceItem.DropDownItems)
        {
            item.Checked = item.Tag is int p && p == _config.GestureThreshold;
        }
        _wrapItem.Checked = _config.Wrap;
        _hotkeysItem.Checked = _hotkeysOn;
    }

    private void ReloadConfig()
    {
        _config = Config.Load(_configPath);
        _desks.ShowAllTaskbar = _config.ShowAllTaskbar;
        _desks.Wrap = _config.Wrap;
        ApplyGestureSettings();
        UnregisterHotkeys();
        var problems = RegisterHotkeys();
        _tray.ShowBalloonTip(4000, "TauruSwapper",
            problems.Count == 0 ? "Config reloaded." : string.Join(Environment.NewLine, problems),
            problems.Count == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    // ---------------------------------------------------------------- hotkeys

    private List<string> RegisterHotkeys()
    {
        var failed = new List<string>();

        void Register(int id, Hotkey hk)
        {
            if (hk.IsSet && !RegisterHotKey(_window.Handle, id, hk.Modifiers | MOD_NOREPEAT, hk.Vk))
            {
                failed.Add(hk.ToString());
            }
        }

        Register(HotkeyExit, Config.ExitHotkey);
        Register(HotkeyToggle, Config.ToggleHotkey);
        if (_hotkeysOn)
        {
            for (int i = 0; i < Config.NumDesktops; i++)
            {
                Register(HotkeySwitchBase + i, _config.Switch[i]);
                Register(HotkeyMoveBase + i, _config.Move[i]);
            }
            Register(HotkeyPrev, _config.Prev);
            Register(HotkeyNext, _config.Next);
            Register(HotkeyOverview, _config.OverviewKey);
        }
        return failed.Count == 0
            ? new List<string>()
            : new List<string> { "These hotkeys are already used by another app: " + string.Join(", ", failed) };
    }

    private void UnregisterHotkeys(bool keepExitAndToggle = false)
    {
        for (int id = 0; id <= LastHotkey; id++)
        {
            if (keepExitAndToggle && (id == HotkeyExit || id == HotkeyToggle))
            {
                continue;
            }
            UnregisterHotKey(_window.Handle, id);
        }
    }

    private void ToggleHotkeys()
    {
        _hotkeysOn = !_hotkeysOn;
        UnregisterHotkeys(keepExitAndToggle: true);
        if (_hotkeysOn)
        {
            UnregisterHotkeys();
            RegisterHotkeys();
        }
        _tray.ShowBalloonTip(2000, "TauruSwapper", _hotkeysOn ? "Hotkeys and swipes on" : "Hotkeys and swipes off",
            ToolTipIcon.Info);
    }

    private void OnHotkey(int id)
    {
        switch (id)
        {
            case HotkeyExit:
                Shutdown();
                return;
            case HotkeyToggle:
                ToggleHotkeys();
                return;
        }
        if (!_hotkeysOn)
        {
            return;
        }
        if (id == HotkeyOverview)
        {
            ToggleOverview();
            return;
        }
        bool hadOverview = CloseOverview();
        if (id == HotkeyPrev || id == HotkeyNext)
        {
            int delta = id == HotkeyNext ? 1 : -1;
            if (!_config.Animate)
            {
                _desks.StepDesktop(delta, capture: !hadOverview);
            }
            else if (_desks.StepTarget(delta) is var (monitor, target))
            {
                _slider.PlaySwitch(monitor, target, delta, useStoredPicture: hadOverview);
            }
        }
        else if (id >= HotkeySwitchBase && id < HotkeySwitchBase + Config.NumDesktops)
        {
            int desk = id - HotkeySwitchBase;
            int monitor = _desks.ActiveMonitor();
            int current = _desks.Monitors[monitor].Current;
            if (!_config.Animate)
            {
                _desks.GoToDesk(desk, capture: !hadOverview);
            }
            else if (desk != current)
            {
                _slider.PlaySwitch(monitor, desk, Math.Sign(desk - current), useStoredPicture: hadOverview);
            }
        }
        else if (id >= HotkeyMoveBase && id < HotkeyMoveBase + Config.NumDesktops)
        {
            _desks.MoveActiveWindowToDesk(id - HotkeyMoveBase);
        }
    }

    // ---------------------------------------------------------------- tray icon

    private void RefreshIcon()
    {
        string text = string.Join("/", _desks.Monitors.Select(m => (m.Current + 1).ToString()));
        var size = SystemInformation.SmallIconSize;
        IntPtr hIcon;
        using (var bmp = new Bitmap(size.Width, size.Height))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Black);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float px = text.Length switch
                {
                    1 => size.Height * 0.8f,
                    <= 3 => size.Height * 0.55f,
                    _ => size.Height * 0.4f,
                };
                using var font = new Font("Arial", px, FontStyle.Bold, GraphicsUnit.Pixel);
                var measured = g.MeasureString(text, font);
                g.DrawString(text, font, Brushes.Lime,
                    (size.Width - measured.Width) / 2, (size.Height - measured.Height) / 2);
                if (_gestureConflict)
                {
                    // amber dot in the corner: Windows' own swipes need sorting out
                    int d = Math.Max(6, size.Width * 7 / 16);
                    var dot = new Rectangle(size.Width - d, size.Height - d, d - 1, d - 1);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using var amber = new SolidBrush(Color.FromArgb(255, 170, 0));
                    using var edge = new Pen(Color.Black, Math.Max(1, d / 6f));
                    g.FillEllipse(amber, dot);
                    g.DrawEllipse(edge, dot);
                }
            }
            hIcon = bmp.GetHicon();
        }
        var old = _tray.Icon;
        using (var temp = Icon.FromHandle(hIcon))
        {
            _tray.Icon = (Icon)temp.Clone();
        }
        DestroyIcon(hIcon);
        old?.Dispose();
        string tip = _gestureConflict
            ? $"TauruSwapper {text}: Windows' touchpad swipes need fixing (right-click)"
            : _desks.Monitors.Count == 1 ? $"TauruSwapper: desktop {text}" : $"TauruSwapper: desktops {text} (left to right)";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    // ---------------------------------------------------------------- shutdown

    /// <summary>Last-ditch: put every window back if something goes badly wrong.</summary>
    public void EmergencyRestore()
    {
        try
        {
            _desks.RestoreAll();
        }
        catch
        {
            // nothing more we can do
        }
    }

    public void Shutdown()
    {
        if (_shutDown)
        {
            return;
        }
        _shutDown = true;
        CloseOverview();
        _slider.Dispose();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _displayTimer.Dispose();
        UnregisterHotkeys();
        _gestures.Dispose();
        _desks.RestoreAll();
        _tray.Visible = false;
        _tray.Icon?.Dispose();
        _tray.Dispose();
        _window.DestroyHandle();
        ExitThread();
    }

    /// <summary>Invisible window that receives hotkeys and touchpad input.</summary>
    private sealed class MessageWindow : NativeWindow
    {
        private readonly TrayApp _owner;
        private readonly Control _invoker = new();

        public MessageWindow(TrayApp owner)
        {
            _owner = owner;
            _invoker.CreateControl();
            CreateHandle(new CreateParams { Caption = "TauruSwapperMessageWindow" });
        }

        public void BeginInvoke(Action action) => _invoker.BeginInvoke(action);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                _owner.OnHotkey(m.WParam.ToInt32());
                return;
            }
            if (m.Msg == WM_INPUT)
            {
                _owner._gestures.HandleInput(m.LParam);
            }
            base.WndProc(ref m);
        }
    }
}
