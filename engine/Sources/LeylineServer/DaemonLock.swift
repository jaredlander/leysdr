// SPDX-License-Identifier: GPL-3.0-or-later

// One daemon per socket. The connect() probe in `Daemon.prepareSocket` cannot tell two daemons
// starting in the same second apart: neither is listening yet, so both unlink, bind and go on to
// probe the radios together. An exclusive lock on a file beside the socket, taken before any of
// that, can: the second daemon fails before it touches the socket or the hardware.

import EngineCore
import Foundation

/// An exclusive lock (`OSFile.lock`) on `<socket>.lock`, held until `release()` or the process exits. The
/// holder's pid is written into the file, so a refused daemon can name it before the holder has
/// written its pidfile.
final class DaemonLock: Sendable {
    let path: String
    private let fd: Int32

    /// The lock file for a socket: the socket's path with `.lock` added, so two sockets in one
    /// directory (`ley daemon start` names each pidfile after its socket for the same reason)
    /// never share a lock.
    static func path(beside socket: String) -> String { socket + ".lock" }

    private init(path: String, fd: Int32) {
        self.path = path
        self.fd = fd
    }

    /// Takes the lock for `socket` without waiting. Throws `SOCKET_IN_USE` when another process
    /// (or another daemon in this one) holds it, naming its pid from the lock file or `pidfile`.
    static func acquire(socket: String, pidfile: String?) throws -> DaemonLock {
        let path = path(beside: socket)
        try FileManager.default.createDirectory(at: URL(fileURLWithPath: path).deletingLastPathComponent(),
                                                withIntermediateDirectories: true)
        let fd = OSFile.open(path, .readWrite)
        guard fd >= 0 else {
            throw EngineError(code: EngineError.Code.internalError, message: "cannot open \(path): \(OSFile.lastError)", target: path)
        }
        switch OSFile.lock(fd) {
        case .taken: break
        case .held:
            let holder = holderPid(fd: fd) ?? pidfile.flatMap(readPid(path:))
            OSFile.close(fd)
            throw EngineError(code: EngineError.Code.socketInUse, message: refusal(socket: socket, holder: holder), target: socket)
        case .failed:
            let why = OSFile.lastError
            OSFile.close(fd)
            throw EngineError(code: EngineError.Code.internalError, message: "cannot lock \(path): \(why)", target: path)
        }
        _ = OSFile.truncate(fd)
        _ = Array("\(OSProcess.id)\n".utf8).withUnsafeBytes { OSFile.writeAll(fd, $0) }
        return DaemonLock(path: path, fd: fd)
    }

    /// The refusal a second daemon prints.
    static func refusal(socket: String, holder: Int32?) -> String {
        if let holder { return "another leylined (pid \(holder)) is serving \(socket)" }
        return "another leylined is serving \(socket)"
    }

    /// Lets the lock go. The file stays: removing it would let a third daemon lock a fresh file
    /// while a second still waits on the old one.
    func release() {
        OSFile.unlock(fd)
        OSFile.close(fd)
    }

    private static func holderPid(fd: Int32) -> Int32? {
        var buf = [UInt8](repeating: 0, count: 32)
        let n = OSFile.read(fd, &buf, buf.count)
        guard n > 0 else { return nil }
        return parsePid(String(decoding: buf[0 ..< n], as: UTF8.self))
    }

    private static func readPid(path: String) -> Int32? {
        (try? String(contentsOfFile: path, encoding: .utf8)).flatMap(parsePid)
    }

    private static func parsePid(_ text: String) -> Int32? {
        guard let pid = Int32(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 0 else { return nil }
        return pid
    }
}
