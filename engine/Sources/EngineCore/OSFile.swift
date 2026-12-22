// SPDX-License-Identifier: GPL-3.0-or-later

// Files by descriptor, the same on every platform: POSIX calls on macOS and Linux, `CLeylineOS` on
// Windows, where Foundation's `FileHandle` has no descriptor and the C runtime's own `open` neither
// shares deletes nor sets an access list (docs/design/windows.md, "The operating system layer").
//
// A failure returns -1, or false, with the reason in `lastError`. Reads and writes retry a call a
// signal interrupted. None of them allocates, so the recording and playback paths may use them.

import Foundation
#if canImport(Glibc)
import Glibc
#elseif canImport(Darwin)
import Darwin
#elseif os(Windows)
import CLeylineOS
#endif

package enum OSFile {
    package enum Mode {
        /// An existing file, for reading.
        case read
        /// For writing, created if absent and emptied.
        case truncate
        /// For writing at its end, whoever else writes to it; created if absent.
        case append
        /// For both, created if absent.
        case readWrite
    }

    /// What a path names.
    package enum Kind: Equatable {
        case regular(size: UInt64)
        case other
        /// Nothing there, or nothing this process may look at; `lastError` says which.
        case missing
    }

    /// What taking a file's lock found.
    package enum Lock: Equatable { case taken, held, failed }

    /// The reason the last call on this thread failed, in the system's words.
    package static var lastError: String { String(cString: strerror(errno)) }

    /// Opens `path`; children do not inherit it. `ownerOnly` creates it so no other user can read
    /// it (mode 0600, or an access list that says the same).
    package static func open(_ path: String, _ mode: Mode, ownerOnly: Bool = false) -> Int32 {
        #if os(Windows)
        let raw = switch mode {
        case .read: LEYOS_READ
        case .truncate: LEYOS_TRUNCATE
        case .append: LEYOS_APPEND
        case .readWrite: LEYOS_READ_WRITE
        }
        return leyos_open(path, Int32(raw.rawValue), ownerOnly ? 1 : 0)
        #else
        let flags: Int32 = switch mode {
        case .read: O_RDONLY
        case .truncate: O_WRONLY | O_CREAT | O_TRUNC
        case .append: O_WRONLY | O_CREAT | O_APPEND
        case .readWrite: O_RDWR | O_CREAT
        }
        #if canImport(Glibc)
        let fd = Glibc.open(path, flags | O_CLOEXEC, ownerOnly ? 0o600 : 0o644)
        #else
        let fd = Darwin.open(path, flags | O_CLOEXEC, ownerOnly ? 0o600 : 0o644)
        #endif
        // The mode only applies to a new file; one left behind by a crash keeps its own.
        if fd >= 0, ownerOnly, mode == .truncate { _ = fchmod(fd, 0o600) }
        return fd
        #endif
    }

    /// Bytes read, 0 at the end, -1 on a failure.
    package static func read(_ fd: Int32, _ buffer: UnsafeMutableRawPointer, _ count: Int) -> Int {
        #if os(Windows)
        return Int(leyos_read(fd, buffer, count))
        #else
        while true {
            #if canImport(Glibc)
            let n = Glibc.read(fd, buffer, count)
            #else
            let n = Darwin.read(fd, buffer, count)
            #endif
            if n < 0, errno == EINTR { continue }
            return n
        }
        #endif
    }

    /// Bytes written, which may be fewer than `count`; -1 on a failure, which on a non-blocking
    /// pipe with no room is `wouldBlock`.
    package static func write(_ fd: Int32, _ bytes: UnsafeRawPointer, _ count: Int) -> Int {
        #if os(Windows)
        return Int(leyos_write(fd, bytes, count))
        #else
        while true {
            #if canImport(Glibc)
            let n = Glibc.write(fd, bytes, count)
            #else
            let n = Darwin.write(fd, bytes, count)
            #endif
            if n < 0, errno == EINTR { continue }
            return n
        }
        #endif
    }

    /// Writes all of `bytes`; false when any of it could not be written.
    package static func writeAll(_ fd: Int32, _ bytes: UnsafeRawBufferPointer) -> Bool {
        var offset = 0
        while offset < bytes.count {
            let n = write(fd, bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
            guard n > 0 else { return false }
            offset += n
        }
        return true
    }

    /// Whether `error`, an `errno` a write left, says the pipe was full.
    package static func wouldBlock(_ error: Int32) -> Bool { error == EAGAIN || error == EWOULDBLOCK }

    package static func close(_ fd: Int32) {
        #if os(Windows)
        _ = leyos_close(fd)
        #elseif canImport(Glibc)
        _ = Glibc.close(fd)
        #else
        _ = Darwin.close(fd)
        #endif
    }

    /// Flushes the file to the disk.
    package static func sync(_ fd: Int32) -> Bool {
        #if os(Windows)
        return leyos_sync(fd) == 0
        #else
        return fsync(fd) == 0
        #endif
    }

    /// Moves to the start of the file.
    package static func rewind(_ fd: Int32) -> Bool {
        #if os(Windows)
        return leyos_rewind(fd) == 0
        #else
        return lseek(fd, 0, SEEK_SET) == 0
        #endif
    }

    /// Empties the file.
    package static func truncate(_ fd: Int32) -> Bool {
        #if os(Windows)
        return leyos_truncate(fd) == 0
        #else
        return ftruncate(fd, 0) == 0
        #endif
    }

    /// Takes the file's exclusive lock without waiting. The file stays readable by others.
    package static func lock(_ fd: Int32) -> Lock {
        #if os(Windows)
        switch leyos_lock(fd) {
        case 0: return .taken
        case 1: return .held
        default: return .failed
        }
        #else
        if flock(fd, LOCK_EX | LOCK_NB) == 0 { return .taken }
        return errno == EWOULDBLOCK ? .held : .failed
        #endif
    }

    package static func unlock(_ fd: Int32) {
        #if os(Windows)
        _ = leyos_unlock(fd)
        #else
        _ = flock(fd, LOCK_UN)
        #endif
    }

    /// Renames `from` to `to`, over whatever file is there.
    package static func replace(_ from: String, with to: String) -> Bool {
        #if os(Windows)
        return leyos_replace(from, to) == 0
        #else
        return rename(from, to) == 0
        #endif
    }

    @discardableResult
    package static func remove(_ path: String) -> Bool {
        #if os(Windows)
        return leyos_unlink(path) == 0
        #else
        return unlink(path) == 0
        #endif
    }

    package static func kind(of path: String) -> Kind {
        #if os(Windows)
        var size: UInt64 = 0
        switch leyos_stat(path, &size) {
        case 0: return .regular(size: size)
        case 1: return .other
        default: return .missing
        }
        #else
        var st = stat()
        guard stat(path, &st) == 0 else { return .missing }
        return (st.st_mode & S_IFMT) == S_IFREG ? .regular(size: UInt64(max(0, st.st_size))) : .other
        #endif
    }

    /// Points standard output or error (`target` 1 or 2, or any descriptor) at `fd`.
    package static func redirect(_ target: Int32, to fd: Int32) -> Bool {
        #if os(Windows)
        return leyos_redirect(fd, target) == 0
        #else
        return dup2(fd, target) >= 0
        #endif
    }

    /// Makes a write to the pipe `fd` return `wouldBlock` when there is no room, instead of waiting.
    package static func setNonBlocking(_ fd: Int32) {
        #if os(Windows)
        _ = leyos_set_nonblocking(fd)
        #else
        let flags = fcntl(fd, F_GETFL, 0)
        if flags >= 0 { _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK) }
        #endif
    }

    /// Waits until the pipe `fd` may have room, `milliseconds` at most. The descriptor may be
    /// closed meanwhile, which only ends the wait early.
    package static func waitForRoom(_ fd: Int32, milliseconds: Int32) {
        #if os(Windows)
        // A pipe is not something Windows can wait on, so the caller tries again shortly.
        Thread.sleep(forTimeInterval: Double(min(milliseconds, 5)) / 1000)
        #else
        var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
        _ = poll(&pfd, 1, milliseconds)
        #endif
    }
}

/// What the running process asks of the system.
package enum OSProcess {
    package static var id: Int32 { ProcessInfo.processInfo.processIdentifier }

    /// The environment's list separator: `PATH` and `LEYLINE_DECODERS` are written with it.
    #if os(Windows)
    package static let listSeparator: Character = ";"
    /// Ends an executable's file name.
    package static let executableSuffix = ".exe"
    #else
    package static let listSeparator: Character = ":"
    package static let executableSuffix = ""
    #endif

    /// `path` as this system writes it. The daemon joins paths with "/", which Windows accepts, but
    /// a path a person sees or pastes there has backslashes.
    package static func nativePath(_ path: String) -> String {
        #if os(Windows)
        return path.replacingOccurrences(of: "/", with: "\\")
        #else
        return path
        #endif
    }

    /// Whether `path` starts at a root rather than in some directory.
    package static func isAbsolute(_ path: String) -> Bool {
        #if os(Windows)
        let head = Array(path.utf8.prefix(3))
        func slash(_ b: UInt8) -> Bool { b == UInt8(ascii: "/") || b == UInt8(ascii: "\\") }
        if let first = head.first, slash(first) { return true }
        return head.count == 3 && head[1] == UInt8(ascii: ":") && slash(head[2])
        #else
        return path.hasPrefix("/")
        #endif
    }

    /// Readies the process for real-time pacing, once, before any capture runs. Windows rounds a
    /// sleep up to 15.6 ms unless it is asked not to; the others need nothing.
    package static func prepareForRealTime() {
        #if os(Windows)
        leyos_fine_timers()
        #endif
    }

    /// Raises the calling thread above ordinary work, where a thread's quality of service does not.
    package static func raiseThread() {
        #if os(Windows)
        leyos_raise_thread()
        #endif
    }

    /// Names the calling thread for the system's own tools, on Windows; the other platforms' calls
    /// are where they are used.
    package static func nameThread(_ name: String) {
        #if os(Windows)
        leyos_name_thread(name)
        #endif
    }
}
