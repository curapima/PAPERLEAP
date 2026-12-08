using PAPERLEAP.Input;

namespace PAPERLEAP.Tests;

public sealed class GamepadInputMapperTests
{
    [Theory]
    [InlineData(GamepadButtons.Left, GamepadCommand.Left)]
    [InlineData(GamepadButtons.Right, GamepadCommand.Right)]
    [InlineData(GamepadButtons.Up, GamepadCommand.Up)]
    [InlineData(GamepadButtons.Down, GamepadCommand.Down)]
    [InlineData(GamepadButtons.LeftShoulder, GamepadCommand.Previous)]
    [InlineData(GamepadButtons.RightShoulder, GamepadCommand.Next)]
    [InlineData(GamepadButtons.A, GamepadCommand.Confirm)]
    [InlineData(GamepadButtons.B, GamepadCommand.Back)]
    [InlineData(GamepadButtons.Menu, GamepadCommand.FullScreen)]
    [InlineData(GamepadButtons.View, GamepadCommand.Toolbar)]
    [InlineData(GamepadButtons.X, GamepadCommand.Retry)]
    [InlineData(GamepadButtons.Y, GamepadCommand.ReaderMode)]
    public void Press_ProducesExpectedCommand(GamepadButtons button, GamepadCommand command)
    {
        var mapper = ArmedMapper();
        Assert.Equal(command, Assert.Single(mapper.Update(new(button), 33).Commands));
    }

    [Fact]
    public void HeldPageTurn_WaitsThenRepeatsWithoutCatchingUp()
    {
        var mapper = ArmedMapper();
        var pressed = new GamepadState(GamepadButtons.RightShoulder);
        Assert.Single(mapper.Update(pressed, 100).Commands);
        Assert.Empty(mapper.Update(pressed, 549).Commands);
        Assert.Single(mapper.Update(pressed, 550).Commands);
        Assert.Empty(mapper.Update(pressed, 749).Commands);
        Assert.Single(mapper.Update(pressed, 10_000).Commands);
        Assert.Empty(mapper.Update(pressed, 10_001).Commands);
        mapper.Update(default, 10_010);
        Assert.Single(mapper.Update(pressed, 10_020).Commands);
    }

    [Theory]
    [InlineData(GamepadButtons.A)]
    [InlineData(GamepadButtons.B)]
    [InlineData(GamepadButtons.Menu)]
    [InlineData(GamepadButtons.View)]
    [InlineData(GamepadButtons.X)]
    [InlineData(GamepadButtons.Y)]
    public void ConfirmAndModeButtons_DoNotRepeat(GamepadButtons button)
    {
        var mapper = ArmedMapper();
        Assert.Single(mapper.Update(new(button), 33).Commands);
        Assert.Empty(mapper.Update(new(button), 1000).Commands);
        mapper.Update(default, 1033);
        Assert.Single(mapper.Update(new(button), 1066).Commands);
    }

    [Fact]
    public void ResetOrReconnect_RequiresNeutralBeforeResponding()
    {
        var mapper = new GamepadInputMapper();
        Assert.Empty(mapper.Update(new(GamepadButtons.B), 0).Commands);
        Assert.Empty(mapper.Update(new(GamepadButtons.B), 500).Commands);
        mapper.Update(default, 533);
        Assert.Single(mapper.Update(new(GamepadButtons.B), 566).Commands);
        mapper.Reset();
        Assert.Empty(mapper.Update(new(GamepadButtons.B), 1000).Commands);
        Assert.Empty(mapper.Update(new(LeftTrigger: 31), 1100).Commands);
        Assert.Empty(mapper.Update(new(LeftX: short.MaxValue), 1200).Commands);
        Assert.Empty(mapper.Update(new(GamepadButtons.B), 1300).Commands);
        mapper.Update(default, 1333);
        Assert.Single(mapper.Update(new(GamepadButtons.B), 1366).Commands);
    }

    [Fact]
    public void OppositeInputs_CancelAndReversingRespondsImmediately()
    {
        var mapper = ArmedMapper();
        Assert.Empty(mapper.Update(new(GamepadButtons.Left | GamepadButtons.Right |
            GamepadButtons.Up | GamepadButtons.Down | GamepadButtons.LeftShoulder | GamepadButtons.RightShoulder,
            255, 255), 33).Commands);
        Assert.Equal(GamepadCommand.Left, Assert.Single(mapper.Update(new(GamepadButtons.Left), 66).Commands));
        Assert.Equal(GamepadCommand.Right, Assert.Single(mapper.Update(new(GamepadButtons.Right), 99).Commands));
    }

    [Fact]
    public void Triggers_IgnoreRestingNoiseAndRepeatZoom()
    {
        var mapper = ArmedMapper();
        Assert.Empty(mapper.Update(new(LeftTrigger: 30, RightTrigger: 30), 33).Commands);
        Assert.Equal(GamepadCommand.ZoomIn, Assert.Single(mapper.Update(new(RightTrigger: 31), 66).Commands));
        Assert.Empty(mapper.Update(new(RightTrigger: 255), 100).Commands);
        Assert.Equal(GamepadCommand.ZoomIn, Assert.Single(mapper.Update(new(RightTrigger: 255), 516).Commands));
        Assert.Equal(GamepadCommand.ZoomOut, Assert.Single(mapper.Update(new(LeftTrigger: 255), 549).Commands));
    }

    [Fact]
    public void Sticks_FilterDriftAndScrollAtBoundedSpeedInAllDirections()
    {
        var mapper = ArmedMapper();
        var drift = mapper.Update(new(LeftX: 7849, LeftY: -7849, RightX: 8689, RightY: -8689), 33);
        Assert.Equal(0, drift.ScrollX);
        Assert.Equal(0, drift.ScrollY);
        var full = mapper.Update(new(LeftX: short.MaxValue, LeftY: short.MinValue,
            RightX: short.MaxValue, RightY: short.MinValue), 133);
        Assert.Equal(90, full.ScrollX);
        Assert.Equal(90, full.ScrollY);
        var delayed = mapper.Update(new(LeftX: short.MinValue, LeftY: short.MaxValue), 10_000);
        Assert.Equal(-90, delayed.ScrollX);
        Assert.Equal(-90, delayed.ScrollY);
        Assert.Empty(delayed.Commands);
    }

    private static GamepadInputMapper ArmedMapper()
    {
        var mapper = new GamepadInputMapper();
        mapper.Update(default, 0);
        return mapper;
    }
}
