using PodSwitch.Core;
using Xunit;

namespace PodSwitch.Core.Tests;

public class CoordinatorTests
{
    private const string Target = "aa:bb:cc";

    private sealed class FakeSettings(bool automatic, bool peerEnabled = true) : ISettingsStore, IPeerSettingsStore
    {
        public Config CurrentConfig() => new(automatic, new HashSet<Category> { Category.Media }, Target);
        public PeerSettings CurrentPeerSettings() => new(peerEnabled, "peer.example.ts.net", 8765);
    }

    private sealed class FakeConnector : IBluetoothHandoff
    {
        public bool Paired = true;
        public int PairedChecks;
        public int ConnectCalls;
        public bool IsPaired(string id)
        {
            PairedChecks++;
            return Paired;
        }
        public bool IsActiveOutput(string id) => false;
        public void Connect(string id) => ConnectCalls++;
        public Task<bool> DisconnectAndWaitAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ConnectAndWaitAsync(string id, CancellationToken ct = default)
        {
            ConnectCalls++;
            return Task.FromResult(true);
        }
    }

    private sealed class FakePeer : IPeerSwitching
    {
        public TaskCompletionSource<PeerCheckResult> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Task<PeerCheckResult> ReleasePeerAsync(string host, int port, CancellationToken ct = default)
        {
            Calls++;
            return Release.Task;
        }
        public Task<bool> CheckPeerAsync(string host, int port, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakeNotifier : ISwitchFailureNotifier
    {
        public TaskCompletionSource<string> Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ShowFailure(string message) => Failure.TrySetResult(message);
    }

    [Fact]
    public async Task ManualSwitch_WhenAutomaticDisabled_WaitsForPeerReleaseBeforeConnecting()
    {
        var connector = new FakeConnector();
        var peer = new FakePeer();
        var coordinator = new Coordinator(new FakeSettings(automatic: false), connector, new FakeNotifier(), peer);
        var switching = coordinator.HandleAsync(new SwitchEvent.SwitchHere());
        Assert.Equal(1, peer.Calls);
        Assert.Equal(0, connector.ConnectCalls);
        peer.Release.SetResult(new(true, string.Empty));
        await switching.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, connector.ConnectCalls);
    }

    [Theory]
    [InlineData("等待另一台电脑回应超时。请先测试连接。")]
    [InlineData("请在另一台电脑的蓝牙设置里断开耳机。")]
    public async Task ManualSwitch_ShowsPeerGuidanceAndDoesNotConnectOnFailure(string guidance)
    {
        var connector = new FakeConnector();
        var peer = new FakePeer();
        var notifier = new FakeNotifier();
        var coordinator = new Coordinator(new FakeSettings(automatic: false), connector, notifier, peer);
        var switching = coordinator.HandleAsync(new SwitchEvent.SwitchHere());
        peer.Release.SetResult(new(false, guidance));
        var message = await notifier.Failure.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await switching.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(guidance, message);
        Assert.Equal(0, connector.ConnectCalls);
    }

    [Fact]
    public async Task ManualSwitch_RequiresCrossDeviceSettings()
    {
        var connector = new FakeConnector();
        var notifier = new FakeNotifier();
        var coordinator = new Coordinator(new FakeSettings(automatic: false, peerEnabled: false), connector, notifier);
        await coordinator.HandleAsync(new SwitchEvent.SwitchHere());
        Assert.Contains("Cross-device settings", await notifier.Failure.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, connector.ConnectCalls);
    }

    [Fact]
    public async Task AudioStarted_DoesNotQueryBluetoothWhenAutomaticDisabled()
    {
        var connector = new FakeConnector();
        var peer = new FakePeer();
        var coordinator = new Coordinator(new FakeSettings(automatic: false), connector, new FakeNotifier(), peer);
        await coordinator.HandleAsync(new SwitchEvent.AudioStarted(Category.Media));
        Assert.Equal(0, peer.Calls);
        Assert.Equal(0, connector.ConnectCalls);
        Assert.Equal(0, connector.PairedChecks);
    }

    [Fact]
    public async Task AudioStarted_ConnectsWhenAutomaticEnabled()
    {
        var connector = new FakeConnector();
        var peer = new FakePeer();
        var coordinator = new Coordinator(new FakeSettings(automatic: true), connector, new FakeNotifier(), peer);
        var switching = coordinator.HandleAsync(new SwitchEvent.AudioStarted(Category.Media));
        peer.Release.SetResult(new(true, string.Empty));
        await switching.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, connector.ConnectCalls);
    }

    [Fact]
    public async Task ManualSwitch_IgnoresAnotherRequestUntilCurrentSwitchFinishes()
    {
        var connector = new FakeConnector();
        var peer = new FakePeer();
        var coordinator = new Coordinator(new FakeSettings(automatic: true), connector, new FakeNotifier(), peer);

        var switching = coordinator.HandleAsync(new SwitchEvent.SwitchHere());
        await coordinator.HandleAsync(new SwitchEvent.AudioStarted(Category.Media)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, connector.PairedChecks);
        Assert.Equal(1, peer.Calls);

        peer.Release.SetResult(new(true, string.Empty));
        await switching.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, connector.ConnectCalls);
    }
}
