import Foundation
import Network

// Rediscovers the paired Windows PC on the local network via Bonjour (_relay._tcp).
// Discovered IPv4 addresses are still strictly authenticated by the pinned TLS certificate.
enum BonjourDiscovery {
    static func findHost(matchingPin pin: String, timeout: TimeInterval = 4.0) async -> String? {
        let targetPrefix = String(pin.uppercased().prefix(16))
        guard !targetPrefix.isEmpty else { return nil }

        return await withCheckedContinuation { continuation in
            let queue = DispatchQueue(label: "dev.relaydrop.bonjour")
            let lock = NSLock()
            var finished = false
            var activeConnections: [NWConnection] = []

            let params = NWParameters()
            params.includePeerToPeer = false
            let browser = NWBrowser(for: .bonjourWithTXTRecord(type: "_relay._tcp", domain: "local."), using: params)

            func finish(_ host: String?) {
                lock.lock()
                if finished {
                    lock.unlock()
                    return
                }
                finished = true
                let conns = activeConnections
                activeConnections.removeAll()
                lock.unlock()

                browser.cancel()
                for c in conns { c.cancel() }
                continuation.resume(returning: host)
            }

            browser.browseResultsChangedHandler = { results, _ in
                for result in results {
                    guard case let .bonjour(txt) = result.metadata else { continue }
                    let advertisedPin = txt.dictionary["pin"]?.uppercased() ?? ""
                    guard !advertisedPin.isEmpty, advertisedPin == targetPrefix else { continue }

                    let tcpParams = NWParameters.tcp
                    if let ipOptions = tcpParams.defaultProtocolStack.internetProtocol as? NWProtocolIP.Options {
                        ipOptions.version = .v4
                    }
                    let conn = NWConnection(to: result.endpoint, using: tcpParams)
                    lock.lock()
                    if finished {
                        lock.unlock()
                        return
                    }
                    activeConnections.append(conn)
                    lock.unlock()

                    conn.stateUpdateHandler = { state in
                        switch state {
                        case .ready:
                            if case let .hostPort(host: .ipv4(ipv4), port: _) = conn.currentPath?.remoteEndpoint {
                                let b = [UInt8](ipv4.rawValue)
                                if b.count == 4 {
                                    let ip = "\(b[0]).\(b[1]).\(b[2]).\(b[3])"
                                    finish(ip)
                                    return
                                }
                            }
                            conn.cancel()
                        case .failed, .cancelled:
                            conn.cancel()
                        default:
                            break
                        }
                    }
                    conn.start(queue: queue)
                }
            }

            browser.stateUpdateHandler = { state in
                if case .failed = state {
                    finish(nil)
                }
            }

            browser.start(queue: queue)
            queue.asyncAfter(deadline: .now() + timeout) {
                finish(nil)
            }
        }
    }
}
