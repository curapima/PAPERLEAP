using System.Runtime.InteropServices;
using PAPERLEAP.Input;

namespace PAPERLEAP.Tests;

public sealed class WindowsGamepadSourceTests
{
    [Fact]
    public void MissingXInput_UsesLiveBluetoothReadingWithDistinctIdentity()
    {
        var xInput = new StubSource();
        var legacy = new StubSource { Sample = (0, new(GamepadButtons.A)) };
        var source = new WindowsGamepadSource(xInput, legacy);
        var sample = source.Read(0);
        Assert.Equal(100, sample.Controller);
        Assert.Equal(GamepadButtons.A, sample.State.Buttons);
        xInput.Sample = (0, new(GamepadButtons.B));
        sample = source.Read(33);
        Assert.Equal(0, sample.Controller);
        Assert.Equal(GamepadButtons.B, sample.State.Buttons);
        Assert.Equal(1, legacy.ReadCount); // Never dispatch both copies of the same controller.
        xInput.Sample = (null, default);
        legacy.Sample = (null, default);
        Assert.Null(source.Read(66).Controller);
    }

    [Fact]
    public void PairedDeviceWithoutLiveReading_IsNotReportedAsConnected()
    {
        var source = new LegacyXboxGamepadSource(_ => null, _ => Capabilities());
        Assert.Null(source.Read(0).Controller);
    }

    [Fact]
    public void ConnectionAndDisconnect_AreDetectedWithoutRestartOrPerFrameEnumeration()
    {
        var devices = new Dictionary<uint, LegacyJoystickState>();
        var probes = 0;
        var source = new LegacyXboxGamepadSource(index =>
        {
            probes++;
            return devices.TryGetValue(index, out var state) ? state : null;
        }, _ => Capabilities());
        Assert.Null(source.Read(0).Controller);
        var firstProbes = probes;
        devices[3] = Neutral();
        Assert.Null(source.Read(999).Controller);
        Assert.Equal(firstProbes, probes);
        Assert.Equal(3, source.Read(1000).Controller);
        firstProbes = probes;
        Assert.Equal(3, source.Read(1033).Controller);
        Assert.Equal(firstProbes + 1, probes);
        devices.Remove(3);
        Assert.Null(source.Read(1066).Controller);
        devices[8] = Neutral();
        Assert.Equal(8, source.Read(2000).Controller);
    }

    [Fact]
    public void UnrelatedJoystick_IsSkippedInFavorOfXbox()
    {
        var source = new LegacyXboxGamepadSource(index => index < 2 ? Neutral() : null,
            index => Capabilities(vendor: index == 0 ? (ushort)0x1234 : (ushort)0x045E));
        Assert.Equal(1, source.Read(0).Controller);
    }

    [Theory]
    [InlineData(0x045E, 0x0B13, 4, 15, 0x33, true)]
    [InlineData(0x045E, 0x0B12, 4, 15, 0x33, true)]
    [InlineData(0x1234, 0x0B13, 4, 15, 0x33, false)]
    [InlineData(0x045E, 0x1234, 4, 15, 0x33, false)]
    [InlineData(0x045E, 0x0B13, 6, 15, 0x33, false)]
    [InlineData(0x045E, 0x0B13, 4, 10, 0x33, false)]
    [InlineData(0x045E, 0x0B13, 4, 15, 0x03, false)]
    public void BluetoothFallback_RequiresKnownXboxIdentityAndLayout(int vendor, int product,
        uint axes, uint buttons, uint flags, bool supported)
    {
        var capabilities = Capabilities((ushort)vendor);
        capabilities.ProductId = (ushort)product;
        capabilities.AxisCount = axes;
        capabilities.ButtonCount = buttons;
        capabilities.Flags = flags;
        Assert.Equal(supported, LegacyXboxGamepadSource.IsSupported(capabilities));
    }

    [Theory]
    [InlineData(0, GamepadButtons.A)]
    [InlineData(1, GamepadButtons.B)]
    [InlineData(3, GamepadButtons.X)]
    [InlineData(4, GamepadButtons.Y)]
    [InlineData(6, GamepadButtons.LeftShoulder)]
    [InlineData(7, GamepadButtons.RightShoulder)]
    [InlineData(10, GamepadButtons.View)]
    [InlineData(11, GamepadButtons.Menu)]
    public void BluetoothButtons_PreserveHidUsageGaps(int bit, GamepadButtons expected)
    {
        var state = Neutral();
        state.Buttons = 1u << bit;
        Assert.Equal(expected, LegacyXboxGamepadSource.Translate(state, Capabilities()).Buttons);
    }

    [Fact]
    public void DigitalTriggers_AllowBothZoomDirectionsAndReturnToNeutral()
    {
        var state = Neutral();
        state.Buttons = (1u << 8) | (1u << 9);
        var sample = LegacyXboxGamepadSource.Translate(state, Capabilities());
        Assert.Equal(255, sample.LeftTrigger);
        Assert.Equal(255, sample.RightTrigger);
        Assert.Equal(GamepadButtons.None, sample.Buttons);
        sample = LegacyXboxGamepadSource.Translate(Neutral(), Capabilities());
        Assert.Equal(0, sample.LeftTrigger);
        Assert.Equal(0, sample.RightTrigger);
    }

    [Theory]
    [InlineData(0, GamepadButtons.Up)]
    [InlineData(4500, GamepadButtons.Up | GamepadButtons.Right)]
    [InlineData(9000, GamepadButtons.Right)]
    [InlineData(13500, GamepadButtons.Right | GamepadButtons.Down)]
    [InlineData(18000, GamepadButtons.Down)]
    [InlineData(22500, GamepadButtons.Down | GamepadButtons.Left)]
    [InlineData(27000, GamepadButtons.Left)]
    [InlineData(31500, GamepadButtons.Left | GamepadButtons.Up)]
    [InlineData(65535, GamepadButtons.None)]
    public void Pov_MapsDirectionsAndIgnoresNeutral(uint pov, GamepadButtons expected)
    {
        var state = Neutral();
        state.Pov = pov;
        Assert.Equal(expected, LegacyXboxGamepadSource.Translate(state, Capabilities()).Buttons);
    }

    [Fact]
    public void BothSticks_UseAllFourAxesWithCorrectVerticalDirection()
    {
        var state = Neutral();
        state.X = 65535;
        state.Y = 0;
        state.Z = 0;
        state.R = 65535;
        var sample = LegacyXboxGamepadSource.Translate(state, Capabilities());
        Assert.Equal(short.MaxValue, sample.LeftX);
        Assert.Equal(short.MaxValue, sample.LeftY);
        Assert.Equal(short.MinValue, sample.RightX);
        Assert.Equal(short.MinValue, sample.RightY);
        var mapper = new GamepadInputMapper();
        mapper.Update(LegacyXboxGamepadSource.Translate(Neutral(), Capabilities()), 0);
        state.Z = state.R = 32767;
        var input = mapper.Update(LegacyXboxGamepadSource.Translate(state, Capabilities()), 100);
        Assert.Equal(90, input.ScrollX);
        Assert.Equal(-90, input.ScrollY);
    }

    [Fact]
    public void NativeStructs_MatchWindowsJoystickAbi()
    {
        Assert.Equal(52, Marshal.SizeOf<LegacyJoystickState>());
        Assert.Equal(728, Marshal.SizeOf<LegacyJoystickCapabilities>());
    }

    private static LegacyJoystickState Neutral() => new()
        { X = 32767, Y = 32767, Z = 32767, R = 32767, Pov = 65535 };

    private static LegacyJoystickCapabilities Capabilities(ushort vendor = 0x045E) => new()
    {
        VendorId = vendor, ProductId = 0x0B13, AxisCount = 4, ButtonCount = 15, Flags = 0x33,
        XMax = 65535, YMax = 65535, ZMax = 65535, RMax = 65535
    };

    private sealed class StubSource : IGamepadSource
    {
        public (int? Controller, GamepadState State) Sample { get; set; }
        public int ReadCount { get; private set; }
        public (int? Controller, GamepadState State) Read(long nowMilliseconds)
        {
            ReadCount++;
            return Sample;
        }
    }
}
