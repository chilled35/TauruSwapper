using System.Runtime.InteropServices;
using static TauruSwapper.Native;

namespace TauruSwapper;

/// <summary>
/// Reads the precision touchpad directly (Raw Input + the HID parser) and raises
/// <see cref="Swipe"/> when four fingers move sideways far enough.
///
/// Windows' own four-finger swipe left/right should be set to "Nothing" in
/// Settings, otherwise both act on the same swipe.
/// </summary>
internal sealed class TouchpadGestures : IDisposable
{
    private const ushort PageGeneric = 0x01;
    private const ushort PageDigitizer = 0x0D;
    private const ushort UsageX = 0x30;
    private const ushort UsageY = 0x31;
    private const ushort UsageTouchpad = 0x05;
    private const ushort UsageTipSwitch = 0x42;
    private const ushort UsageContactId = 0x51;
    private const ushort UsageContactCount = 0x54;

    private const int MaxContacts = 10;
    private const int Fingers = 4;
    private const long StaleMs = 150;

    // HIDP_CAPS / HIDP_VALUE_CAPS layouts (hidpi.h)
    private const int CapsSize = 64;
    private const int CapsNumberInputValueCaps = 48;
    private const int ValueCapsSize = 72;
    private const int VcUsagePage = 0;
    private const int VcLinkCollection = 6;
    private const int VcIsRange = 12;
    private const int VcBitSize = 18;
    private const int VcLogicalMin = 40;
    private const int VcLogicalMax = 44;
    private const int VcUsage = 56;

    private struct Contact
    {
        public uint Id;
        public bool Used;
        public int X;
        public int Y;
        public long Tick;
    }

    private readonly Contact[] _contacts = new Contact[MaxContacts];
    private readonly List<ushort> _links = new();
    private readonly ushort[] _usages = new ushort[32];
    private IntPtr _device;
    private IntPtr _preparsed;
    private bool _hasContactCount;
    private ushort _countLink;
    private int _xMin;
    private int _xMax;
    private uint _frameRemaining;
    private bool _tracking;
    private bool _fired;
    private int _startX;
    private int _startY;
    private IntPtr _buffer;
    private uint _bufferSize;
    private int _lastCount;
    private int _maxDx;
    private int _maxDy;
    private bool _loggedInput;
    private int _yMin;
    private int _yMax;

    /// <summary>Four-finger swipe left/right switches desktop.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Four-finger swipe up raises <see cref="SwipeUp"/>.</summary>
    public bool VerticalEnabled { get; set; } = true;
    public bool Natural { get; set; } = true;
    public int ThresholdPercent { get; set; } = 12;
    public bool Registered { get; private set; }
    public bool DeviceSeen => _preparsed != IntPtr.Zero;

    /// <summary>+1 = next desktop, -1 = previous desktop.</summary>
    public event Action<int>? Swipe;

    /// <summary>Four fingers moved up.</summary>
    public event Action? SwipeUp;

    // ---- following the fingers (Animate) ----

    /// <summary>How far (% of touchpad width) the fingers move for one whole desktop.</summary>
    private const int PanFullPercent = 35;

    /// <summary>Sideways movement (% of width) before the desktops start to follow.</summary>
    private const int PanStartPercent = 3;

    private readonly Queue<(long Tick, double Progress)> _samples = new();
    private bool _panning;
    private double _panProgress;

    /// <summary>Desktops follow the fingers instead of switching once the swipe is far enough.</summary>
    public bool Animate { get; set; } = true;

    /// <summary>A sideways four-finger swipe has started.</summary>
    public event Action? PanBegin;

    /// <summary>Progress in desktops: positive = towards higher-numbered desktops.</summary>
    public event Action<double>? PanUpdate;

    /// <summary>Fingers lifted: final progress and velocity (desktops per second).</summary>
    public event Action<double, double>? PanEnd;

    public bool Register(IntPtr hwnd)
    {
        var device = new RAWINPUTDEVICE
        {
            UsagePage = PageDigitizer,
            Usage = UsageTouchpad,
            Flags = RIDEV_INPUTSINK, // receive input even though TauruSwapper never has focus
            Target = hwnd,
        };
        Registered = RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        Log.Write(Registered
            ? "Touchpad: listening for raw input"
            : $"Touchpad: RegisterRawInputDevices failed, error {Marshal.GetLastWin32Error()}");
        return Registered;
    }

    public void HandleInput(IntPtr rawInput)
    {
        if (!Enabled && !VerticalEnabled)
        {
            return;
        }
        uint headerSize = (uint)(8 + 2 * IntPtr.Size);
        uint size = 0;
        if (GetRawInputData(rawInput, RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size == 0)
        {
            return;
        }
        if (size > _bufferSize)
        {
            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
            }
            _buffer = Marshal.AllocHGlobal((int)size);
            _bufferSize = size;
        }
        if (GetRawInputData(rawInput, RID_INPUT, _buffer, ref size, headerSize) != size)
        {
            return;
        }
        if (Marshal.ReadInt32(_buffer, 0) != RIM_TYPEHID)
        {
            return;
        }
        if (!_loggedInput)
        {
            _loggedInput = true;
            Log.Write("Touchpad: first input received");
        }
        if (!LoadDevice(Marshal.ReadIntPtr(_buffer, 8)))
        {
            return;
        }
        uint reportSize = (uint)Marshal.ReadInt32(_buffer, (int)headerSize);
        uint reportCount = (uint)Marshal.ReadInt32(_buffer, (int)headerSize + 4);
        IntPtr reports = _buffer + (int)headerSize + 8;
        long now = Environment.TickCount64;
        for (uint r = 0; r < reportCount; r++)
        {
            ProcessReport(reports + (int)(r * reportSize), reportSize, now);
        }
    }

    private void ReleaseDevice()
    {
        if (_preparsed != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_preparsed);
            _preparsed = IntPtr.Zero;
        }
        _device = IntPtr.Zero;
        if (_panning)
        {
            _panning = false;
            PanEnd?.Invoke(_panProgress, 0);
        }
        _links.Clear();
        _hasContactCount = false;
        _yMin = 0;
        _yMax = 0;
        _frameRemaining = 0;
        _tracking = false;
        _lastCount = 0;
        Array.Clear(_contacts);
    }

    private bool LoadDevice(IntPtr device)
    {
        if (device == _device && _preparsed != IntPtr.Zero)
        {
            return true;
        }
        ReleaseDevice();
        uint size = 0;
        if (GetRawInputDeviceInfo(device, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size) != 0 || size == 0)
        {
            return false;
        }
        _preparsed = Marshal.AllocHGlobal((int)size);
        if (GetRawInputDeviceInfo(device, RIDI_PREPARSEDDATA, _preparsed, ref size) == uint.MaxValue)
        {
            ReleaseDevice();
            return false;
        }

        IntPtr caps = Marshal.AllocHGlobal(CapsSize);
        IntPtr valueCaps = IntPtr.Zero;
        try
        {
            if (HidP_GetCaps(_preparsed, caps) != HIDP_STATUS_SUCCESS)
            {
                ReleaseDevice();
                return false;
            }
            ushort count = (ushort)Marshal.ReadInt16(caps, CapsNumberInputValueCaps);
            if (count == 0)
            {
                ReleaseDevice();
                return false;
            }
            valueCaps = Marshal.AllocHGlobal(ValueCapsSize * count);
            if (HidP_GetValueCaps(HidP_Input, valueCaps, ref count, _preparsed) != HIDP_STATUS_SUCCESS)
            {
                ReleaseDevice();
                return false;
            }
            bool haveRange = false;
            for (int i = 0; i < count; i++)
            {
                IntPtr vc = valueCaps + i * ValueCapsSize;
                if (Marshal.ReadByte(vc, VcIsRange) != 0)
                {
                    continue;
                }
                ushort page = (ushort)Marshal.ReadInt16(vc, VcUsagePage);
                ushort usage = (ushort)Marshal.ReadInt16(vc, VcUsage);
                ushort link = (ushort)Marshal.ReadInt16(vc, VcLinkCollection);
                if (page == PageDigitizer && usage == UsageContactCount)
                {
                    _hasContactCount = true;
                    _countLink = link;
                    continue;
                }
                if (page == PageGeneric && usage == UsageY && _yMax <= _yMin)
                {
                    _yMin = Marshal.ReadInt32(vc, VcLogicalMin);
                    _yMax = Marshal.ReadInt32(vc, VcLogicalMax);
                    ushort ybits = (ushort)Marshal.ReadInt16(vc, VcBitSize);
                    if (_yMax <= _yMin && ybits > 0 && ybits < 31)
                    {
                        _yMin = 0;
                        _yMax = (1 << ybits) - 1;
                    }
                    continue;
                }
                if (page != PageGeneric || usage != UsageX)
                {
                    continue;
                }
                if (!haveRange)
                {
                    _xMin = Marshal.ReadInt32(vc, VcLogicalMin);
                    _xMax = Marshal.ReadInt32(vc, VcLogicalMax);
                    ushort bits = (ushort)Marshal.ReadInt16(vc, VcBitSize);
                    if (_xMax <= _xMin && bits > 0 && bits < 31)
                    {
                        _xMin = 0;
                        _xMax = (1 << bits) - 1;
                    }
                    haveRange = true;
                }
                // each finger lives in its own link collection; keep them in report order
                if (_links.Count < MaxContacts && !_links.Contains(link))
                {
                    _links.Add(link);
                }
            }
            _links.Sort();
            if (_links.Count == 0 || !haveRange || _xMax <= _xMin)
            {
                Log.Write($"Touchpad: device {device} not usable (finger slots {_links.Count}, x range {_xMin}..{_xMax})");
                ReleaseDevice();
                return false;
            }
            _device = device;
            Log.Write($"Touchpad: device {device} ready, {_links.Count} finger slots, " +
                      $"contact count {(_hasContactCount ? "yes" : "no")}, x range {_xMin}..{_xMax}");
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(caps);
            if (valueCaps != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(valueCaps);
            }
        }
    }

    private void ProcessReport(IntPtr report, uint length, long now)
    {
        if (_hasContactCount)
        {
            // hybrid mode: only the first report of a frame carries the finger total
            if (HidP_GetUsageValue(HidP_Input, PageDigitizer, _countLink, UsageContactCount, out uint count,
                    _preparsed, report, length) == HIDP_STATUS_SUCCESS && count > 0)
            {
                _frameRemaining = count;
            }
        }
        else
        {
            _frameRemaining = (uint)_links.Count;
        }

        for (int i = 0; i < _links.Count && _frameRemaining > 0; i++)
        {
            ushort link = _links[i];
            if (HidP_GetUsageValue(HidP_Input, PageGeneric, link, UsageX, out uint x, _preparsed, report, length)
                != HIDP_STATUS_SUCCESS)
            {
                continue;
            }
            if (HidP_GetUsageValue(HidP_Input, PageGeneric, link, UsageY, out uint y, _preparsed, report, length)
                != HIDP_STATUS_SUCCESS)
            {
                y = 0;
            }
            if (HidP_GetUsageValue(HidP_Input, PageDigitizer, link, UsageContactId, out uint id, _preparsed, report,
                    length) != HIDP_STATUS_SUCCESS)
            {
                id = link;
            }
            bool tip = false;
            uint usageCount = (uint)_usages.Length;
            if (HidP_GetUsages(HidP_Input, PageDigitizer, link, _usages, ref usageCount, _preparsed, report, length)
                == HIDP_STATUS_SUCCESS)
            {
                for (int j = 0; j < usageCount; j++)
                {
                    if (_usages[j] == UsageTipSwitch)
                    {
                        tip = true;
                    }
                }
            }
            _frameRemaining--;
            UpdateContact(id, tip, (int)x, (int)y, now);
        }

        if (_frameRemaining == 0)
        {
            Evaluate(now);
        }
    }

    private void UpdateContact(uint id, bool tip, int x, int y, long now)
    {
        int slot = -1;
        int free = -1;
        for (int i = 0; i < MaxContacts; i++)
        {
            if (_contacts[i].Used && _contacts[i].Id == id)
            {
                slot = i;
                break;
            }
            if (!_contacts[i].Used && free < 0)
            {
                free = i;
            }
        }
        if (!tip)
        {
            if (slot >= 0)
            {
                _contacts[slot].Used = false;
            }
            return;
        }
        if (slot < 0)
        {
            slot = free;
            if (slot < 0)
            {
                return;
            }
        }
        _contacts[slot] = new Contact { Id = id, Used = true, X = x, Y = y, Tick = now };
    }

    private void Evaluate(long now)
    {
        int count = 0;
        long sumX = 0;
        long sumY = 0;
        for (int i = 0; i < MaxContacts; i++)
        {
            if (!_contacts[i].Used)
            {
                continue;
            }
            if (now - _contacts[i].Tick > StaleMs)
            {
                _contacts[i].Used = false;
                continue;
            }
            count++;
            sumX += _contacts[i].X;
            sumY += _contacts[i].Y;
        }
        long needed = (long)(_xMax - _xMin) * ThresholdPercent / 100;
        if (count != _lastCount)
        {
            if (_tracking && !_fired)
            {
                Log.Write($"Swipe: 4 fingers lifted without switching (moved x {_maxDx}, y {_maxDy}; needed x {needed})");
            }
            _lastCount = count;
        }
        if (count != Fingers)
        {
            if (_panning)
            {
                // fingers lifted: hand over where the desktops are and how fast they were moving
                _panning = false;
                PanEnd?.Invoke(_panProgress, PanVelocity(now));
            }
            _tracking = false;
            return;
        }
        int x = (int)(sumX / count);
        int y = (int)(sumY / count);
        if (!_tracking)
        {
            _tracking = true;
            _fired = false;
            _startX = x;
            _startY = y;
            _maxDx = 0;
            _maxDy = 0;
            return;
        }
        int dx = x - _startX;
        int dy = y - _startY;
        if (_panning)
        {
            // desktops follow the fingers: progress 1.0 = one whole desktop
            double full = (_xMax - _xMin) * PanFullPercent / 100.0;
            _panProgress = (Natural ? -dx : dx) / full;
            _samples.Enqueue((now, _panProgress));
            while (_samples.Count > 2 && now - _samples.Peek().Tick > 100)
            {
                _samples.Dequeue();
            }
            PanUpdate?.Invoke(_panProgress);
            return;
        }
        if (_fired)
        {
            return; // one desktop per swipe
        }
        if (Math.Abs(dx) > Math.Abs(_maxDx)) _maxDx = dx;
        if (Math.Abs(dy) > Math.Abs(_maxDy)) _maxDy = dy;
        long neededY = _yMax > _yMin ? (long)(_yMax - _yMin) * ThresholdPercent / 100 : needed;
        if (VerticalEnabled && dy < 0 && -dy >= neededY && Math.Abs(dy) > Math.Abs(dx))
        {
            // fingers moved up (HID y grows downwards)
            _fired = true;
            Log.Write($"Swipe: fingers moved up (x {dx}, y {dy}, needed {neededY})");
            SwipeUp?.Invoke();
            return;
        }
        if (Enabled && Animate)
        {
            // start following the fingers as soon as the swipe is clearly sideways
            long start = (long)(_xMax - _xMin) * PanStartPercent / 100;
            if (Math.Abs(dx) >= start && Math.Abs(dx) > Math.Abs(dy) * 1.2)
            {
                _fired = true;
                _panning = true;
                _samples.Clear();
                Log.Write($"Swipe: following fingers {(dx < 0 ? "left" : "right")}");
                PanBegin?.Invoke();
                double full = (_xMax - _xMin) * PanFullPercent / 100.0;
                _panProgress = (Natural ? -dx : dx) / full;
                _samples.Enqueue((now, _panProgress));
                PanUpdate?.Invoke(_panProgress);
            }
            return;
        }
        if (!Enabled || Math.Abs(dx) < needed || Math.Abs(dx) <= Math.Abs(dy))
        {
            return;
        }
        _fired = true;
        Log.Write($"Swipe: fingers moved {(dx < 0 ? "left" : "right")} (x {dx}, y {dy}, needed {needed})");
        // natural (macOS): fingers move left -> go to the next desktop
        int delta = dx < 0 ? 1 : -1;
        if (!Natural)
        {
            delta = -delta;
        }
        Swipe?.Invoke(delta);
    }

    /// <summary>Desktops per second over the last ~100 ms (for flicks).</summary>
    private double PanVelocity(long now)
    {
        if (_samples.Count < 2)
        {
            return 0;
        }
        var first = _samples.Peek();
        double seconds = Math.Max(0.016, (now - first.Tick) / 1000.0);
        return (_panProgress - first.Progress) / seconds;
    }

    public void Dispose()
    {
        if (Registered)
        {
            var device = new RAWINPUTDEVICE
            {
                UsagePage = PageDigitizer,
                Usage = UsageTouchpad,
                Flags = RIDEV_REMOVE,
                Target = IntPtr.Zero,
            };
            RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            Registered = false;
        }
        ReleaseDevice();
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _bufferSize = 0;
        }
    }
}
