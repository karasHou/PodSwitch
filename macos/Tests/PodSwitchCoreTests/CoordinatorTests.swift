import XCTest
@testable import PodSwitchCore

@MainActor
final class CoordinatorTests: XCTestCase {
    final class FakeMonitor: AudioMonitoring {
        weak var delegate: AudioMonitorDelegate?
        var started = false
        var stopped = false
        func start() { started = true }
        func stop() { stopped = true }
        func emit(_ event: SwitchEvent) { delegate?.audioMonitor(self, didEmit: event) }
    }

    final class FakeBluetooth: BluetoothConnecting, @unchecked Sendable {
        var paired = true
        var active = false
        var connectCount = 0
        func isActiveOutput(deviceId: String) -> Bool { active }
        func isPaired(deviceId: String) -> Bool { paired }
        func connect(deviceId: String) { connectCount += 1 }
    }

    final class FakeSettings: SettingsStore, PeerSettingsProviding {
        var config: Config
        var peerSettings: PeerSettings
        init(enabled: Bool = true, peerEnabled: Bool = false, host: String = "windows.example.ts.net") {
            config = Config(enabled: enabled, enabledCategories: [.media], targetDeviceId: "headphones")
            peerSettings = PeerSettings(enabled: peerEnabled, host: host)
        }
    }

    actor FakePeer: PeerSwitching {
        let release: PeerCheckResult
        private(set) var releaseCount = 0
        init(release: PeerCheckResult = .success) { self.release = release }
        func releasePeer(host: String, port: UInt16) async -> PeerCheckResult {
            releaseCount += 1
            return release
        }
        func checkPeer(host: String, port: UInt16) async -> Bool { true }
    }

    func testMonitorLifecycleAndAutomaticSwitch() {
        let monitor = FakeMonitor()
        let bluetooth = FakeBluetooth()
        let settings = FakeSettings()
        let coordinator = Coordinator(monitor: monitor, bluetooth: bluetooth, settings: settings)
        coordinator.start()
        monitor.emit(.audioStarted(.media))
        coordinator.stop()
        XCTAssertTrue(monitor.started)
        XCTAssertTrue(monitor.stopped)
        XCTAssertEqual(bluetooth.connectCount, 1)
    }

    func testManualSwitchWithoutPeerReportsError() {
        let bluetooth = FakeBluetooth()
        let coordinator = Coordinator(monitor: FakeMonitor(), bluetooth: bluetooth, settings: FakeSettings())
        var error: String?
        coordinator.onManualSwitchFailure = { error = $0 }
        coordinator.handle(.switchToThisDevice)
        XCTAssertNotNil(error)
        XCTAssertEqual(bluetooth.connectCount, 0)
    }

    func testManualSwitchWithAutomaticDisabledReleasesPeerThenConnects() async {
        let bluetooth = FakeBluetooth()
        let peer = FakePeer()
        let settings = FakeSettings(enabled: false, peerEnabled: true)
        let coordinator = Coordinator(monitor: FakeMonitor(), bluetooth: bluetooth, peer: peer, settings: settings)
        coordinator.handle(.audioStarted(.media))
        coordinator.handle(.switchToThisDevice)
        for _ in 0..<50 {
            if bluetooth.connectCount == 1 { break }
            try? await Task.sleep(for: .milliseconds(10))
        }
        let releaseCount = await peer.releaseCount
        XCTAssertEqual(releaseCount, 1)
        XCTAssertEqual(bluetooth.connectCount, 1)
    }

    func testManualSwitchReportsPeerFailureWithoutConnecting() async {
        let failures: [(PeerCheckResult, String)] = [
            (.timedOut, "Test connection"),
            (.releaseFailed(.bluetooth), "在那台电脑的蓝牙设置里断开耳机")
        ]
        for (failure, nextStep) in failures {
            let bluetooth = FakeBluetooth()
            let peer = FakePeer(release: failure)
            let settings = FakeSettings(peerEnabled: true)
            let coordinator = Coordinator(monitor: FakeMonitor(), bluetooth: bluetooth, peer: peer, settings: settings)
            var error: String?
            coordinator.onManualSwitchFailure = { error = $0 }
            coordinator.handle(.switchToThisDevice)
            for _ in 0..<50 {
                if error != nil { break }
                try? await Task.sleep(for: .milliseconds(10))
            }
            XCTAssertTrue(error?.contains(nextStep) == true)
            XCTAssertEqual(bluetooth.connectCount, 0)
        }
    }

    func testLegacyAskPreferenceDoesNotSuppressAutomaticSwitch() {
        let suite = "PodSwitchTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set("ASK", forKey: "podswitch.mode")
        defaults.set(false, forKey: "podswitch.enabled")
        defaults.set("headphones", forKey: "podswitch.target.address")
        let settings = Settings(defaults: defaults)
        XCTAssertFalse(settings.config.enabled)
        var config = settings.config
        config.enabled = true
        settings.config = config
        XCTAssertEqual(SwitchEngine.decide(event: .audioStarted(.media), config: settings.config,
                                           status: DeviceStatus(targetPaired: true, targetActiveOutput: false)), .connect)
    }
}
