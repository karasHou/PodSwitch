using PodSwitch.Core;
using Xunit;

namespace PodSwitch.Core.Tests;

public class SwitchEngineTests
{
    private static Config Cfg(bool enabled = true, string? target = "aa:bb:cc",
        IReadOnlySet<Category>? categories = null)
        => new(enabled, categories ?? new HashSet<Category> { Category.Media }, target);

    [Theory]
    [InlineData(true, true, false, SwitchAction.Connect)]
    [InlineData(false, true, false, SwitchAction.None)]
    [InlineData(true, false, false, SwitchAction.None)]
    [InlineData(true, true, true, SwitchAction.None)]
    public void AudioStarted_RespectsAutomaticSettingAndDeviceState(
        bool enabled, bool paired, bool active, SwitchAction expected)
    {
        Assert.Equal(expected, SwitchEngine.Decide(new SwitchEvent.AudioStarted(Category.Media),
            Cfg(enabled), new DeviceStatus(paired, active)));
    }

    [Fact]
    public void AudioStarted_IgnoresUnselectedCategory()
    {
        Assert.Equal(SwitchAction.None, SwitchEngine.Decide(new SwitchEvent.AudioStarted(Category.Media),
            Cfg(categories: new HashSet<Category>()), new DeviceStatus(true, false)));
    }

    [Theory]
    [InlineData(true, false, SwitchAction.Connect)]
    [InlineData(true, true, SwitchAction.None)]
    [InlineData(false, false, SwitchAction.None)]
    public void SwitchHere_WorksWithAutomaticDisabled(bool paired, bool active, SwitchAction expected)
    {
        Assert.Equal(expected, SwitchEngine.Decide(new SwitchEvent.SwitchHere(),
            Cfg(enabled: false), new DeviceStatus(paired, active)));
    }

    [Fact]
    public void MissingTargetAndStoppedAudio_DoNothing()
    {
        var status = new DeviceStatus(true, false);
        Assert.Equal(SwitchAction.None, SwitchEngine.Decide(new SwitchEvent.SwitchHere(), Cfg(target: null), status));
        Assert.Equal(SwitchAction.None, SwitchEngine.Decide(new SwitchEvent.AudioStopped(), Cfg(), status));
    }
}
