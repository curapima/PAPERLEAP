namespace PAPERLEAP.Input;

internal interface IGamepadSource
{
    (int? Controller, GamepadState State) Read(long nowMilliseconds);
}

internal sealed class WindowsGamepadSource : IGamepadSource
{
    private readonly IGamepadSource _xInput;
    private readonly IGamepadSource _legacy;

    public WindowsGamepadSource() : this(new XInputGamepadSource(), new LegacyXboxGamepadSource()) { }

    internal WindowsGamepadSource(IGamepadSource xInput, IGamepadSource legacy)
    {
        _xInput = xInput;
        _legacy = legacy;
    }

    public (int? Controller, GamepadState State) Read(long nowMilliseconds)
    {
        var sample = _xInput.Read(nowMilliseconds);
        if (sample.Controller is not null) return sample;
        sample = _legacy.Read(nowMilliseconds);
        // Distinct identities ensure changing backend resets held buttons and analog input.
        return (sample.Controller is { } controller ? controller + 100 : null, sample.State);
    }
}
