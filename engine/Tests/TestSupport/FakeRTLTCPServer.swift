// SPDX-License-Identifier: GPL-3.0-or-later

// A fake rtl_tcp server, shared by the device tests in EngineCoreTests and the attach/detach tests
// in LeylineDaemonTests. Not part of the product: this target exists only so both suites can drive
// the same fake server.

import EngineCore
import Foundation

/// Minimal fake rtl_tcp server: accepts one client, sends the 12-byte header, streams a running
/// byte counter (`byte k == UInt8(k)`) and records every 5-byte command it receives.
/// Unchecked Sendable: mutable state is read and written only under `lock`.
package final class FakeRTLTCPServer: @unchecked Sendable {
    package let port: UInt16
    private let listener: TestSocket.Descriptor
    private let lock = NSLock()
    private var client: TestSocket.Descriptor?
    private var _commands: [[UInt8]] = []
    private var _clientGone = false
    private var stopped = false
    private let tuner: UInt32
    private let gainCount: UInt32
    /// Liveness of the two threads that hold the client descriptor. A descriptor closed while a
    /// thread still holds its number can be reissued to the next socket this process opens, and that
    /// thread's next send or recv then lands in someone else's connection: the server is closed and
    /// re-created on the same port in these tests, so that someone else is the device under test.
    private let acceptGroup = DispatchGroup()
    private let senderGroup = DispatchGroup()
    private var senderRunning = false

    /// - Parameter port: 0 picks an ephemeral port; pass a previous server's `port` to "restart" it.
    package init(tuner: UInt32 = 5, gainCount: UInt32 = 29, port: UInt16 = 0) throws {
        self.tuner = tuner
        self.gainCount = gainCount
        guard let (listener, port) = TestSocket.listen(port: port) else { throw EngineError.deviceIO("fake server bind failed") }
        self.listener = listener
        self.port = port
        let t = Thread { [self] in self.acceptLoop() }
        acceptGroup.enter()
        t.start()
    }

    package var commands: [[UInt8]] { lock.lock(); defer { lock.unlock() }; return _commands }
    package var clientGone: Bool { lock.lock(); defer { lock.unlock() }; return _clientGone }

    /// Ephemeral port that is currently closed (for connection-refused tests).
    package static func closedPort() throws -> UInt16 {
        let s = try FakeRTLTCPServer()
        let p = s.port
        s.stop()
        return p
    }

    /// Polled accept so `stop()` is noticed without closing the listener under this thread: a thread
    /// parked in accept() on a closed descriptor can be handed the next listener the process binds,
    /// and would then swallow a connection meant for it. Returns nil once the server is stopped.
    private func waitForClient() -> TestSocket.Descriptor? {
        while true {
            let accepted = TestSocket.accept(listener, milliseconds: 50)
            lock.lock(); let done = stopped; lock.unlock()
            switch accepted {
            case .client(let c):
                guard done else { return c }
                TestSocket.close(c)
                return nil
            case .nobody:
                if done { return nil }
            case .failed:
                return nil
            }
        }
    }

    private func acceptLoop() {
        defer { acceptGroup.leave() }
        guard let c = waitForClient() else { return }
        lock.lock(); client = c; lock.unlock()
        var header: [UInt8] = [0x52, 0x54, 0x4c, 0x30]
        for v in [tuner, gainCount] { header += [UInt8(v >> 24), UInt8((v >> 16) & 0xff), UInt8((v >> 8) & 0xff), UInt8(v & 0xff)] }
        header.withUnsafeBytes { _ = TestSocket.send(c, $0.baseAddress!, 12) }
        let sender = Thread { [self] in self.streamLoop(c) }
        senderGroup.enter()
        lock.lock(); senderRunning = true; lock.unlock()
        sender.start()
        // Command reader: blocking 5-byte reads until EOF.
        var buf = [UInt8](repeating: 0, count: 5)
        outer: while true {
            var filled = 0
            while filled < 5 {
                let n = buf.withUnsafeMutableBytes { TestSocket.receive(c, $0.baseAddress! + filled, 5 - filled) }
                if n <= 0 { break outer }
                filled += n
            }
            lock.lock(); _commands.append(buf); lock.unlock()
        }
        lock.lock(); _clientGone = true; lock.unlock()
    }

    /// Streams `UInt8(k)` for k = 0, 1, 2, ... in 4096-byte chunks, ~4 MB/s, until the client is gone.
    private func streamLoop(_ c: TestSocket.Descriptor) {
        defer { senderGroup.leave() }
        var chunk = [UInt8](repeating: 0, count: 4096)
        var k: UInt64 = 0
        while true {
            for i in 0..<4096 { chunk[i] = UInt8(truncatingIfNeeded: k &+ UInt64(i)) }
            let n = chunk.withUnsafeBytes { TestSocket.send(c, $0.baseAddress!, 4096) }
            if n <= 0 { return }
            k &+= UInt64(n)
            pause(microseconds: 1000)
        }
    }

    /// Server-side drop of the client connection (simulates rtl_tcp dying). `shutdown` wakes the
    /// sender and the command reader; both are joined before the descriptor is closed, so neither
    /// can touch the number once it is back in the pool.
    package func closeClient() {
        lock.lock()
        let c = client
        client = nil
        let hadSender = senderRunning
        senderRunning = false
        lock.unlock()
        guard let c else { return }
        TestSocket.shutdown(c)
        if hadSender { _ = senderGroup.wait(timeout: .now() + 2) }
        _ = acceptGroup.wait(timeout: .now() + 2)
        TestSocket.close(c)
    }

    package func stop() {
        lock.lock(); let already = stopped; stopped = true; lock.unlock()
        guard !already else { return }
        closeClient()
        _ = acceptGroup.wait(timeout: .now() + 2) // the accept loop is out of the listener
        TestSocket.close(listener)
    }

    deinit { stop() }
}
