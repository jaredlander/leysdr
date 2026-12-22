// SPDX-License-Identifier: GPL-3.0-or-later

// How `leylined` hears that it should stop: SIGTERM or an interrupt, or on Windows, which has no
// SIGTERM, a named event that `ley daemon stop` sets, beside the console's Ctrl-C and close
// (docs/design/windows.md, "Stopping the daemon").

#if os(Windows)
import CLeylineOS
import Synchronization

/// The stream a stop request goes to. C calls back without a context, and a process has one daemon.
private let requested = Mutex<AsyncStream<Void>.Continuation?>(nil)
#endif
import Foundation

/// Resolves once the process is asked to stop.
/// Unchecked Sendable: `sources` only keeps the signal handlers alive and is never touched after init.
package final class StopRequests: @unchecked Sendable {
    private let stream: AsyncStream<Void>
    #if !os(Windows)
    private let sources: [DispatchSourceSignal]
    #endif

    package init() {
        let (stream, cont) = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        self.stream = stream
        #if os(Windows)
        requested.withLock { $0 = cont }
        _ = leyos_on_stop { requested.withLock { _ = $0?.yield(()) } }
        #else
        sources = [SIGTERM, SIGINT].map { sig in
            signal(sig, SIG_IGN)
            let src = DispatchSource.makeSignalSource(signal: sig, queue: .global())
            src.setEventHandler { cont.yield(()) }
            src.resume()
            return src
        }
        #endif
    }

    package func wait() async {
        for await _ in stream { return }
    }
}
