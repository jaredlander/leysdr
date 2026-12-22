// SPDX-License-Identifier: GPL-3.0-or-later

// A started program and the descriptors of its standard streams, over Foundation's `Process` on
// macOS and Linux and over `CLeylineOS` on Windows. Foundation's Windows `Process` lets every child
// inherit every open pipe, so closing one plugin's stdin never reaches it while another runs, gives
// `FileHandle`s no descriptor, and opens a console window for a daemon that has none
// (docs/design/windows.md, "Child programs").
//
// `ChildProcess` is what the daemon uses; this is only the part that differs by platform.

import EngineCore
import Foundation
#if canImport(Glibc)
import Glibc
#elseif canImport(Darwin)
import Darwin
#elseif os(Windows)
import CLeylineOS
#endif

struct ProgramStartError: Error, CustomStringConvertible {
    let description: String
}

/// What to run.
struct ProgramLaunch {
    var executable: String
    var args: [String] = []
    /// Nil starts it in the daemon's own directory.
    var directory: String?
    /// Nil inherits the daemon's.
    var environment: [String: String]?
    /// Windows only: the command line as the program is to see it, for `cmd.exe`, which does not
    /// read the C runtime's quoting. Used instead of `args`.
    var commandLine: String?
    /// The program writes where the daemon does, rather than to pipes.
    var sharesOutput = false
}

#if os(Windows)

/// Unchecked Sendable: set up in `start`, before any other thread sees it, and `Mutex` after that.
final class ProgramHandle: @unchecked Sendable {
    private let child: OpaquePointer
    let processIdentifier: Int32
    /// The write end of its stdin. Closed once, by `closeInput`.
    let input: Int32
    /// The read ends of its stdout and stderr, or -1 when it shares the daemon's.
    let output: Int32
    let errors: Int32

    private init(_ spawned: leyos_spawned) {
        child = spawned.child
        processIdentifier = Int32(truncatingIfNeeded: spawned.pid)
        input = spawned.input
        output = spawned.output
        errors = spawned.errors
    }

    deinit {
        if output >= 0 { OSFile.close(output) }
        if errors >= 0 { OSFile.close(errors) }
        leyos_child_free(child)
    }

    /// Starts the program. `onExit` hears its status once, on a thread of its own.
    static func start(_ launch: ProgramLaunch, onExit: @escaping @Sendable (Int32) -> Void) throws -> ProgramHandle {
        var spawned = leyos_spawned()
        // Windows keeps an environment sorted by name, whatever its case.
        let entries = launch.environment?.sorted { $0.key.uppercased() < $1.key.uppercased() }.map { "\($0.key)=\($0.value)" }
        let failure = withCStrings(launch.args) { args in
            withCStrings(entries ?? []) { environment in
                leyos_spawn(launch.executable, args.baseAddress, args.count, launch.commandLine, launch.directory,
                            entries == nil ? nil : environment.baseAddress, environment.count,
                            launch.sharesOutput ? 1 : 0, &spawned)
            }
        }
        guard failure == 0 else {
            var text = [CChar](repeating: 0, count: 512)
            _ = leyos_error_text(failure, &text, text.count)
            throw ProgramStartError(description: String(cString: text))
        }
        let handle = ProgramHandle(spawned)
        Thread.detachNewThread {
            onExit(handle.wait(milliseconds: UInt32.max) ?? 0)
        }
        return handle
    }

    /// The exit status once it has exited, or nil after `milliseconds`.
    private func wait(milliseconds: UInt32) -> Int32? {
        var status: Int32 = 0
        return leyos_child_wait(child, milliseconds, &status) == 1 ? status : nil
    }

    var isRunning: Bool { wait(milliseconds: 0) == nil }
    var terminationStatus: Int32 { wait(milliseconds: 0) ?? 0 }

    func closeInput() { OSFile.close(input) }

    /// Windows has no signal that asks a program to go: closing its stdin was the asking.
    func terminate() { leyos_child_kill(child) }
    func kill() { leyos_child_kill(child) }
}

/// Calls `body` with `strings` as C strings, in an array that is never empty.
private func withCStrings<R>(_ strings: [String], _ body: (UnsafeBufferPointer<UnsafePointer<CChar>?>) -> R) -> R {
    let copies = strings.map { UnsafePointer(_strdup($0)) }
    defer { copies.forEach { free(UnsafeMutableRawPointer(mutating: $0)) } }
    return (copies + [nil]).withUnsafeBufferPointer { body(UnsafeBufferPointer(rebasing: $0.dropLast())) }
}

#else

/// Unchecked Sendable: the process and its pipes are set up in `start` and only read afterwards.
final class ProgramHandle: @unchecked Sendable {
    private let process = Process()
    private let inputPipe = Pipe()
    private let outputPipe = Pipe()
    private let errorsPipe = Pipe()

    /// The write end of its stdin. Closed once, by `closeInput`; NSFileHandle raises an
    /// Objective-C exception for `fileDescriptor` once it is closed, so it is read here, once.
    let input: Int32
    /// The read ends of its stdout and stderr, or -1 when it shares the daemon's.
    let output: Int32
    let errors: Int32

    private init(_ launch: ProgramLaunch) {
        process.executableURL = URL(fileURLWithPath: launch.executable)
        process.arguments = launch.args
        if let directory = launch.directory { process.currentDirectoryURL = URL(fileURLWithPath: directory) }
        if let environment = launch.environment { process.environment = environment }
        process.standardInput = inputPipe
        input = inputPipe.fileHandleForWriting.fileDescriptor
        if launch.sharesOutput {
            output = -1
            errors = -1
        } else {
            process.standardOutput = outputPipe
            process.standardError = errorsPipe
            output = outputPipe.fileHandleForReading.fileDescriptor
            errors = errorsPipe.fileHandleForReading.fileDescriptor
        }
    }

    /// Starts the program. `onExit` hears its status once. Throws what `Process.run` throws.
    static func start(_ launch: ProgramLaunch, onExit: @escaping @Sendable (Int32) -> Void) throws -> ProgramHandle {
        // A write to a pipe whose reader died must be an error return, never a process-killing
        // signal. The daemon's main does this too; a test hosting the daemon in-process does not.
        signal(SIGPIPE, SIG_IGN)
        let handle = ProgramHandle(launch)
        handle.process.terminationHandler = { onExit($0.terminationStatus) }
        try handle.process.run()
        return handle
    }

    var processIdentifier: Int32 { process.processIdentifier }
    var isRunning: Bool { process.isRunning }
    var terminationStatus: Int32 { process.terminationStatus }

    func closeInput() { try? inputPipe.fileHandleForWriting.close() }

    /// Asks it to go, with `SIGTERM`.
    func terminate() { process.terminate() }

    func kill() { sendSignal(process.processIdentifier, SIGKILL) }
}

/// `kill(2)`, under a name `ProgramHandle` does not shadow with its own `kill()`.
private func sendSignal(_ pid: Int32, _ signal: Int32) {
    _ = kill(pid, signal)
}

#endif
