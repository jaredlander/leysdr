// SPDX-License-Identifier: GPL-3.0-or-later

// What the tests ask of the system, in one form for every platform.

import EngineCore
import Foundation
#if os(Windows)
import WinSDK
#endif

/// The temporary directory, ending in "/". With forward slashes on Windows too, so a path under it
/// can stand in JSON and shell text as it is.
package func testTemporaryDirectory() -> String {
    #if os(Windows)
    let dir = NSTemporaryDirectory().replacingOccurrences(of: "\\", with: "/")
    #else
    let dir = NSTemporaryDirectory()
    #endif
    return dir.hasSuffix("/") ? dir : dir + "/"
}

/// Blocks the calling thread.
package func pause(microseconds: UInt32) { Thread.sleep(forTimeInterval: Double(microseconds) / 1e6) }

#if os(Windows)
/// POSIX's names over the process environment, which `ProcessInfo` reads and a child inherits.
package func setenv(_ name: String, _ value: String, _: Int32) {
    _ = name.withCString(encodedAs: UTF16.self) { n in
        value.withCString(encodedAs: UTF16.self) { SetEnvironmentVariableW(n, $0) }
    }
}

package func unsetenv(_ name: String) {
    _ = name.withCString(encodedAs: UTF16.self) { SetEnvironmentVariableW($0, nil) }
}
#endif

/// Lets another thread run, for a loop that waits on one without sleeping.
package func yieldThread() {
    #if os(Windows)
    SwitchToThread()
    #else
    sched_yield()
    #endif
}

/// Whether `pid` names a running process.
package func processExists(_ pid: Int32) -> Bool {
    #if os(Windows)
    guard let process = OpenProcess(DWORD(PROCESS_QUERY_LIMITED_INFORMATION), false, DWORD(bitPattern: pid)) else { return false }
    defer { CloseHandle(process) }
    var code: DWORD = 0
    return GetExitCodeProcess(process, &code) && code == 259 // STILL_ACTIVE
    #else
    return kill(pid, 0) == 0
    #endif
}

/// Makes a FIFO, which only the POSIX systems keep in the file system.
package func makeFIFO(_ path: String) -> Bool {
    #if os(Windows)
    return false
    #else
    return mkfifo(path, 0o600) == 0
    #endif
}

/// The few socket calls the fake servers make: a thin cover over BSD sockets and Winsock.
enum TestSocket {
    #if os(Windows)
    typealias Descriptor = SOCKET
    private static let started: Bool = {
        var data = WSADATA()
        return WSAStartup(0x0202, &data) == 0
    }()
    #else
    typealias Descriptor = Int32
    #endif

    /// A listener on 127.0.0.1, or nil; port 0 picks one, which is returned.
    static func listen(port: UInt16) -> (Descriptor, UInt16)? {
        #if os(Windows)
        guard started else { return nil }
        let s = socket(AF_INET, Int32(SOCK_STREAM), 0)
        guard s != INVALID_SOCKET else { return nil }
        #else
        #if os(Linux)
        let s = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #else
        let s = socket(AF_INET, SOCK_STREAM, 0)
        #endif
        guard s >= 0 else { return nil }
        // Windows lets a port in TIME_WAIT be bound anyway, and gives this option another meaning.
        var one: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))
        #endif
        var addr = sockaddr_in()
        addr.sin_port = port.bigEndian
        #if os(Windows)
        addr.sin_family = ADDRESS_FAMILY(AF_INET)
        addr.sin_addr.S_un.S_addr = UInt32(0x7f00_0001).bigEndian
        #else
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = UInt32(0x7f00_0001).bigEndian
        #endif
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        let bound = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(s, $0, len) == 0 && systemListen(s) == 0 && getsockname(s, $0, &len) == 0
            }
        }
        guard bound else { close(s); return nil }
        return (s, UInt16(bigEndian: addr.sin_port))
    }

    enum Accepted { case client(Descriptor), nobody, failed }

    /// Waits up to `milliseconds` for a connection.
    static func accept(_ listener: Descriptor, milliseconds: Int32) -> Accepted {
        #if os(Windows)
        var pfd = WSAPOLLFD(fd: listener, events: Int16(POLLRDNORM), revents: 0)
        guard WSAPoll(&pfd, 1, milliseconds) > 0 else { return .nobody }
        let c = WinSDK.accept(listener, nil, nil)
        return c == INVALID_SOCKET ? .failed : .client(c)
        #else
        var pfd = pollfd(fd: listener, events: Int16(POLLIN), revents: 0)
        guard poll(&pfd, 1, milliseconds) > 0 else { return .nobody }
        let c = systemAccept(listener)
        if c < 0 { return errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK ? .nobody : .failed }
        #if !os(Linux)
        // macOS raises SIGPIPE on a write to a closed peer (the device under test closes first
        // in several cases); Linux gets the same effect from MSG_NOSIGNAL in `send`.
        var one: Int32 = 1
        setsockopt(c, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
        #endif
        return .client(c)
        #endif
    }

    static func send(_ s: Descriptor, _ bytes: UnsafeRawPointer, _ count: Int) -> Int {
        #if os(Windows)
        return Int(WinSDK.send(s, bytes.assumingMemoryBound(to: CChar.self), Int32(count), 0))
        #else
        return systemSend(s, bytes, count)
        #endif
    }

    static func receive(_ s: Descriptor, _ into: UnsafeMutableRawPointer, _ count: Int) -> Int {
        #if os(Windows)
        return Int(recv(s, into.assumingMemoryBound(to: CChar.self), Int32(count), 0))
        #else
        while true {
            let n = recv(s, into, count, 0)
            if n >= 0 || errno != EINTR { return n }
        }
        #endif
    }

    /// Ends the connection both ways, which wakes a thread blocked on it.
    static func shutdown(_ s: Descriptor) { systemShutdown(s) }

    static func close(_ s: Descriptor) {
        #if os(Windows)
        closesocket(s)
        #else
        systemClose(s)
        #endif
    }
}

// The system's calls, under names `TestSocket` does not shadow with its own.

private func systemListen(_ s: TestSocket.Descriptor) -> Int32 { listen(s, 1) }

private func systemShutdown(_ s: TestSocket.Descriptor) {
    #if os(Windows)
    _ = shutdown(s, SD_BOTH)
    #else
    _ = shutdown(s, Int32(SHUT_RDWR))
    #endif
}

#if !os(Windows)
private func systemClose(_ s: Int32) { _ = close(s) }

private func systemAccept(_ s: Int32) -> Int32 { accept(s, nil, nil) }

private func systemSend(_ s: Int32, _ bytes: UnsafeRawPointer, _ count: Int) -> Int {
    #if os(Linux)
    return send(s, bytes, count, Int32(MSG_NOSIGNAL))
    #else
    return send(s, bytes, count, 0)
    #endif
}
#endif
