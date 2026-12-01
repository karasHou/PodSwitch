namespace PodSwitch.Core;

public sealed class Coordinator
{
    private readonly ISettingsStore _settings;
    private readonly IBluetoothConnector _connector;
    private readonly IPeerSwitching? _peer;
    private readonly ISwitchFailureNotifier _notifier;
    private int _switchInProgress;

    public Coordinator(ISettingsStore settings, IBluetoothConnector connector, ISwitchFailureNotifier notifier, IPeerSwitching? peer = null)
    {
        _settings = settings;
        _connector = connector;
        _notifier = notifier;
        _peer = peer;
    }

    public async Task HandleAsync(SwitchEvent ev)
    {
        var config = _settings.CurrentConfig();
        var manual = ev is SwitchEvent.SwitchHere;
        if (!manual && (ev is not SwitchEvent.AudioStarted || !config.Enabled)) return;
        if (Interlocked.CompareExchange(ref _switchInProgress, 1, 0) != 0) return;
        try
        {
            var target = config.TargetDeviceId;
            if (target is null || !_connector.IsPaired(target))
            {
                if (manual)
                    ShowFailure("本机还没选到已配对的耳机。请先在系统蓝牙中配对，再从 PodSwitch 菜单选择目标耳机。");
                return;
            }

            var status = new DeviceStatus(TargetPaired: true, TargetActiveOutput: _connector.IsActiveOutput(target));
            if (SwitchEngine.Decide(ev, config, status) == SwitchAction.Connect)
                await ConnectAsync(target, manual).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("Unexpected headphone switch failure: {0}", ex);
            ShowFailure("切换时遇到异常。请先在本机 PodSwitch 的跨设备设置中点「Test connection」，再检查两台电脑的蓝牙连接。");
        }
        finally
        {
            Volatile.Write(ref _switchInProgress, 0);
        }
    }

    private async Task ConnectAsync(string target, bool manual)
    {
        var peerSettings = (_settings as IPeerSettingsStore)?.CurrentPeerSettings() ?? PeerSettings.Disabled;
        if (!peerSettings.Enabled)
        {
            if (manual)
                ShowFailure("请在本机 PodSwitch 的「Cross-device settings…」打开跨设备切换，填入另一台电脑的 Peer MagicDNS，再测试连接。");
            else if (_connector is IBluetoothHandoff localHandoff)
                await localHandoff.ConnectAndWaitAsync(target).ConfigureAwait(false);
            else
                _connector.Connect(target);
            return;
        }

        if (string.IsNullOrWhiteSpace(peerSettings.Host))
        {
            ShowFailure("本机没填写另一台电脑的地址。请在 PodSwitch「Cross-device settings…」填写 Peer MagicDNS，再测试连接。");
            return;
        }

        if (_peer is null)
        {
            ShowFailure("本机无法发起跨设备切换。请重新打开 PodSwitch 后重试。");
            return;
        }

        var release = await _peer.ReleasePeerAsync(peerSettings.Host, peerSettings.Port).ConfigureAwait(false);
        if (!release.Success)
        {
            ShowFailure(release.Message);
            return;
        }

        if (_connector is not IBluetoothHandoff handoff)
        {
            ShowFailure("另一台电脑已确认断开耳机，但本机无法自动连接。请在本机蓝牙设置里手动连接耳机。");
            return;
        }

        if (!await handoff.ConnectAndWaitAsync(target).ConfigureAwait(false))
            ShowFailure("另一台电脑已确认断开耳机，但本机连接失败。请打开本机蓝牙设置，确认耳机开机并尝试手动连接。");
    }

    private void ShowFailure(string message)
    {
        _notifier.ShowFailure(message);
    }
}
