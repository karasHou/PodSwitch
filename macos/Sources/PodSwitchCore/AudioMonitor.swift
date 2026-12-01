import Foundation
import CoreAudio

/// CoreAudio-backed audio monitor feeding a `PlaybackEdgeDetector`.
@MainActor
public final class AudioMonitor: AudioMonitoring {

    public weak var delegate: AudioMonitorDelegate?

    private let detector: PlaybackEdgeDetector
    /// Boxed `ProcessPlaybackSignal` (macOS 14+); `nil` on the device fallback.
    private var processSignalBox: AnyObject?
    /// MediaRemote now-playing signal (macOS 14+), when the adapter is bundled.
    private var nowPlaying: NowPlayingSignal?
    private var defaultDeviceID = AudioObjectID(kAudioObjectUnknown)
    private var started = false

    private var lastProcessPlaying = false
    private var lastNowPlaying = false

    /// macOS 14+ process signal, when active.
    @available(macOS 14.0, *)
    private var processSignal: ProcessPlaybackSignal? { processSignalBox as? ProcessPlaybackSignal }

    /// A paused media session can coexist with audio from another process.
    private func combinedPlaying() -> Bool {
        Self.combinedPlaying(process: lastProcessPlaying, nowPlaying: lastNowPlaying)
    }

    static func combinedPlaying(process: Bool, nowPlaying: Bool) -> Bool {
        process || nowPlaying
    }

    private func recomputeCombined() {
        detector.runningChanged(combinedPlaying())
    }

    /// Locate the bundled MediaRemote adapter (script + framework), if present.
    private static func locateAdapter() -> (script: String, framework: String)? {
        guard let resources = Bundle.main.resourceURL else { return nil }
        let base = resources.appendingPathComponent("MediaRemoteAdapter")
        let script = base.appendingPathComponent("mediaremote-adapter.pl")
        let framework = base.appendingPathComponent("MediaRemoteAdapter.framework")
        let fm = FileManager.default
        guard fm.fileExists(atPath: script.path), fm.fileExists(atPath: framework.path) else { return nil }
        return (script.path, framework.path)
    }

    private static let defaultDeviceAddress = AudioObjectPropertyAddress(
        mSelector: kAudioHardwarePropertyDefaultOutputDevice,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )

    private static let isRunningAddress = AudioObjectPropertyAddress(
        mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )

    /// CoreAudio listener block; hops to the main actor before touching state.
    private lazy var listenerBlock: AudioObjectPropertyListenerBlock = { [weak self] inNumberAddresses, addresses in
        let buffer = UnsafeBufferPointer(start: addresses, count: Int(inNumberAddresses))
        let selectors = buffer.map { $0.mSelector }
        Task { @MainActor [weak self] in
            self?.handlePropertyChanges(selectors: selectors)
        }
    }

    public init(debounceInterval: TimeInterval = 0.75, sustainInterval: TimeInterval = 1.0) {
        self.detector = PlaybackEdgeDetector(
            debounceInterval: debounceInterval,
            sustainInterval: sustainInterval,
            stopScheduler: MainQueueDebounceScheduler(),
            sustainScheduler: MainQueueDebounceScheduler()
        )
        detector.onStarted = { [weak self] in
            guard let self else { return }
            self.delegate?.audioMonitor(self, didEmit: .audioStarted(.media))
        }
        detector.onStopped = { [weak self] in
            guard let self else { return }
            self.delegate?.audioMonitor(self, didEmit: .audioStopped)
        }
    }

    public func start() {
        guard !started else { return }
        started = true

        if #available(macOS 14.0, *) {
            let signal = ProcessPlaybackSignal()
            signal.onPlayingChanged = { [weak self] playing in
                self?.lastProcessPlaying = playing
                self?.recomputeCombined()
            }
            processSignalBox = signal
            signal.start()
            lastProcessPlaying = signal.currentlyPlaying()

            if let adapter = Self.locateAdapter() {
                let np = NowPlayingSignal(scriptPath: adapter.script, frameworkPath: adapter.framework)
                np.onChange = { [weak self] playing, _ in
                    guard let self else { return }
                    let playbackStarted = playing && !self.lastNowPlaying
                    self.lastNowPlaying = playing
                    // A media start remains meaningful when another process is already outputting.
                    if playbackStarted && self.detector.isPlaying {
                        self.delegate?.audioMonitor(self, didEmit: .audioStarted(.media))
                    }
                    self.recomputeCombined()
                }
                np.onUnavailable = { [weak self] in
                    self?.lastNowPlaying = false
                    self?.recomputeCombined()
                }
                nowPlaying = np
                np.start()
            }

            detector.runningChanged(combinedPlaying())
        } else {
            let systemObject = AudioObjectID(kAudioObjectSystemObject)
            AudioObjectAddPropertyListenerBlock(
                systemObject,
                &Self.mutableDefaultDeviceAddress,
                DispatchQueue.main,
                listenerBlock
            )
            attachToCurrentDefaultDevice()
            detector.runningChanged(readIsRunning(on: defaultDeviceID))
        }
    }

    public func stop() {
        guard started else { return }
        started = false

        detector.reset()

        nowPlaying?.stop()
        nowPlaying = nil
        lastNowPlaying = false
        lastProcessPlaying = false

        if #available(macOS 14.0, *), let signal = processSignal {
            signal.stop()
            processSignalBox = nil
        } else {
            let systemObject = AudioObjectID(kAudioObjectSystemObject)
            AudioObjectRemovePropertyListenerBlock(
                systemObject,
                &Self.mutableDefaultDeviceAddress,
                DispatchQueue.main,
                listenerBlock
            )
            detachFromCurrentDefaultDevice()
            defaultDeviceID = AudioObjectID(kAudioObjectUnknown)
        }
    }

    /// Re-evaluate audio already playing when the user enables automatic switching.
    public func checkCurrentPlayback() {
        if detector.isPlaying {
            delegate?.audioMonitor(self, didEmit: .audioStarted(.media))
        }
    }

    // MARK: - Device tracking

    private static var mutableDefaultDeviceAddress = AudioMonitor.defaultDeviceAddress
    private static var mutableIsRunningAddress = AudioMonitor.isRunningAddress

    private func attachToCurrentDefaultDevice() {
        defaultDeviceID = readDefaultOutputDevice()
        guard defaultDeviceID != AudioObjectID(kAudioObjectUnknown) else { return }
        AudioObjectAddPropertyListenerBlock(
            defaultDeviceID,
            &Self.mutableIsRunningAddress,
            DispatchQueue.main,
            listenerBlock
        )
    }

    private func detachFromCurrentDefaultDevice() {
        guard defaultDeviceID != AudioObjectID(kAudioObjectUnknown) else { return }
        AudioObjectRemovePropertyListenerBlock(
            defaultDeviceID,
            &Self.mutableIsRunningAddress,
            DispatchQueue.main,
            listenerBlock
        )
    }

    // MARK: - Property reads

    private func readDefaultOutputDevice() -> AudioObjectID {
        var deviceID = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var address = Self.defaultDeviceAddress
        let status = AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            &size,
            &deviceID
        )
        return status == noErr ? deviceID : AudioObjectID(kAudioObjectUnknown)
    }

    private func readIsRunning(on device: AudioObjectID) -> Bool {
        guard device != AudioObjectID(kAudioObjectUnknown) else { return false }
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        var address = Self.isRunningAddress
        let status = AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value)
        return status == noErr && value != 0
    }

    // MARK: - Change handling

    /// macOS 13 fallback only — the 14+ path registers no device listeners here.
    private func handlePropertyChanges(selectors: [AudioObjectPropertySelector]) {
        guard started else { return }

        if selectors.contains(kAudioHardwarePropertyDefaultOutputDevice) {
            detachFromCurrentDefaultDevice()
            attachToCurrentDefaultDevice()
            let running = readIsRunning(on: defaultDeviceID)
            detector.deviceChanged(runningNow: running)
        }

        if selectors.contains(kAudioDevicePropertyDeviceIsRunningSomewhere) {
            let running = readIsRunning(on: defaultDeviceID)
            detector.runningChanged(running)
        }
    }
}
