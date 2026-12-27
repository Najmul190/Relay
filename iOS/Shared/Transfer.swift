import Foundation
import Dispatch
import CryptoKit
import Security
import Darwin
import UniformTypeIdentifiers

struct Failure: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

enum TransferPermission: LocalizedError {
    case sendingDisabled
    case receivingDisabled

    var errorDescription: String? {
        switch self {
        case .sendingDisabled: return "Sending to the PC is disabled for this iPhone. Change its permissions in Paired iPhones on Windows."
        case .receivingDisabled: return "Receiving from the PC is disabled for this iPhone. Change its permissions in Paired iPhones on Windows."
        }
    }
}

struct Invite: Decodable { let host, pin, ticket: String }
struct Peer: Codable, Sendable {
    var host: String
    let pin, key: String

    static var localOnly: Bool {
        Bundle.main.object(forInfoDictionaryKey: "RelayLocalOnly") as? Bool == true
    }
    static func storage() throws -> URL {
        if localOnly {
            let root = try FileManager.default.url(for: .applicationSupportDirectory, in: .userDomainMask,
                                                   appropriateFor: nil, create: true)
            return root.appendingPathComponent("peer.json")
        }
        // SideStore can rename App Groups during provisioning.
        var groups = ["group.dev.relaydrop.shared"]
        if let url = Bundle.main.url(forResource: "embedded", withExtension: "mobileprovision"),
           let raw = try? Data(contentsOf: url),
           let start = raw.range(of: Data("<?xml".utf8)),
           let end = raw.range(of: Data("</plist>".utf8)),
           start.lowerBound < end.upperBound,
           let profile = try? PropertyListSerialization.propertyList(from: raw[start.lowerBound..<end.upperBound], format: nil) as? [String: Any],
           let ent = profile["Entitlements"] as? [String: Any],
           let ids = ent["com.apple.security.application-groups"] as? [String] {
            groups = ids.filter { $0.contains("relaydrop") } + groups
        }
        for id in groups {
            if let url = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: id) {
                return url.appendingPathComponent("peer.json")
            }
        }
        throw Failure("No shared App Group. Reinstall via SideStore with extensions enabled.")
    }
    static func load() throws -> Self {
        let url = try storage()
        guard FileManager.default.fileExists(atPath: url.path) else { throw Failure("Pair in Relay first.") }
        return try JSONDecoder().decode(Self.self, from: Data(contentsOf: url))
    }
    func save() throws {
        try JSONEncoder().encode(self).write(to: Self.storage(), options: [.atomic, .completeFileProtection])
    }

    static func pendingPairingURL() throws -> URL {
        try storage().deletingLastPathComponent().appendingPathComponent("pending-peer.json")
    }

    static func pendingPairing() throws -> Self {
        try JSONDecoder().decode(Self.self, from: Data(contentsOf: pendingPairingURL()))
    }
}

final class Pin: NSObject, URLSessionDelegate, URLSessionTaskDelegate {
    let expected: String
    init(_ value: String) { expected = value }
    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        if challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
           let trust = challenge.protectionSpace.serverTrust,
           let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let cert = chain.first,
           SHA256.hash(data: SecCertificateCopyData(cert) as Data).map({ String(format: "%02X", $0) }).joined() == expected {
            completionHandler(.useCredential, URLCredential(trust: trust))
        } else { completionHandler(.cancelAuthenticationChallenge, nil) }
    }
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

struct TransferProgress {
    let name: String
    let completed: Int64
    let total: Int64
    let bytesPerSecond: Double
}

private enum TransferResponse: LocalizedError {
    case interrupted(String)
    case identityMismatch(String)
    case offsetChanged
    case deliveryRemoved
    case unsupportedProbe

    var errorDescription: String? {
        switch self {
        case .interrupted(let message), .identityMismatch(let message): return message
        case .offsetChanged: return "The PC's resume position changed. Choose the file again to continue."
        case .deliveryRemoved: return "The PC removed this delivery."
        case .unsupportedProbe: return "This PC uses an earlier version of Relay."
        }
    }
}

struct Item: Decodable {
    let id, name, kind: String
    let size: Int64
    let sha256: String?
}
final class Transfer {
    let peer: Peer
    let session: URLSession
    let chunk: Int64 = 4 * 1024 * 1024
    init(_ peer: Peer, configuration: URLSessionConfiguration = .ephemeral) throws {
        var address = in_addr()
        guard inet_pton(AF_INET, peer.host, &address) == 1 else { throw Failure("Invalid PC address.") }
        self.peer = peer
        configuration.timeoutIntervalForRequest = 20
        configuration.urlCache = nil
        session = URLSession(configuration: configuration, delegate: Pin(peer.pin), delegateQueue: nil)
    }
    deinit { session.invalidateAndCancel() }

    /// Reuse the saved address whenever it still reaches the paired PC.
    /// Discovery supplies candidates only. The existing TLS pin and bearer
    /// credential must both succeed at a new address.
    static func connect(_ peer: Peer,
                        discover: @MainActor () async -> [String] = { await LocalDiscovery.addressesOnNetwork() },
                        configuration: @escaping @Sendable () -> URLSessionConfiguration = { .ephemeral }) async throws -> Transfer {
        let direct = try Transfer(peer, configuration: configuration())
        do {
            try await direct.probe()
            return direct
        } catch let error as TransferResponse {
            switch error {
            case .interrupted, .identityMismatch: break
            default: throw error
            }
            try Task.checkCancellation()
            let discovered = await discover()
            try Task.checkCancellation()
            // De-duplicate and bound the work even if a busy LAN reports many records.
            var seen: Set<String> = [peer.host]
            let candidates = discovered.filter { LocalDiscovery.isLocalCandidate($0) && seen.insert($0).inserted }
                .prefix(LocalDiscovery.maxCandidates)
            let host = await withTaskGroup(of: String?.self) { group -> String? in
                for host in candidates {
                    group.addTask {
                        var candidate = peer
                        candidate.host = host
                        guard let client = try? Transfer(candidate, configuration: configuration()) else { return nil }
                        do {
                            try await client.probe()
                            return host
                        } catch { return nil }
                    }
                }
                for await candidate in group {
                    if let candidate { group.cancelAll(); return candidate }
                }
                return nil
            }
            try Task.checkCancellation()
            guard let host else { throw error }
            var updated = peer
            updated.host = host
            return try Transfer(updated, configuration: configuration())
        }
    }

    private func probe() async throws {
        do { _ = try await call("/health", timeout: 3) }
        catch TransferResponse.unsupportedProbe {
            // Older Windows releases authenticate the original queue endpoint.
            _ = try await call("/queue", timeout: 3)
        }
    }

    static func pair(_ json: String) async throws {
        let invite = try JSONDecoder().decode(Invite.self, from: Data(json.utf8))
        if let pending = try? Peer.pendingPairing(), pending.pin == invite.pin {
            // The previous request may have succeeded before Relay could save it.
            // The new QR supplies the current address of the same certificate.
            var candidate = pending
            candidate.host = invite.host
            if (try? await confirmPairing(candidate)) != nil { return }
        }
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { $0.map { String(format:"%02X",$0) }.joined() }
        let peer = Peer(host: invite.host, pin: invite.pin, key: key)
        let client = try Transfer(peer)
        let pending = try Peer.pendingPairingURL()
        try JSONEncoder().encode(peer).write(to: pending, options: [.atomic, .completeFileProtection])
        _ = try await client.call("/pair", "POST", headers: ["X-Key":key,"X-Ticket":invite.ticket])
        try peer.save()
        try? FileManager.default.removeItem(at: pending)
    }

    private static func confirmPairing(_ peer: Peer) async throws {
        try await Transfer(peer).probe()
        try finishPairing(peer)
    }

    private static func finishPairing(_ peer: Peer) throws {
        try peer.save()
        if let pending = try? Peer.pendingPairingURL() {
            try? FileManager.default.removeItem(at: pending)
        }
    }

    static func recoverPairing() async throws {
        let client = try await connect(Peer.pendingPairing())
        try finishPairing(client.peer)
    }

    func call(_ path: String, _ method: String = "GET", headers: [String:String] = [:],
              query: [URLQueryItem] = [], body: Data? = nil, contentRange: String? = nil, timeout: TimeInterval? = nil) async throws -> Data {
        var parts = URLComponents()
        parts.scheme = "https"; parts.host = peer.host; parts.port = 48731; parts.path = path
        if !query.isEmpty { parts.queryItems = query }
        guard let url = parts.url else { throw Failure("Invalid request.") }
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpBody = body
        if path != "/pair" { request.setValue("Bearer "+peer.key, forHTTPHeaderField:"Authorization") }
        for (k,v) in headers { request.setValue(v, forHTTPHeaderField:k) }
        if let timeout { request.timeoutInterval = timeout }
        else if path == "/pair" { request.timeoutInterval = 10 }
        let data: Data
        let response: URLResponse
        do {
            (data, response) = try await session.data(for: request)
        } catch let error as URLError {
            try Task.checkCancellation()
            let app = Peer.localOnly ? "LiveContainer" : "Relay"
            switch error.code {
            case .timedOut, .cannotConnectToHost, .notConnectedToInternet, .networkConnectionLost:
                throw TransferResponse.interrupted("Couldn’t reach \(peer.host):48731 (\(error.errorCode)). Check Local Network access for \(app), Wi-Fi, the PC address and Windows Firewall.")
            case .cancelled, .serverCertificateUntrusted, .serverCertificateHasUnknownRoot,
                 .serverCertificateHasBadDate, .serverCertificateNotYetValid,
                 .secureConnectionFailed, .userCancelledAuthentication:
                throw TransferResponse.identityMismatch("Couldn’t verify the PC at \(peer.host). Check its address and the existing pairing.")
            default: throw error
            }
        }
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 404 && path == "/health" { throw TransferResponse.unsupportedProbe }
        if status == 409 && path == "/pair" {
            throw Failure("This pairing credential was already used. Open a new pairing code on the PC and try again.")
        }
        if status == 409 && method == "PUT" { throw TransferResponse.offsetChanged }
        if status == 404 && path.hasPrefix("/queue/") { throw TransferResponse.deliveryRemoved }
        if status == 403 {
            switch String(decoding: data, as: UTF8.self) {
            case "send-disabled": throw TransferPermission.sendingDisabled
            case "receive-disabled": throw TransferPermission.receivingDisabled
            default: throw Failure("The PC rejected this network. Connect to the same home network.")
            }
        }
        if status == 422 { throw Failure("The file changed or could not be verified. Choose it again to send a fresh copy.") }
        guard (200...299).contains(status) else {
            throw Failure(status == 401 ? "Pairing expired or revoked. Open Pair iPhone on the PC." : "PC returned HTTP \(status).")
        }
        if let contentRange {
            guard status == 206, (response as? HTTPURLResponse)?.value(forHTTPHeaderField: "Content-Range") == contentRange else {
                throw Failure("The PC returned an unexpected file range. Check for deliveries again to resume.")
            }
        }
        return data
    }

    func send(_ file: URL, progress: @MainActor (TransferProgress) -> Void) async throws {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        let size = Int64(try handle.seekToEnd())
        let name = file.lastPathComponent
        // Include the entire content so a changed file never resumes an unrelated upload.
        try handle.seek(toOffset: 0)
        var hash = SHA256()
        hash.update(data: Data(name.utf8))
        hash.update(data: Data([0]))
        while let bytes = try handle.read(upToCount: Int(chunk)), !bytes.isEmpty {
            try Task.checkCancellation()
            hash.update(data: bytes)
        }
        let digest = hash.finalize().map { String(format:"%02x",$0) }.joined()
        let key = "upload." + String(peer.key.prefix(8)) + digest
        let defaults = UserDefaults.standard
        let id = defaults.string(forKey: String(key)) ?? UUID().uuidString
        defaults.set(id, forKey: String(key))
        let path = "/upload/"+id
        func resumePosition() async throws -> Int64? {
            let state = String(decoding: try await call(path), as: UTF8.self)
            if state == "done" { return nil }
            guard let offset = Int64(state), offset >= 0, offset <= size else { throw Failure("Invalid resume position.") }
            return offset
        }
        var recovered = false
        var offset = try await resumePosition()
        while let position = offset {
            try Task.checkCancellation()
            let started = DispatchTime.now().uptimeNanoseconds
            try handle.seek(toOffset: UInt64(position))
            let data = try handle.read(upToCount: Int(min(chunk,size-position))) ?? Data()
            if data.isEmpty && position < size { throw Failure("The file changed while sending.") }
            do {
                _ = try await call(path,"PUT",query:[
                    URLQueryItem(name:"size",value:String(size)), URLQueryItem(name:"offset",value:String(position)),
                    URLQueryItem(name:"name",value:name), URLQueryItem(name:"digest",value:digest)],body:data)
            } catch let error as TransferResponse where !recovered {
                switch error {
                case .interrupted, .offsetChanged: break
                default: throw error
                }
                // The PC may have written some or all of the chunk before losing
                // the response. Ask where to resume before sending anything again.
                recovered = true
                try await Task.sleep(for: .milliseconds(500))
                offset = try await resumePosition()
                continue
            }
            let completed = position + Int64(data.count)
            await progress(TransferProgress(name: name, completed: completed, total: size,
                                            bytesPerSecond: rate(data.count, since: started)))
            offset = completed < size ? completed : nil
            recovered = false
        }
        defaults.removeObject(forKey: String(key))
    }

    private func rate(_ bytes: Int, since start: UInt64) -> Double {
        let seconds = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000_000
        return Double(bytes) / max(0.001, seconds)
    }

    private func fileDigest(_ url: URL) throws -> String {
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        var hash = SHA256()
        while let data = try file.read(upToCount: Int(chunk)), !data.isEmpty {
            try Task.checkCancellation()
            hash.update(data: data)
        }
        return hash.finalize().map { String(format: "%02X", $0) }.joined()
    }

    func collect(progress: @MainActor (TransferProgress) -> Void) async throws -> Int {
        let fm = FileManager.default
        let docs = try fm.url(for:.documentDirectory, in:.userDomainMask, appropriateFor:nil, create:true)
        let staging = try fm.url(for:.applicationSupportDirectory, in:.userDomainMask, appropriateFor:nil, create:true)
        return try await collect(into: docs, staging: staging, progress: progress)
    }

    func collect(into docs: URL, staging: URL, progress: @MainActor (TransferProgress) -> Void) async throws -> Int {
        let items = try JSONDecoder().decode([Item].self, from: await call("/queue"))
        let fm = FileManager.default
        var collected = 0
        deliveries: for item in items {
            try Task.checkCancellation()
            guard UUID(uuidString:item.id) != nil, !item.name.contains("/"), !["",".",".."].contains(item.name),
                  item.size >= 0 else { throw Failure("Invalid file metadata.") }
            let path = "/queue/"+item.id
            let partial = staging.appendingPathComponent(item.id)
            let receipt = "received."+item.id
            // Write the commit marker before moving the completed partial into
            // Documents. If Relay quits between the move and the acknowledgement,
            // an absent partial and a present marker mean the move already ran.
            let marker = staging.appendingPathComponent(item.id + ".commit")
            let moved = fm.fileExists(atPath: marker.path) && !fm.fileExists(atPath: partial.path)
            if !moved && !UserDefaults.standard.bool(forKey:receipt) {
                if !fm.fileExists(atPath:partial.path) { fm.createFile(atPath:partial.path,contents:nil) }
                let out = try FileHandle(forWritingTo: partial)
                defer { try? out.close() }
                var offset = Int64(try out.seekToEnd())
                guard offset <= item.size else { throw Failure("Invalid partial download.") }
                while offset < item.size {
                    try Task.checkCancellation()
                    let started = DispatchTime.now().uptimeNanoseconds
                    let end = offset + min(chunk, item.size - offset) - 1
                    let data: Data
                    do {
                        data = try await call(path, headers: ["Range":"bytes=\(offset)-\(end)"],
                                              contentRange: "bytes \(offset)-\(end)/\(item.size)")
                    } catch TransferResponse.deliveryRemoved {
                        try out.close()
                        try? fm.removeItem(at: marker)
                        try fm.removeItem(at: partial)
                        continue deliveries
                    }
                    guard data.count == end-offset+1 else { throw Failure("Incomplete download.") }
                    try out.write(contentsOf:data)
                    offset += Int64(data.count)
                    await progress(TransferProgress(name: item.name, completed: offset, total: item.size,
                                                    bytesPerSecond: rate(data.count, since: started)))
                }
                try out.synchronize()
                try out.close()
                try Task.checkCancellation()
                if let expected = item.sha256, try fileDigest(partial) != expected.uppercased() {
                    try? fm.removeItem(at: marker)
                    try fm.removeItem(at: partial)
                    throw Failure("The download of \(item.name) could not be verified. Check for deliveries again to download a fresh copy.")
                }
                let original = docs.appendingPathComponent(item.name)
                var dest = original
                var suffix = 2
                while fm.fileExists(atPath: dest.path) {
                    let stem = original.deletingPathExtension().lastPathComponent
                    dest = docs.appendingPathComponent("\(stem) (\(suffix))")
                    if !original.pathExtension.isEmpty { dest.appendPathExtension(original.pathExtension) }
                    suffix += 1
                }
                try Data().write(to: marker, options: .atomic)
                try fm.moveItem(at:partial,to:dest)
            }
            _ = try await call(path,"DELETE")
            try? fm.removeItem(at: marker)
            UserDefaults.standard.removeObject(forKey:receipt)
            collected += 1
        }
        return collected
    }
}
