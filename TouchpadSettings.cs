using System.Diagnostics;
using System.Windows.Automation;

namespace TauruSwapper;

/// <summary>
/// Windows' own four-finger touchpad gestures (Settings → Bluetooth &amp; devices →
/// Touchpad → Advanced gestures). TauruSwapper needs swipe left/right (and up, for the
/// overview) set to "Nothing" so both don't react to the same swipe.
///
/// Windows keeps the real setting in an undocumented store, so TauruSwapper changes it
/// the way a person would: it drives the Settings page through UI Automation,
/// using the page's fixed control IDs (these don't depend on the language).
/// No admin rights are needed.
/// </summary>
internal static class TouchpadSettings
{
    // Note: Windows also keeps a registry copy (HKCU\...\PrecisionTouchPad\FourFinger*),
    // but it isn't kept up to date, so TauruSwapper doesn't rely on it.
    private const int Nothing = 0;

    private const string ComboIdFormat = "SystemSettings_Input_Touch_Advanced_FourFinger{0}_ComboBox";
    private const string AdvancedLinkId = "SystemSettings_Input_Touch_AdvancedGesturesLink_ButtonEntityItem";
    private const string LinkButtonId = "EntityItemButton";

    /// <summary>
    /// Set swipe left/right (and up) to Nothing in Settings. Returns what they were
    /// ("Left:10,Right:12,Up:2", list positions) for <see cref="Restore"/>.
    /// Slow (a few seconds) and shows the Settings window: call off the UI thread.
    /// </summary>
    public static string Apply(bool overviewOnSwipeUp)
    {
        var directions = overviewOnSwipeUp ? new[] { "Left", "Right", "Up" } : new[] { "Left", "Right" };
        using var session = SettingsSession.Open();
        var backup = new List<string>();
        foreach (var dir in directions)
        {
            var combo = session.Combo(dir);
            int was = SelectedIndex(combo);
            backup.Add($"{dir}:{was}");
            if (was != Nothing)
            {
                Select(combo, Nothing);
            }
            int now = SelectedIndex(combo);
            if (now != Nothing)
            {
                throw new InvalidOperationException($"swipe {dir.ToLowerInvariant()} didn't change (it's on option {now})");
            }
        }
        string result = string.Join(",", backup);
        Log.Write($"Touchpad settings: set four-finger {string.Join("/", directions).ToLowerInvariant()} to Nothing (was {result})");
        return result;
    }

    /// <summary>Put back what <see cref="Apply"/> returned. Call off the UI thread.</summary>
    public static void Restore(string backup)
    {
        var wanted = ParseBackup(backup);
        if (wanted.Count == 0)
        {
            throw new InvalidOperationException("there's nothing saved to restore");
        }
        using var session = SettingsSession.Open();
        foreach (var (dir, index) in wanted)
        {
            var combo = session.Combo(dir);
            if (SelectedIndex(combo) != index)
            {
                Select(combo, index);
            }
        }
        Log.Write($"Touchpad settings: restored {backup}");
    }

    private static List<(string Dir, int Index)> ParseBackup(string backup)
    {
        var result = new List<(string, int)>();
        var parts = backup.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 5 && parts.All(p => int.TryParse(p, out _)))
        {
            // older TauruSwapper saved the registry values: slide,left,right,up,down (list position = value)
            int[] v = parts.Select(int.Parse).ToArray();
            if (v[1] >= 0) result.Add(("Left", v[1]));
            if (v[2] >= 0) result.Add(("Right", v[2]));
            if (v[3] >= 0) result.Add(("Up", v[3]));
            return result;
        }
        foreach (var part in parts)
        {
            var kv = part.Split(':');
            if (kv.Length == 2 && kv[0] is "Left" or "Right" or "Up" && int.TryParse(kv[1], out int i) && i >= 0)
            {
                result.Add((kv[0], i));
            }
        }
        return result;
    }

    // ---------------------------------------------------------------- driving the drop-downs

    /// <summary>The drop-down's options top to bottom (the list only loads nearby options until scrolled).</summary>
    private static List<AutomationElement> Options(AutomationElement combo)
    {
        if (combo.GetCurrentPattern(ExpandCollapsePattern.Pattern) is ExpandCollapsePattern expand)
        {
            expand.Expand();
            Thread.Sleep(350);
        }
        foreach (AutomationElement part in combo.FindAll(TreeScope.Subtree,
                     new PropertyCondition(AutomationElement.IsScrollPatternAvailableProperty, true)))
        {
            try
            {
                ((ScrollPattern)part.GetCurrentPattern(ScrollPattern.Pattern))
                    .SetScrollPercent(ScrollPattern.NoScroll, 0);
            }
            catch (InvalidOperationException)
            {
            }
        }
        Thread.Sleep(250);
        return combo.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>()
            .OrderBy(e => e.Current.BoundingRectangle.Top)
            .ToList();
    }

    private static void Close(AutomationElement combo)
    {
        try
        {
            if (combo.GetCurrentPattern(ExpandCollapsePattern.Pattern) is ExpandCollapsePattern expand &&
                expand.Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
            {
                expand.Collapse();
            }
        }
        catch (InvalidOperationException)
        {
        }
        Thread.Sleep(250);
    }

    private static int SelectedIndex(AutomationElement combo)
    {
        try
        {
            var options = Options(combo);
            return options.FindIndex(o =>
                o.GetCurrentPattern(SelectionItemPattern.Pattern) is SelectionItemPattern s && s.Current.IsSelected);
        }
        finally
        {
            Close(combo);
        }
    }

    private static void Select(AutomationElement combo, int index)
    {
        try
        {
            var options = Options(combo);
            if (index < 0 || index >= options.Count)
            {
                throw new InvalidOperationException($"option {index} isn't in the list ({options.Count} options)");
            }
            ((SelectionItemPattern)options[index].GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            Thread.Sleep(300);
        }
        finally
        {
            Close(combo);
        }
    }

    // ---------------------------------------------------------------- the Settings window

    private sealed class SettingsSession : IDisposable
    {
        private readonly AutomationElement _window;
        private readonly bool _closeAfterwards;

        private SettingsSession(AutomationElement window, bool closeAfterwards)
        {
            _window = window;
            _closeAfterwards = closeAfterwards;
        }

        /// <summary>Open Settings on the touchpad's Advanced gestures page.</summary>
        public static SettingsSession Open()
        {
            bool wasOpen = FindSettingsWindows().Any();
            Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad") { UseShellExecute = true });

            // wait for the Touchpad page (or the advanced page, if Settings was already there)
            AutomationElement? window = null;
            var deadline = Environment.TickCount64 + 15000;
            while (window == null && Environment.TickCount64 < deadline)
            {
                foreach (var candidate in FindSettingsWindows())
                {
                    if (FindById(candidate, string.Format(ComboIdFormat, "Left")) != null ||
                        FindById(candidate, AdvancedLinkId) != null)
                    {
                        window = candidate;
                        break;
                    }
                }
                if (window == null)
                {
                    Thread.Sleep(300);
                }
            }
            if (window == null)
            {
                throw new InvalidOperationException("the Touchpad settings page didn't open (is there a precision touchpad?)");
            }

            if (FindById(window, string.Format(ComboIdFormat, "Left")) == null)
            {
                var link = FindById(window, AdvancedLinkId)!;
                var button = FindById(link, LinkButtonId) ?? link;
                if (button.GetCurrentPattern(InvokePattern.Pattern) is not InvokePattern invoke)
                {
                    throw new InvalidOperationException("couldn't open Advanced gestures");
                }
                invoke.Invoke();
                deadline = Environment.TickCount64 + 10000;
                while (FindById(window, string.Format(ComboIdFormat, "Left")) == null)
                {
                    if (Environment.TickCount64 > deadline)
                    {
                        throw new InvalidOperationException("the Advanced gestures page didn't open");
                    }
                    Thread.Sleep(300);
                }
            }
            return new SettingsSession(window, closeAfterwards: !wasOpen);
        }

        public AutomationElement Combo(string direction) =>
            FindById(_window, string.Format(ComboIdFormat, direction))
            ?? throw new InvalidOperationException($"couldn't find the four-finger swipe {direction.ToLowerInvariant()} setting");

        public void Dispose()
        {
            if (!_closeAfterwards)
            {
                return; // it was open before: leave it, now showing the result
            }
            try
            {
                if (_window.GetCurrentPattern(WindowPattern.Pattern) is WindowPattern w)
                {
                    w.Close();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ElementNotAvailableException)
            {
            }
        }

        /// <summary>Top-level Settings windows (store-app frames hosting SystemSettings.exe).</summary>
        private static IEnumerable<AutomationElement> FindSettingsWindows()
        {
            var settingsPids = Process.GetProcessesByName("SystemSettings").Select(p => p.Id).ToHashSet();
            if (settingsPids.Count == 0)
            {
                yield break;
            }
            var frames = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ClassNameProperty, "ApplicationFrameWindow"));
            foreach (AutomationElement frame in frames)
            {
                AutomationElementCollection children;
                try
                {
                    children = frame.FindAll(TreeScope.Children, Condition.TrueCondition);
                }
                catch (ElementNotAvailableException)
                {
                    continue;
                }
                if (children.Cast<AutomationElement>().Any(c => settingsPids.Contains(c.Current.ProcessId)))
                {
                    yield return frame;
                }
            }
        }

        private static AutomationElement? FindById(AutomationElement scope, string id)
        {
            try
            {
                return scope.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            }
            catch (ElementNotAvailableException)
            {
                return null;
            }
        }
    }
}
