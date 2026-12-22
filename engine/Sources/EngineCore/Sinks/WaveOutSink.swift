// SPDX-License-Identifier: GPL-3.0-or-later

// System audio output on Windows: `CoreAudioSink`'s shape over waveOut (`CLeylineOS/audio.c`).

#if os(Windows)
import CLeylineOS
import Foundation
import Synchronization

/// What the audio thread reads, outliving the sink that made it until the device has closed.
private final class WaveOutFeed: Sendable {
    let ring: FloatRing
    /// `Float.bitPattern` of the output volume.
    let volume: Atomic<UInt32>
    let underruns = Atomic<UInt64>(0)

    init(ring: FloatRing, volume: Float) {
        self.ring = ring
        self.volume = Atomic(volume.bitPattern)
    }

    /// The audio thread's half: no allocation, no locks.
    func fill(_ out: UnsafeMutableBufferPointer<Float>) {
        let got = ring.pop(into: out)
        if got < out.count {
            underruns.wrappingAdd(1, ordering: .relaxed)
            for i in got ..< out.count { out[i] = 0 }
        }
        let gain = Float(bitPattern: volume.load(ordering: .relaxed))
        if gain != 1 { for i in 0 ..< got { out[i] *= gain } }
    }
}

/// Plays a channel's audio through waveOut. `write` pushes into a `FloatRing` (never blocks); the
/// audio thread drains it and fills with zeros on underrun.
/// Unchecked Sendable: `write` touches only the SPSC ring; `device` is closed once, under `closing`.
package final class WaveOutSink: PCMOnlyAudioSink, SystemAudioOutput, @unchecked Sendable {
    package let id: SinkID
    package let rate: UInt32
    private let feed: WaveOutFeed
    private let device: OpaquePointer
    private let closing = Atomic<Bool>(false)

    /// - Parameters:
    ///   - rate: the channel's audio rate; Windows converts to the device rate.
    ///   - volume: 0...1.
    ///   - deviceUID: an output device's endpoint id or name; an unknown one plays on the default.
    package init(id: SinkID = SinkID(), rate: UInt32, volume: Double, deviceUID: String?) throws {
        guard rate >= 2 else { throw EngineError.invalidArgument("unsupported audio rate \(rate) Hz") }
        self.id = id
        self.rate = rate
        // ~0.5 s of buffering keeps the audio thread fed across scheduling jitter.
        feed = WaveOutFeed(ring: FloatRing(capacity: Int(rate) / 2), volume: Float(max(0, min(1, volume))))
        var reason = [CChar](repeating: 0, count: 512)
        let context = Unmanaged.passUnretained(feed).toOpaque()
        let opened = leyos_wave_out_open(rate, deviceUID, { context, samples, frames in
            guard let context, let samples else { return }
            Unmanaged<WaveOutFeed>.fromOpaque(context).takeUnretainedValue()
                .fill(UnsafeMutableBufferPointer(start: samples, count: Int(frames)))
        }, context, &reason, reason.count)
        guard let opened else {
            throw EngineError.deviceIO("cannot open an audio device: \(String(cString: reason))", target: id.description)
        }
        device = opened
    }

    deinit { close() }

    /// Audio-thread underruns so far.
    package var underruns: UInt64 { feed.underruns.load(ordering: .relaxed) }

    /// Output volume 0...1.
    package var volume: Double {
        get { Double(Float(bitPattern: feed.volume.load(ordering: .relaxed))) }
        set { feed.volume.store(Float(max(0, min(1, newValue))).bitPattern, ordering: .relaxed) }
    }

    /// Hot path: one ring push; excess is dropped and counted by the ring.
    package func write(_ audio: SampleBuffer, at time: SampleTime) {
        guard audio.format == .f32 else { return }
        _ = feed.ring.push(UnsafeBufferPointer(start: audio.base.assumingMemoryBound(to: Float.self), count: audio.count))
    }

    package func flush() async { feed.ring.requestFlush() }

    /// Waits for the audio thread, 100 ms at most, on a thread of its own.
    package func closeSink() async {
        try? await BlockingWork.run { [self] in close() }
    }

    private func close() {
        guard !closing.exchange(true, ordering: .acquiringAndReleasing) else { return }
        leyos_wave_out_close(device)
    }
}
#endif
