import XCTest
@testable import PodSwitchCore

private typealias Category = PodSwitchCore.Category

final class SwitchEngineTests: XCTestCase {
    private func config(enabled: Bool = true, target: String? = "headphones", categories: Set<Category> = [.media]) -> Config {
        Config(enabled: enabled, enabledCategories: categories, targetDeviceId: target)
    }

    private func status(paired: Bool = true, active: Bool = false) -> DeviceStatus {
        DeviceStatus(targetPaired: paired, targetActiveOutput: active)
    }

    func testAutomaticSwitchRequiresEnabledAndMatchingCategory() {
        XCTAssertEqual(SwitchEngine.decide(event: .audioStarted(.media), config: config(), status: status()), .connect)
        XCTAssertEqual(SwitchEngine.decide(event: .audioStarted(.media), config: config(enabled: false), status: status()), .none)
        XCTAssertEqual(SwitchEngine.decide(event: .audioStarted(.call), config: config(), status: status()), .none)
    }

    func testManualSwitchWorksWithAutomaticDisabled() {
        XCTAssertEqual(SwitchEngine.decide(event: .switchToThisDevice, config: config(enabled: false), status: status()), .connect)
    }

    func testBothActionsRequirePairedTargetAndSkipAlreadyActiveOutput() {
        for event in [SwitchEvent.audioStarted(.media), .switchToThisDevice] {
            XCTAssertEqual(SwitchEngine.decide(event: event, config: config(target: nil), status: status()), .none)
            XCTAssertEqual(SwitchEngine.decide(event: event, config: config(), status: status(paired: false)), .none)
            XCTAssertEqual(SwitchEngine.decide(event: event, config: config(), status: status(active: true)), .none)
        }
    }

    func testAudioStoppedDoesNothing() {
        XCTAssertEqual(SwitchEngine.decide(event: .audioStopped, config: config(), status: status()), .none)
    }
}
