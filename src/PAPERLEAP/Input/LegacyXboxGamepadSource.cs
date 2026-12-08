using System.Runtime.InteropServices;

namespace PAPERLEAP.Input;

/// <summary>Fallback for Xbox Bluetooth HID devices exposed through the legacy joystick driver.</summary>
internal sealed class LegacyXboxGamepadSource : IGamepadSource
{
    private readonly Func<uint, LegacyJoystickState?> _read;
    private readonly Func<uint, LegacyJoystickCapabilities?> _getCapabilities;
    private int? _controller;
    private LegacyJoystickCapabilities _capabilities;
    private long _nextProbeAt;
    private bool _available = true;

    public LegacyXboxGamepadSource() : this(ReadNative, GetNativeCapabilities) { }

    internal LegacyXboxGamepadSource(Func<uint, LegacyJoystickState?> read,
        Func<uint, LegacyJoystickCapabilities?> getCapabilities)
    {
        _read = read;
        _getCapabilities = getCapabilities;
    }

    public (int? Controller, GamepadState State) Read(long nowMilliseconds)
    {
        if (!_available) return (null, default);
        try
        {
            if (_controller is { } controller && _read((uint)controller) is { } current)
                return (controller, Translate(current, _capabilities));
            _controller = null;
            if (nowMilliseconds < _nextProbeAt) return (null, default);
            _nextProbeAt = nowMilliseconds + 1000;
            for (uint index = 0; index < 16; index++)
            {
                // Presence alone is insufficient: a paired/asleep device must return a live reading.
                if (_read(index) is not { } state || _getCapabilities(index) is not { } capabilities ||
                    !IsSupported(capabilities)) continue;
                _controller = (int)index;
                _capabilities = capabilities;
                return (_controller, Translate(state, capabilities));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _available = false;
        }
        return (null, default);
    }

    internal static bool IsSupported(LegacyJoystickCapabilities capabilities) =>
        capabilities.VendorId == 0x045E &&
        capabilities.ProductId is 0x02E0 or 0x02FD or 0x0B05 or 0x0B12 or 0x0B13 &&
        capabilities.AxisCount == 4 && capabilities.ButtonCount == 15 &&
        (capabilities.Flags & 0x13) == 0x13;

    internal static GamepadState Translate(LegacyJoystickState state, LegacyJoystickCapabilities capabilities)
    {
        // This 15-button Bluetooth HID layout retains gaps at button usages 3 and 6.
        var buttons = GamepadButtons.None;
        Add(0, GamepadButtons.A);
        Add(1, GamepadButtons.B);
        Add(3, GamepadButtons.X);
        Add(4, GamepadButtons.Y);
        Add(6, GamepadButtons.LeftShoulder);
        Add(7, GamepadButtons.RightShoulder);
        Add(10, GamepadButtons.View);
        Add(11, GamepadButtons.Menu);

        // POV uses hundredths of a degree, clockwise from up; neutral is 0xFFFF.
        if (state.Pov < 36000)
        {
            var direction = ((state.Pov + 2250) / 4500) % 8;
            if (direction is 7 or 0 or 1) buttons |= GamepadButtons.Up;
            if (direction is 1 or 2 or 3) buttons |= GamepadButtons.Right;
            if (direction is 3 or 4 or 5) buttons |= GamepadButtons.Down;
            if (direction is 5 or 6 or 7) buttons |= GamepadButtons.Left;
        }

        // The four-axis HID profile exposes triggers as digital buttons, not analog axes.
        return new(buttons, (byte)((state.Buttons & (1u << 8)) != 0 ? 255 : 0),
            (byte)((state.Buttons & (1u << 9)) != 0 ? 255 : 0),
            NormalizeAxis(state.X, capabilities.XMin, capabilities.XMax),
            NormalizeAxis(state.Y, capabilities.YMin, capabilities.YMax, invert: true),
            NormalizeAxis(state.Z, capabilities.ZMin, capabilities.ZMax),
            NormalizeAxis(state.R, capabilities.RMin, capabilities.RMax, invert: true));

        void Add(int bit, GamepadButtons button)
        {
            if ((state.Buttons & (1u << bit)) != 0) buttons |= button;
        }
    }

    private static short NormalizeAxis(uint value, uint minimum, uint maximum, bool invert = false)
    {
        if (maximum <= minimum) return 0;
        var normalized = Math.Clamp(((double)value - minimum) / (maximum - minimum), 0, 1);
        if (invert) normalized = 1 - normalized;
        return (short)Math.Clamp(Math.Round(normalized * 65535 - 32768), short.MinValue, short.MaxValue);
    }

    private static LegacyJoystickState? ReadNative(uint index)
    {
        var state = new LegacyJoystickState { Size = (uint)Marshal.SizeOf<LegacyJoystickState>(), Flags = 0xFF };
        return JoyGetPosEx(index, ref state) == 0 ? state : null;
    }

    private static LegacyJoystickCapabilities? GetNativeCapabilities(uint index) =>
        JoyGetDevCapsW((nuint)index, out var capabilities, (uint)Marshal.SizeOf<LegacyJoystickCapabilities>()) == 0
            ? capabilities : null;

    [DllImport("winmm.dll", EntryPoint = "joyGetPosEx", ExactSpelling = true)]
    private static extern uint JoyGetPosEx(uint index, ref LegacyJoystickState state);

    [DllImport("winmm.dll", EntryPoint = "joyGetDevCapsW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint JoyGetDevCapsW(nuint index, out LegacyJoystickCapabilities capabilities, uint size);
}

[StructLayout(LayoutKind.Sequential)]
internal struct LegacyJoystickState
{
    public uint Size;
    public uint Flags;
    public uint X;
    public uint Y;
    public uint Z;
    public uint R;
    public uint U;
    public uint V;
    public uint Buttons;
    public uint ButtonNumber;
    public uint Pov;
    public uint Reserved1;
    public uint Reserved2;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct LegacyJoystickCapabilities
{
    public ushort VendorId;
    public ushort ProductId;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Name;
    public uint XMin;
    public uint XMax;
    public uint YMin;
    public uint YMax;
    public uint ZMin;
    public uint ZMax;
    public uint ButtonCount;
    public uint PeriodMin;
    public uint PeriodMax;
    public uint RMin;
    public uint RMax;
    public uint UMin;
    public uint UMax;
    public uint VMin;
    public uint VMax;
    public uint Flags;
    public uint MaxAxes;
    public uint AxisCount;
    public uint MaxButtons;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? RegistryKey;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? OemDriver;
}
