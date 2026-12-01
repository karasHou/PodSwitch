using PodSwitch.App.Platform;
using PodSwitch.Core;

namespace PodSwitch.App;

internal sealed class TrayApp : ApplicationContext
{
    private readonly Control _uiAnchor = new();
    private readonly NotifyIcon _tray;
    private readonly JsonSettingsStore _settings = new();
    private readonly WindowsBluetoothConnector _bluetooth = new();
    private readonly TrayNotifier _notifier;
    private readonly WasapiAudioMonitor _monitor = new();
    private readonly Coordinator _coordinator;
    private readonly PeerSwitchServer _peerServer;
    private readonly ToolStripMenuItem _automaticItem = new("Automatic switching");
    private readonly ToolStripMenuItem _targetMenu = new("Target device");
    private readonly ToolStripMenuItem _peerStatus = new() { Enabled = false };
    private readonly ToolStripMenuItem _autostart = new("Start at login");
    private IReadOnlyList<(string Address, string Name)>? _pairedDevices;
    private bool _deviceRefreshInProgress;
    private bool _deviceQueryFailed;
    private volatile bool _closing;

    public TrayApp()
    {
        _ = _uiAnchor.Handle;
        _tray = new NotifyIcon { Icon = LoadTrayIcon(), Visible = true, Text = "PodSwitch" };
        _notifier = new TrayNotifier(_tray, _uiAnchor);
        _coordinator = new Coordinator(_settings, _bluetooth, _notifier, new PeerSwitchClient());
        _peerServer = new PeerSwitchServer(
            () => _settings.CurrentPeerSettings().Host,
            async () =>
            {
                var target = _settings.TargetDeviceId;
                if (target is null) return PeerReleaseReason.NoTarget;
                if (await _bluetooth.DisconnectAndWaitAsync(target).ConfigureAwait(false)) return null;
                return _bluetooth.IsPaired(target) ? PeerReleaseReason.Bluetooth : PeerReleaseReason.NoTarget;
            });
        RefreshPeerServer();

        _tray.ContextMenuStrip = BuildMenu();
        _monitor.Start(QueueSwitch);
        RefreshPairedDevices();
    }

    private void QueueSwitch(SwitchEvent ev)
    {
        if (ev is not SwitchEvent.AudioStopped)
            _ = Task.Run(() => _closing ? Task.CompletedTask : _coordinator.HandleAsync(ev));
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        _automaticItem.Click += (_, _) =>
        {
            var automatic = !_settings.Enabled;
            _settings.SetEnabled(automatic);
            if (automatic) _monitor.NotifyIfPlaying();
        };
        menu.Items.Add(_automaticItem);
        var switchHere = new ToolStripMenuItem("Switch to this device");
        switchHere.Click += (_, _) => QueueSwitch(new SwitchEvent.SwitchHere());
        menu.Items.Add(switchHere);

        menu.Items.Add(new ToolStripSeparator());
        _targetMenu.DropDownOpening += (_, _) => RebuildTargetMenu();
        RebuildTargetMenu();
        menu.Items.Add(_targetMenu);

        menu.Items.Add(new ToolStripSeparator());
        var peerSettings = new ToolStripMenuItem("Cross-device settings…");
        peerSettings.Click += (_, _) => ShowPeerSettings();
        menu.Items.Add(peerSettings);
        menu.Items.Add(_peerStatus);

        menu.Items.Add(new ToolStripSeparator());
        _autostart.Click += (_, _) => Autostart.SetEnabled(!_autostart.Checked);
        menu.Items.Add(_autostart);
        var quit = new ToolStripMenuItem("Quit PodSwitch");
        quit.Click += (_, _) => ExitApp();
        menu.Items.Add(quit);

        menu.Opening += (_, _) =>
        {
            _automaticItem.Checked = _settings.Enabled;
            _peerStatus.Text = _peerServer.IsRunning ? "Peer service: listening" : "Peer service: unavailable";
            _autostart.Checked = Autostart.IsEnabled();
            RefreshPairedDevices();
        };
        return menu;
    }

    private async void RefreshPairedDevices()
    {
        if (_closing || _deviceRefreshInProgress) return;
        _deviceRefreshInProgress = true;
        var previouslyLoaded = _pairedDevices is not null;
        try
        {
            _pairedDevices = await Task.Run(_bluetooth.ListPairedDevices);
            _deviceQueryFailed = false;
        }
        catch (Exception ex)
        {
            _deviceQueryFailed = true;
            System.Diagnostics.Trace.TraceWarning("Could not list paired Bluetooth devices: {0}", ex.Message);
        }
        finally
        {
            _deviceRefreshInProgress = false;
        }

        // Do not move an item under the pointer when refreshing an already populated submenu.
        if (!_closing && (!previouslyLoaded || !_targetMenu.DropDown.Visible))
            RebuildTargetMenu();
    }

    private void RebuildTargetMenu()
    {
        var items = _targetMenu.DropDownItems;
        while (items.Count > 0)
        {
            var oldItem = items[0];
            items.RemoveAt(0);
            oldItem.Dispose();
        }
        if (_pairedDevices is not { Count: > 0 } devices)
        {
            var status = _deviceQueryFailed ? "Bluetooth unavailable"
                : _pairedDevices is null ? "Loading Bluetooth devices…" : "No paired Bluetooth devices";
            items.Add(new ToolStripMenuItem(status) { Enabled = false });
            return;
        }

        var current = Normalize(_settings.TargetDeviceId);
        foreach (var (address, name) in devices)
        {
            var item = new ToolStripMenuItem(name) { Checked = Normalize(address) == current };
            item.Click += (_, _) => _settings.SetTarget(address, name);
            items.Add(item);
        }
    }

    private void ShowPeerSettings()
    {
        using var form = new PeerSettingsForm(_settings.CurrentPeerSettings());
        if (form.ShowDialog() != DialogResult.OK) return;
        _settings.SetPeerSettings(form.Settings);
        RefreshPeerServer();
    }

    private void RefreshPeerServer()
    {
        _peerServer.Stop();
        var peer = _settings.CurrentPeerSettings();
        if (peer.Enabled && !string.IsNullOrWhiteSpace(peer.Host))
            _peerServer.Start(peer.Port);
    }

    private void ExitApp()
    {
        _closing = true;
        _monitor.Stop();
        _peerServer.Stop();
        _tray.Visible = false;
        ExitThread();
    }

    private static string Normalize(string? address)
        => (address ?? string.Empty).Replace(":", "").Replace("-", "").ToLowerInvariant();

    private static Icon LoadTrayIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var icon = Icon.ExtractAssociatedIcon(exe);
                if (icon is not null) return icon;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing = true;
            _monitor.Stop();
            _peerServer.Stop();
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _uiAnchor.Dispose();
        }
        base.Dispose(disposing);
    }
}
