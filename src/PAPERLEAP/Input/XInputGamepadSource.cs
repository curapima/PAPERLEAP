using System.Runtime.InteropServices;

namespace PAPERLEAP.Input;

internal sealed class XInputGamepadSource : IGamepadSource
{
    private bool _available = true;
    private int? _controller;
    private long _nextProbeAt;

    public (int? Controller, GamepadState State) Read(long nowMilliseconds)
    {
        if (!_available) return (null, default);
        try
        {
            if (_controller is { } controller && TryRead(controller, out var state))
                return (controller, state);
            _controller = null;
            if (nowMilliseconds < _nextProbeAt) return (null, default);
            _nextProbeAt = nowMilliseconds + 1000;
            for (var index = 0; index < 4; index++)
            {
                if (!TryRead(index, out state)) continue;
                _controller = index;
                return (index, state);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _available = false;
        }
        return (null, default);
    }

    private static bool TryRead(int controller, out GamepadState state)
    {
        var result = XInputGetState((uint)controller, out var native);
        state = new((GamepadButtons)(native.Buttons & 0xF33F), native.LeftTrigger, native.RightTrigger,
            native.LeftX, native.LeftY, native.RightX, native.RightY);
        return result == 0;
    }

    [DllImport("xinput1_4.dll", ExactSpelling = true)]
    private static extern uint XInputGetState(uint userIndex, out NativeState state);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeState
    {
        public uint PacketNumber;
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short LeftX;
        public short LeftY;
        public short RightX;
        public short RightY;
    }
}
