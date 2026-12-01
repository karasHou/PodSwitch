import Foundation
import CoreAudio
import IOBluetooth
import IOKit
import os

/// IOBluetooth-backed connector. Device IDs are Bluetooth addresses.
public struct BluetoothConnector: BluetoothHandoff {
    private static let maxAttempts = 2
    private static let attemptTimeout: TimeInterval = 8
    private static let pollInterval: TimeInterval = 0.4
    private static let log = Logger(subsystem: "com.podswitch.core", category: "BluetoothConnector")

    public init() {}

    public func isPaired(deviceId: String) -> Bool {
        pairedDevice(matching: deviceId) != nil
    }

    /// Compatibility entry point used by the original single-device flow.
    public func connect(deviceId: String) {
        Task { _ = await connectAndWait(deviceId: deviceId) }
    }

    /// Disconnects the paired device and waits until the Bluetooth stack reports it disconnected.
    public func disconnectAndWait(deviceId: String) async -> Bool {
        guard let device = pairedDevice(matching: deviceId) else { return false }
        guard device.isConnected() else { return true }

        let result = device.closeConnection()
        guard result == kIOReturnSuccess else {
            Self.log.error("closeConnection failed: \(result)")
            return false
        }

        for _ in 0..<32 {
            if !device.isConnected() { return true }
            try? await Task.sleep(for: .milliseconds(250))
        }
        return !device.isConnected()
    }

    /// Opens the connection and waits for the target to become the active audio output.
    public func connectAndWait(deviceId: String) async -> Bool {
        guard let device = pairedDevice(matching: deviceId) else { return false }
        if device.isConnected() && isActiveOutput(deviceId: deviceId) { return true }

        for attempt in 1...Self.maxAttempts {
            if !device.isConnected() {
                let result = device.openConnection()
                if result != kIOReturnSuccess {
                    Self.log.error("openConnection failed on attempt \(attempt): \(result)")
                }
            }

            let checks = Int(Self.attemptTimeout / Self.pollInterval)
            for _ in 0..<checks {
                if isActiveOutput(deviceId: deviceId) { return true }
                if device.isConnected(), let name = device.name {
                    setDefaultOutput(named: name)
                }
                try? await Task.sleep(for: .milliseconds(400))
            }
        }
        return isActiveOutput(deviceId: deviceId)
    }

    public func isActiveOutput(deviceId: String) -> Bool {
        guard let device = pairedDevice(matching: deviceId),
              let targetName = device.name, !targetName.isEmpty,
              let outputName = currentDefaultOutputName() else { return false }
        return outputName.localizedCaseInsensitiveContains(targetName)
            || targetName.localizedCaseInsensitiveContains(outputName)
    }

    private func pairedDevice(matching deviceId: String) -> IOBluetoothDevice? {
        let target = normalize(deviceId)
        guard let devices = IOBluetoothDevice.pairedDevices() as? [IOBluetoothDevice] else { return nil }
        return devices.first { device in
            guard let address = device.addressString else { return false }
            return normalize(address) == target
        }
    }

    private func normalize(_ address: String) -> String {
        address.lowercased()
            .replacingOccurrences(of: ":", with: "")
            .replacingOccurrences(of: "-", with: "")
    }

    /// A Bluetooth connection does not necessarily make the device the system output.
    private func setDefaultOutput(named targetName: String) {
        var devicesAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var size: UInt32 = 0
        let system = AudioObjectID(kAudioObjectSystemObject)
        guard AudioObjectGetPropertyDataSize(system, &devicesAddress, 0, nil, &size) == noErr, size > 0 else { return }
        var devices = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.stride)
        guard AudioObjectGetPropertyData(system, &devicesAddress, 0, nil, &size, &devices) == noErr else { return }
        let matches = devices.filter { id in
            guard let name = audioDeviceName(id), name.caseInsensitiveCompare(targetName) == .orderedSame else { return false }
            var address = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyStreams,
                mScope: kAudioDevicePropertyScopeOutput,
                mElement: kAudioObjectPropertyElementMain
            )
            var outputSize: UInt32 = 0
            return AudioObjectGetPropertyDataSize(id, &address, 0, nil, &outputSize) == noErr && outputSize > 0
        }
        // Avoid selecting a different device when multiple output devices share the name.
        guard matches.count == 1, var deviceID = matches.first else { return }
        var defaultAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        _ = AudioObjectSetPropertyData(system, &defaultAddress, 0, nil, UInt32(MemoryLayout<AudioObjectID>.size), &deviceID)
    }

    private func audioDeviceName(_ deviceID: AudioObjectID) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioObjectPropertyName,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var size = UInt32(MemoryLayout<CFString?>.size)
        var name: CFString?
        let status = withUnsafeMutablePointer(to: &name) {
            AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, $0)
        }
        return status == noErr ? name as String? : nil
    }

    private func currentDefaultOutputName() -> String? {
        var deviceID = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var deviceAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject), &deviceAddress, 0, nil, &size, &deviceID
        ) == noErr, deviceID != AudioObjectID(kAudioObjectUnknown) else { return nil }

        return audioDeviceName(deviceID)
    }
}
