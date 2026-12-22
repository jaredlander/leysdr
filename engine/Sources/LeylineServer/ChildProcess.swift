// SPDX-License-Identifier: GPL-3.0-or-later

// A program the daemon spawns with its three standard streams on pipes: the half a decoder plugin
// (`PluginProcess`) and a `ley` worker (`WorkerProcess`) share (docs/dev/engine-internals.md,
// "Decoders" and "Credentials and usage"). What goes over the pipes is the caller's; this file
// starts the child, reads its stderr a line at a time and stops it.
//
// Nothing here runs on the DSP thread (invariant 4): the stderr reader is a thread of its own that
// parks in a read.

import EngineCore
import Foundation
import Synchronization

/// One spawned child. Unchecked Sendable: `launch` is set before `run`, `program` in it, and both
/// are only read afterwards; the one field that changes later is behind a Mutex.
final class ChildProcess: @unchecked Sendable {
    /// What `run` starts. A caller may change the environment until then.
    var launch: ProgramLaunch
    private var program: ProgramHandle?
    /// The child's exit status, once.
    let exits: AsyncStream<Int32>
    private let exitContinuation: AsyncStream<Int32>.Continuation
    /// The last line the child wrote on stderr, and whether stderr has closed.
    private let stderrState = Mutex<(last: String?, closed: Bool)>((nil, false))

    /// `environment` nil inherits the daemon's.
    init(executable: String, args: [String], directory: String? = nil, environment: [String: String]? = nil) {
        (exits, exitContinuation) = AsyncStream<Int32>.makeStream()
        launch = ProgramLaunch(executable: executable, args: args, directory: directory, environment: environment)
    }

    /// The write end of the child's stdin and the read end of its stdout; -1 before `run`. A
    /// thread that reads `output` holds the child for as long, which keeps the descriptor open.
    var input: Int32 { program?.input ?? -1 }
    var output: Int32 { program?.output ?? -1 }
    var isRunning: Bool { program?.isRunning ?? false }
    var processIdentifier: Int32 { program?.processIdentifier ?? 0 }
    /// The status it exited with, once it is no longer running.
    var terminationStatus: Int32 { program?.terminationStatus ?? 0 }

    /// Starts the child. `onErrorLine` sees each line it writes on stderr, on the reader's thread.
    /// Throws when the program cannot be started.
    func run(onErrorLine: @escaping @Sendable (String) -> Void) throws {
        let continuation = exitContinuation
        do {
            program = try ProgramHandle.start(launch) { status in
                continuation.yield(status)
                continuation.finish()
            }
        } catch {
            exitContinuation.finish()
            throw error
        }
        readErrorLines(onErrorLine)
    }

    /// Closes the child's stdin. The caller does so once.
    func closeInput() { program?.closeInput() }

    /// The last line the child wrote on stderr, after waiting up to `seconds` for stderr to close:
    /// the exit status can arrive before the reader has seen the line written just before it.
    func lastErrorLine(waitingSeconds seconds: Double = 1) async -> String? {
        let deadline = ContinuousClock.now.advanced(by: .seconds(seconds))
        while ContinuousClock.now < deadline, !stderrState.withLock({ $0.closed }) {
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return stderrState.withLock { $0.last }
    }

    private func readErrorLines(_ onLine: @escaping @Sendable (String) -> Void) {
        let errFD = program?.errors ?? -1
        // The thread holds the child until its stderr closes, which is no longer than the child.
        Thread.detachNewThread { [self] in
            var line = [UInt8]()
            var chunk = [UInt8](repeating: 0, count: 4096)
            func finishLine() {
                guard !line.isEmpty else { return }
                let text = String(decoding: line, as: UTF8.self)
                stderrState.withLock { $0.last = text }
                onLine(text)
                line.removeAll(keepingCapacity: true)
            }
            while true {
                let got = chunk.withUnsafeMutableBytes { OSFile.read(errFD, $0.baseAddress!, 4096) }
                guard got > 0 else { break }
                for b in chunk[0..<got] {
                    if b == UInt8(ascii: "\n") { finishLine() } else { line.append(b) }
                }
            }
            finishLine()
            stderrState.withLock { $0.closed = true }
        }
    }

    /// Asks the child to go and then makes it: `SIGTERM`, a second to exit, then `SIGKILL`; Windows
    /// has only the second. The caller closes stdin and gives the child its own grace first, when it has one to give.
    func terminate() async {
        if isRunning { program?.terminate() }
        if await waitForExit(seconds: 1) { return }
        if isRunning { program?.kill() }
        _ = await waitForExit(seconds: 1)
    }

    /// `SIGKILL` at once, for a child that has already had its grace.
    func kill() async {
        if isRunning { program?.kill() }
        _ = await waitForExit(seconds: 1)
    }

    /// True once the child has exited, false if it is still running after `seconds`.
    func waitForExit(seconds: Double) async -> Bool {
        let deadline = ContinuousClock.now.advanced(by: .seconds(seconds))
        while ContinuousClock.now < deadline {
            if !isRunning { return true }
            try? await Task.sleep(nanoseconds: 20_000_000)
        }
        return !isRunning
    }
}
