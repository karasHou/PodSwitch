import Foundation
import os

@MainActor
public final class Coordinator: AudioMonitorDelegate {
    private let monitor: any AudioMonitoring
    private let bluetooth: any BluetoothConnecting
    private let peer: any PeerSwitching
    private let settings: any SettingsStore
    private var switchInProgress = false
    public var onManualSwitchFailure: ((String) -> Void)?

    private static let log = Logger(subsystem: "com.podswitch.core", category: "Coordinator")

    public init(
        monitor: any AudioMonitoring,
        bluetooth: any BluetoothConnecting,
        peer: any PeerSwitching = PeerSwitchClient(),
        settings: any SettingsStore
    ) {
        self.monitor = monitor
        self.bluetooth = bluetooth
        self.peer = peer
        self.settings = settings
        self.monitor.delegate = self
    }

    public func start() { monitor.start() }
    public func stop() { monitor.stop() }

    public func handle(_ event: SwitchEvent) {
        let config = settings.config
        let isManual = event == .switchToThisDevice
        if isManual {
            let peer = (settings as? any PeerSettingsProviding)?.peerSettings ?? PeerSettings()
            guard peer.enabled, !peer.host.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                onManualSwitchFailure?("请在本机 PodSwitch 的「Cross-device settings…」打开跨设备切换，填入另一台电脑的 Peer MagicDNS，再测试连接。")
                return
            }
            guard let target = config.targetDeviceId, bluetooth.isPaired(deviceId: target) else {
                onManualSwitchFailure?("本机还没选到已配对的耳机。请先在系统蓝牙中配对，再从 PodSwitch 菜单选择目标耳机。")
                return
            }
        }
        let status = currentStatus(for: config)
        execute(SwitchEngine.decide(event: event, config: config, status: status), config: config, isManual: isManual)
    }

    public func audioMonitor(_ monitor: any AudioMonitoring, didEmit event: SwitchEvent) {
        handle(event)
    }

    private func currentStatus(for config: Config) -> DeviceStatus {
        guard let target = config.targetDeviceId else {
            return DeviceStatus(targetPaired: false, targetActiveOutput: false)
        }
        return DeviceStatus(
            targetPaired: bluetooth.isPaired(deviceId: target),
            targetActiveOutput: bluetooth.isActiveOutput(deviceId: target)
        )
    }

    private func execute(_ action: SwitchAction, config: Config, isManual: Bool) {
        switch action {
        case .none:
            break
        case .connect:
            performConnect(config: config, isManual: isManual)
        }
    }

    private func performConnect(config: Config, isManual: Bool) {
        guard let target = config.targetDeviceId else { return }
        let peerSettings = (settings as? any PeerSettingsProviding)?.peerSettings ?? PeerSettings()
        guard peerSettings.enabled else {
            bluetooth.connect(deviceId: target)
            return
        }
        guard !switchInProgress else { return }
        switchInProgress = true

        Task { @MainActor [weak self] in
            guard let self else { return }
            defer { self.switchInProgress = false }

            guard !peerSettings.host.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                self.logFailure(PeerCheckResult.invalidAddress.message, isManual: isManual)
                return
            }

            let release = await self.peer.releasePeer(host: peerSettings.host, port: peerSettings.port)
            guard release.isSuccess else {
                self.logFailure(release.message, isManual: isManual)
                return
            }

            if let handoff = self.bluetooth as? any BluetoothHandoff {
                let connected = await handoff.connectAndWait(deviceId: target)
                if !connected {
                    self.logFailure("另一台电脑已确认断开耳机，但本机连接失败。请打开本机蓝牙设置，确认耳机开机并尝试手动连接。", isManual: isManual)
                }
            } else {
                self.bluetooth.connect(deviceId: target)
            }
        }
    }

    private func logFailure(_ message: String, isManual: Bool) {
        Self.log.error("\(message, privacy: .public)")
        if isManual { onManualSwitchFailure?(message) }
    }
}
