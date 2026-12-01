import XCTest
@testable import PodSwitchCore

@MainActor
final class AudioMonitorTests: XCTestCase {
    func testPausedMediaSessionDoesNotHideOtherProcessPlayback() {
        XCTAssertTrue(AudioMonitor.combinedPlaying(process: true, nowPlaying: false))
        XCTAssertTrue(AudioMonitor.combinedPlaying(process: false, nowPlaying: true))
        XCTAssertFalse(AudioMonitor.combinedPlaying(process: false, nowPlaying: false))
    }
}
