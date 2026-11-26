using System.Text;

namespace TauruSwapper;

internal readonly record struct Hotkey(uint Modifiers, uint Vk)
{
    public bool IsSet => Vk != 0;

    public override string ToString()
    {
        if (!IsSet)
        {
            return "(none)";
        }
        var sb = new StringBuilder();
        if ((Modifiers & Native.MOD_CONTROL) != 0) sb.Append("Ctrl+");
        if ((Modifiers & Native.MOD_ALT) != 0) sb.Append("Alt+");
        if ((Modifiers & Native.MOD_SHIFT) != 0) sb.Append("Shift+");
        if ((Modifiers & Native.MOD_WIN) != 0) sb.Append("Win+");
        if (Vk >= '0' && Vk <= '9')
        {
            sb.Append((char)Vk);
        }
        else
        {
            sb.Append(((Keys)Vk).ToString());
        }
        return sb.ToString();
    }
}

/// <summary>
/// tauruswapper.cfg, kept next to TauruSwapper.dll. Same "key=modifiers,vk" format as the original C version.
/// Modifiers: 1=Alt, 2=Ctrl, 4=Shift, 8=Win (add them together). vk is a Windows virtual-key code.
/// </summary>
internal sealed class Config
{
    public const int NumDesktops = 4;
    private const uint CtrlAltShift = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_SHIFT;

    public Hotkey[] Switch { get; } = new Hotkey[NumDesktops];
    public Hotkey[] Move { get; } = new Hotkey[NumDesktops];
    public Hotkey Prev { get; set; }
    public Hotkey Next { get; set; }
    public bool ShowAllTaskbar { get; set; }
    public bool Gestures { get; set; } = true;
    public bool GestureNatural { get; set; } = true;
    public int GestureThreshold { get; set; } = 12;
    public bool Wrap { get; set; }
    public bool Overview { get; set; } = true;
    public bool Animate { get; set; } = true;

    /// <summary>Windows' four-finger gesture settings from before TauruSwapper changed them ("" = not changed).</summary>
    public string TouchpadBackup { get; set; } = "";

    /// <summary>Already asked whether to change Windows' touchpad gestures.</summary>
    public bool TouchpadPrompted { get; set; }

    /// <summary>What TauruSwapper has set to Nothing in Windows: 0 = nothing yet, 1 = left/right, 2 = left/right/up.</summary>
    public int TouchpadConfigured { get; set; }

    /// <summary>Windows could still react to swipes TauruSwapper uses.</summary>
    public bool TouchpadClash => TouchpadConfigured == 0 || (Overview && TouchpadConfigured < 2);
    public Hotkey OverviewKey { get; set; } = new(CtrlAltShift, (uint)Keys.Up);

    public static readonly Hotkey ExitHotkey = new(CtrlAltShift, 'Q');
    public static readonly Hotkey ToggleHotkey = new(CtrlAltShift, 'S');

    public Config()
    {
        for (int i = 0; i < NumDesktops; i++)
        {
            Switch[i] = new Hotkey(Native.MOD_ALT | Native.MOD_SHIFT, (uint)('1' + i));
            Move[i] = new Hotkey(CtrlAltShift, (uint)('1' + i));
        }
        Prev = new Hotkey(CtrlAltShift, (uint)Keys.Left);
        Next = new Hotkey(CtrlAltShift, (uint)Keys.Right);
    }

    public static Config Load(string path)
    {
        var config = new Config();
        if (!File.Exists(path))
        {
            return config;
        }
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == ';' || line[0] == '#')
            {
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            var key = line[..eq].Trim().ToLowerInvariant();
            var value = line[(eq + 1)..].Trim();
            config.Apply(key, value);
        }
        return config;
    }

    private void Apply(string key, string value)
    {
        if (key.StartsWith("switch") && int.TryParse(key[6..], out int s) && s >= 0 && s < NumDesktops)
        {
            if (TryParseHotkey(value, out var hk)) Switch[s] = hk;
        }
        else if (key.StartsWith("move") && int.TryParse(key[4..], out int m) && m >= 0 && m < NumDesktops)
        {
            if (TryParseHotkey(value, out var hk)) Move[m] = hk;
        }
        else if (key == "prev")
        {
            if (TryParseHotkey(value, out var hk)) Prev = hk;
        }
        else if (key == "next")
        {
            if (TryParseHotkey(value, out var hk)) Next = hk;
        }
        else if (key == "overview_key")
        {
            if (TryParseHotkey(value, out var hk)) OverviewKey = hk;
        }
        else if (key == "touchpad_backup")
        {
            TouchpadBackup = value;
        }
        else if (uint.TryParse(value, out uint n))
        {
            switch (key)
            {
                case "show_all_taskbar": ShowAllTaskbar = n != 0; break;
                case "gestures": Gestures = n != 0; break;
                case "gesture_natural": GestureNatural = n != 0; break;
                case "wrap": Wrap = n != 0; break;
                case "overview": Overview = n != 0; break;
                case "animate": Animate = n != 0; break;
                case "touchpad_prompted": TouchpadPrompted = n != 0; break;
                case "touchpad_configured": TouchpadConfigured = (int)Math.Min(n, 2); break;
                case "gesture_threshold":
                    if (n >= 3 && n <= 80) GestureThreshold = (int)n;
                    break;
            }
        }
    }

    private static bool TryParseHotkey(string value, out Hotkey hotkey)
    {
        hotkey = default;
        var parts = value.Split(',');
        if (parts.Length != 2 ||
            !uint.TryParse(parts[0].Trim(), out uint mods) ||
            !uint.TryParse(parts[1].Trim(), out uint vk))
        {
            return false;
        }
        hotkey = new Hotkey(mods & (Native.MOD_ALT | Native.MOD_CONTROL | Native.MOD_SHIFT | Native.MOD_WIN), vk);
        return true;
    }

    public void Save(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("; tauruswapper configuration");
        sb.AppendLine("; hotkeys are modifiers,virtual-key  (modifiers: 1=Alt 2=Ctrl 4=Shift 8=Win, add together; 0,0 = off)");
        sb.AppendLine($"show_all_taskbar={(ShowAllTaskbar ? 1 : 0)}");
        sb.AppendLine($"gestures={(Gestures ? 1 : 0)}");
        sb.AppendLine("; 1 = fingers left moves to the next desktop (like macOS)");
        sb.AppendLine($"gesture_natural={(GestureNatural ? 1 : 0)}");
        sb.AppendLine("; how far four fingers must move, as a percentage of the touchpad width (3-80)");
        sb.AppendLine($"gesture_threshold={GestureThreshold}");
        sb.AppendLine("; 1 = previous/next (swipe or hotkey) wraps from desktop 4 back to 1 and vice versa");
        sb.AppendLine($"wrap={(Wrap ? 1 : 0)}");
        sb.AppendLine("; 1 = desktops slide and follow your fingers (like macOS); 0 = switch instantly");
        sb.AppendLine($"animate={(Animate ? 1 : 0)}");
        sb.AppendLine("; 1 = four-finger swipe up opens TauruSwapper's desktop overview");
        sb.AppendLine($"overview={(Overview ? 1 : 0)}");
        sb.AppendLine($"overview_key={OverviewKey.Modifiers},{OverviewKey.Vk}");
        sb.AppendLine("; Windows' own four-finger gesture settings from before TauruSwapper changed them (used by Restore)");
        sb.AppendLine($"touchpad_backup={TouchpadBackup}");
        sb.AppendLine($"touchpad_prompted={(TouchpadPrompted ? 1 : 0)}");
        sb.AppendLine("; what TauruSwapper has set to Nothing in Windows: 0 = not yet, 1 = swipe left/right, 2 = left/right/up");
        sb.AppendLine($"touchpad_configured={TouchpadConfigured}");
        sb.AppendLine($"prev={Prev.Modifiers},{Prev.Vk}");
        sb.AppendLine($"next={Next.Modifiers},{Next.Vk}");
        for (int i = 0; i < NumDesktops; i++)
        {
            sb.AppendLine($"switch{i}={Switch[i].Modifiers},{Switch[i].Vk}");
            sb.AppendLine($"move{i}={Move[i].Modifiers},{Move[i].Vk}");
        }
        File.WriteAllText(path, sb.ToString());
    }
}
