namespace PAPERLEAP.Input;

[Flags]
public enum GamepadButtons : ushort
{
    None = 0,
    Up = 0x0001,
    Down = 0x0002,
    Left = 0x0004,
    Right = 0x0008,
    Menu = 0x0010,
    View = 0x0020,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000
}

public readonly record struct GamepadState(
    GamepadButtons Buttons = GamepadButtons.None,
    byte LeftTrigger = 0, byte RightTrigger = 0,
    short LeftX = 0, short LeftY = 0, short RightX = 0, short RightY = 0);

public enum GamepadCommand
{
    Left, Right, Up, Down, Previous, Next, Confirm, Back,
    FullScreen, Toolbar, Retry, ReaderMode, ZoomOut, ZoomIn
}

public sealed record GamepadInput(IReadOnlyList<GamepadCommand> Commands, double ScrollX, double ScrollY);

/// <summary>Maps samples independently of WPF, with edge-triggered buttons and bounded repeats.</summary>
public sealed class GamepadInputMapper
{
    private readonly Dictionary<GamepadCommand, long> _held = [];
    private bool _armed;
    private long _lastSampleAt;

    public void Reset()
    {
        _armed = false;
        _held.Clear();
        _lastSampleAt = 0;
    }

    public GamepadInput Update(GamepadState state, long nowMilliseconds)
    {
        var x = NormalizeAxis(state.LeftX, 7849) + NormalizeAxis(state.RightX, 8689);
        var y = NormalizeAxis(state.LeftY, 7849) + NormalizeAxis(state.RightY, 8689);
        if (!_armed)
        {
            // Connecting, returning from another app or closing a dialog requires neutral controls.
            _armed = state.Buttons == GamepadButtons.None &&
                state.LeftTrigger <= 30 && state.RightTrigger <= 30 &&
                NormalizeAxis(state.LeftX, 7849) == 0 && NormalizeAxis(state.LeftY, 7849) == 0 &&
                NormalizeAxis(state.RightX, 8689) == 0 && NormalizeAxis(state.RightY, 8689) == 0;
            _lastSampleAt = nowMilliseconds;
            return new([], 0, 0);
        }

        var commands = new List<GamepadCommand>();
        var buttons = state.Buttons;
        Add(GamepadCommand.Back, buttons.HasFlag(GamepadButtons.B));
        Add(GamepadCommand.FullScreen, buttons.HasFlag(GamepadButtons.Menu));
        Add(GamepadCommand.Toolbar, buttons.HasFlag(GamepadButtons.View));
        Add(GamepadCommand.Retry, buttons.HasFlag(GamepadButtons.X));
        Add(GamepadCommand.ReaderMode, buttons.HasFlag(GamepadButtons.Y));
        Add(GamepadCommand.Confirm, buttons.HasFlag(GamepadButtons.A));
        Add(GamepadCommand.Previous, buttons.HasFlag(GamepadButtons.LeftShoulder) && !buttons.HasFlag(GamepadButtons.RightShoulder), true);
        Add(GamepadCommand.Next, buttons.HasFlag(GamepadButtons.RightShoulder) && !buttons.HasFlag(GamepadButtons.LeftShoulder), true);
        Add(GamepadCommand.Left, buttons.HasFlag(GamepadButtons.Left) && !buttons.HasFlag(GamepadButtons.Right), true);
        Add(GamepadCommand.Right, buttons.HasFlag(GamepadButtons.Right) && !buttons.HasFlag(GamepadButtons.Left), true);
        Add(GamepadCommand.Up, buttons.HasFlag(GamepadButtons.Up) && !buttons.HasFlag(GamepadButtons.Down), true);
        Add(GamepadCommand.Down, buttons.HasFlag(GamepadButtons.Down) && !buttons.HasFlag(GamepadButtons.Up), true);
        Add(GamepadCommand.ZoomOut, state.LeftTrigger > 30 && state.RightTrigger <= 30, true);
        Add(GamepadCommand.ZoomIn, state.RightTrigger > 30 && state.LeftTrigger <= 30, true);

        var elapsed = Math.Clamp(nowMilliseconds - _lastSampleAt, 0, 100) / 1000d;
        _lastSampleAt = nowMilliseconds;
        return new(commands, Math.Clamp(x, -1, 1) * 900 * elapsed, -Math.Clamp(y, -1, 1) * 900 * elapsed);

        void Add(GamepadCommand command, bool pressed, bool repeat = false)
        {
            if (!pressed)
            {
                _held.Remove(command);
                return;
            }
            if (!_held.TryGetValue(command, out var repeatAt))
            {
                commands.Add(command);
                _held[command] = nowMilliseconds + 450;
            }
            else if (repeat && nowMilliseconds >= repeatAt)
            {
                commands.Add(command);
                // Never catch up missed repeats after a busy frame.
                _held[command] = nowMilliseconds + 200;
            }
        }
    }

    private static double NormalizeAxis(short value, int deadzone)
    {
        var magnitude = Math.Abs((int)value);
        if (magnitude <= deadzone) return 0;
        return Math.Sign(value) * Math.Min(1, (magnitude - deadzone) / (32767d - deadzone));
    }
}
