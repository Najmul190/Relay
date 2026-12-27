import Foundation
import Dispatch
import os
import CryptoKit
import Security
import Darwin
import UniformTypeIdentifiers

struct Failure: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

private func isOutOfStorage(_ error: Error) -> Bool {
    var current: NSError? = error as NSError
    var visited: Set<ObjectIdentifier> = []
    while let cause = current, visited.insert(ObjectIdentifier(cause)).inserted {
        if (cause.domain == NSCocoaErrorDomain && cause.code == CocoaError.fileWriteOutOfSpace.rawValue) ||
            (cause.domain == NSPOSIXErrorDomain && (cause.code == Int(ENOSPC) || cause.code == Int(EDQUOT))) {
            return true
        }
        current = cause.userInfo[NSUnderlyingErrorKey] as? NSError
    }
    return false
}

func downloadFailure(_ error: Error) -> Error {
    isOutOfStorage(error)
        ? Failure("This iPhone ran out of storage space. Free some space, then tap Check for deliveries to resume.")
        : error
}

@MainActor
func withUploadStaging(_ action: @MainActor (URL) async throws -> Void) async throws {
    try Task.checkCancellation()
    let manager = FileManager.default
    let directory = manager.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
    do {
        try manager.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? manager.removeItem(at: directory) }
        try await action(directory)
    } catch let error where isOutOfStorage(error) {
        throw Failure("This iPhone ran out of storage space while preparing the upload. Free some space on this iPhone and try sending again.")
    }
}

func windowsUploadName(_ original: String) -> String {
    let forbidden = CharacterSet(charactersIn: #"<>:"/\|?*"#)
    var name = original.unicodeScalars.map { scalar in
        scalar.value < 32 || forbidden.contains(scalar) ? "_" : String(scalar)
    }.joined()
    while name.last == " " || name.last == "." { name.removeLast() }
    if name.isEmpty { return "File" }
    // Windows reserves these stems even when followed by an extension.
    if name.range(of: #"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(\.|$)"#,
                  options: [.regularExpression, .caseInsensitive]) != nil {
        name = "_" + name
    }
    guard name.utf16.count > 255 else { return name }
    let component = name as NSString
    let ext = component.pathExtension
    let ending = ext.isEmpty || ext.utf16.count >= 254 ? "" : "." + ext
    let stem = ending.isEmpty ? name : component.deletingPathExtension
    var remaining = 255 - ending.utf16.count
    var prefix = String(stem.prefix { character in
        remaining -= String(character).utf16.count
        return remaining >= 0
    })
    while prefix.last == " " || prefix.last == "." { prefix.removeLast() }
    return (prefix.isEmpty ? "_" : prefix) + ending
}

struct BatchSendInterruption: LocalizedError {
    let confirmed: Int
    let total: Int
    let itemName: String?
    let cause: Error
    let wasCancelled: Bool

    var errorDescription: String? {
        let item = "item \(confirmed + 1)" + (itemName.map { " (“\($0)”)" } ?? "")
        let reason = wasCancelled ? "Stopped at \(item)." : "Couldn’t finish \(item). \(cause.localizedDescription)"
        let retry = confirmed + 1 == total ? "Select this item again to continue." : "Select this item and the remaining items again to continue."
        return "PC confirmed \(confirmed) of \(total) items. \(reason) \(retry)"
    }
}

@MainActor
func sendBatch<Source>(_ items: [Source], name: (Source) -> String?,
                       send: @MainActor (Source, Int) async throws -> Void) async throws {
    for (index, item) in items.enumerated() {
        do {
            try Task.checkCancellation()
            try await send(item, index + 1)
        } catch {
            throw BatchSendInterruption(confirmed: index, total: items.count, itemName: name(item),
                                        cause: error, wasCancelled: error is CancellationError || Task.isCancelled)
        }
    }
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

    private struct AddressHint: Codable {
        let pairing: String
        let configuredHost: String
        let host: String
    }

    private var pairingIdentifier: String {
        SHA256.hash(data: Data((pin + "\0" + key).utf8)).map { String(format: "%02x", $0) }.joined()
    }

    private static func addressHintURL() throws -> URL {
        try storage().deletingLastPathComponent().appendingPathComponent("recent-pc-address.json")
    }

    func rememberedAddress(at location: URL? = nil) -> String? {
        guard let file = try? (location ?? Self.addressHintURL()),
              let data = try? Data(contentsOf: file),
              let hint = try? JSONDecoder().decode(AddressHint.self, from: data),
              hint.pairing == pairingIdentifier, hint.configuredHost == host else { return nil }
        return hint.host
    }

    func rememberVerifiedAddress(_ address: String, at location: URL? = nil) throws {
        let previous = rememberedAddress(at: location)
        guard previous != address, address != host || previous != nil else { return }
        let file = try (location ?? Self.addressHintURL())
        let hint = AddressHint(pairing: pairingIdentifier, configuredHost: host, host: address)
        try JSONEncoder().encode(hint).write(to: file, options: [.atomic, .completeFileProtection])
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
    case deliveryUnavailable
    case unsupportedProbe

    var canReconnect: Bool {
        switch self {
        case .interrupted, .identityMismatch: return true
        default: return false
        }
    }

    var errorDescription: String? {
        switch self {
        case .interrupted(let message), .identityMismatch(let message): return message
        case .offsetChanged: return "The PC's resume position changed. Choose the file again to continue."
        case .deliveryRemoved: return "The PC removed this delivery."
        case .deliveryUnavailable: return "The queued file is temporarily unavailable on the PC."
        case .unsupportedProbe: return "This PC uses an earlier version of Relay."
        }
    }
}

struct Item: Decodable {
    let id, name, kind: String
    let size: Int64
    let sha256: String?
}

private struct DeliveryManifest: Decodable {
    let files: [Item]
    let unavailable: Set<UUID>
}

enum DeliveryIssue: Equatable, Sendable {
    case unavailable(Int)
    case verificationFailed(String)
}

final class Transfer {
    private let endpoint: OSAllocatedUnfairLock<Peer>
    private let discover: @MainActor () async -> [String]
    private let session: URLSession
    var peer: Peer { endpoint.withLock { $0 } }
    let chunk: Int64 = 4 * 1024 * 1024

    init(_ peer: Peer, configuration: URLSessionConfiguration = .ephemeral,
         discover: @escaping @MainActor () async -> [String] = { await LocalDiscovery.addressesOnNetwork() }) throws {
        var address = in_addr()
        guard inet_pton(AF_INET, peer.host, &address) == 1 else { throw Failure("Invalid PC address.") }
        endpoint = OSAllocatedUnfairLock(initialState: peer)
        self.discover = discover
        let config = configuration.copy() as! URLSessionConfiguration
        config.timeoutIntervalForRequest = 20
        config.urlCache = nil
        session = URLSession(configuration: config, delegate: Pin(peer.pin), delegateQueue: nil)
    }
    deinit { session.invalidateAndCancel() }

    /// Discovery supplies candidate addresses. The paired certificate and bearer
    /// credential still have to succeed before adopting a candidate.
    static func connect(_ peer: Peer, preferredAddress: String? = nil,
                        discover: @escaping @MainActor () async -> [String] = { await LocalDiscovery.addressesOnNetwork() },
                        configuration: @Sendable () -> URLSessionConfiguration = { .ephemeral }) async throws -> Transfer {
        if let address = preferredAddress, address != peer.host, LocalDiscovery.isLocalCandidate(address) {
            var candidate = peer
            candidate.host = address
            let preferred = try Transfer(candidate, configuration: configuration(), discover: discover)
            do {
                try await preferred.probe()
                return preferred
            } catch let error as TransferResponse where error.canReconnect {
                try Task.checkCancellation()
            }
        }
        let direct = try Transfer(peer, configuration: configuration(), discover: discover)
        try await direct.probeOrRediscover()
        return direct
    }

    private func probeOrRediscover() async throws {
        let previous = peer
        do {
            try await probe()
        } catch let error as TransferResponse where error.canReconnect {
            try Task.checkCancellation()
            let discovered = await discover()
            try Task.checkCancellation()
            // Bound the work even when many local endpoints respond.
            var seen: Set<String> = [previous.host]
            let candidates = discovered.filter { LocalDiscovery.isLocalCandidate($0) && seen.insert($0).inserted }
                .prefix(LocalDiscovery.maxCandidates)
            let config = session.configuration
            let next = await withTaskGroup(of: String?.self) { group -> String? in
                for host in candidates {
                    group.addTask {
                        var candidate = previous
                        candidate.host = host
                        guard let client = try? Transfer(candidate, configuration: config) else { return nil }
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
            guard let next else { throw error }
            endpoint.withLock { current in
                if current.host == previous.host { current.host = next }
            }
        }
    }

    private func reconnect(_ onReconnect: @MainActor () -> Void) async throws {
        try Task.checkCancellation()
        await onReconnect()
        // A second attempt gives a briefly unavailable Wi-Fi link time to
        // return. Authentication and permission errors end recovery immediately.
        try await Task.sleep(for: .milliseconds(500))
        do {
            try await probeOrRediscover()
        } catch let error as TransferResponse where error.canReconnect {
            try await Task.sleep(for: .seconds(2))
            try await probeOrRediscover()
        }
    }

    private func replayAfterInterruption(onReconnect: @MainActor () -> Void,
                                         _ request: () async throws -> Data) async throws -> Data {
        do {
            return try await request()
        } catch let error as TransferResponse where error.canReconnect {
            try await reconnect(onReconnect)
            return try await request()
        }
    }

    private func probe() async throws {
        do { _ = try await call("/health", timeout: 3) }
        catch TransferResponse.unsupportedProbe {
            // Older Windows releases authenticate the original queue endpoint.
            _ = try await call("/queue", timeout: 3)
        }
    }

    static func pair(_ json: String) async throws -> Transfer {
        let invite = try JSONDecoder().decode(Invite.self, from: Data(json.utf8))
        if let pending = try? Peer.pendingPairing(), pending.pin == invite.pin {
            // The previous request may have succeeded before Relay could save it.
            // The new QR supplies the current address of the same certificate.
            var candidate = pending
            candidate.host = invite.host
            if let client = try? await confirmPairing(candidate) { return client }
        }
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { $0.map { String(format:"%02X",$0) }.joined() }
        let peer = Peer(host: invite.host, pin: invite.pin, key: key)
        let client = try Transfer(peer)
        let pending = try Peer.pendingPairingURL()
        try JSONEncoder().encode(peer).write(to: pending, options: [.atomic, .completeFileProtection])
        _ = try await client.call("/pair", "POST", headers: ["X-Key":key,"X-Ticket":invite.ticket])
        try peer.save()
        try? FileManager.default.removeItem(at: pending)
        return client
    }

    private static func confirmPairing(_ peer: Peer) async throws -> Transfer {
        let client = try Transfer(peer)
        try await client.probe()
        try finishPairing(peer)
        return client
    }

    private static func finishPairing(_ peer: Peer) throws {
        try peer.save()
        if let pending = try? Peer.pendingPairingURL() {
            try? FileManager.default.removeItem(at: pending)
        }
    }

    static func recoverPairing() async throws -> Transfer {
        let client = try await connect(Peer.pendingPairing())
        try finishPairing(client.peer)
        return client
    }

    func call(_ path: String, _ method: String = "GET", headers: [String:String] = [:],
              query: [URLQueryItem] = [], body: Data? = nil, contentRange: String? = nil, timeout: TimeInterval? = nil) async throws -> Data {
        try Task.checkCancellation()
        let peer = self.peer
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
        if status == 503 && method == "GET" && path.hasPrefix("/queue/") &&
            String(decoding: data, as: UTF8.self) == "delivery-unavailable" { throw TransferResponse.deliveryUnavailable }
        if status == 403 {
            switch String(decoding: data, as: UTF8.self) {
            case "send-disabled": throw TransferPermission.sendingDisabled
            case "receive-disabled": throw TransferPermission.receivingDisabled
            default: throw Failure("The PC rejected this network. Connect to the same home network.")
            }
        }
        if status == 422 { throw Failure("The file changed or could not be verified. Choose it again to send a fresh copy.") }
        if status == 507 && path.hasPrefix("/upload/") {
            throw Failure("The PC ran out of storage space. Free some space on Windows, then select the same file again to resume.")
        }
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

    func send(_ file: URL, onReconnect: @MainActor () -> Void = {},
              onPreparationProgress: (@MainActor (TransferProgress) -> Void)? = nil,
              progress: @MainActor (TransferProgress) -> Void) async throws {
        try Task.checkCancellation()
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        let size = Int64(try handle.seekToEnd())
        let original = file.lastPathComponent
        let name = windowsUploadName(original)
        // Include the entire content so a changed file never resumes an unrelated upload.
        try handle.seek(toOffset: 0)
        var hash = SHA256()
        hash.update(data: Data(name.utf8))
        hash.update(data: Data([0]))
        let started = DispatchTime.now().uptimeNanoseconds
        var lastReport = started
        var prepared: Int64 = 0
        await onPreparationProgress?(TransferProgress(name: name, completed: 0, total: size, bytesPerSecond: 0))
        try Task.checkCancellation()
        while let bytes = try handle.read(upToCount: Int(chunk)), !bytes.isEmpty {
            try Task.checkCancellation()
            prepared += Int64(bytes.count)
            guard prepared <= size else { throw Failure("The file grew while Relay was checking it. Choose it again to send the updated file.") }
            hash.update(data: bytes)
            if let report = onPreparationProgress {
                let now = DispatchTime.now().uptimeNanoseconds
                if prepared == size || now - lastReport >= 200_000_000 {
                    lastReport = now
                    let elapsed = Double(now - started) / 1_000_000_000
                    await report(TransferProgress(name: name, completed: prepared, total: size,
                                                  bytesPerSecond: Double(prepared) / max(0.001, elapsed)))
                    try Task.checkCancellation()
                }
            }
        }
        guard prepared == size else { throw Failure("The file shrank while Relay was checking it. Choose it again to send the updated file.") }
        let digest = hash.finalize().map { String(format:"%02x",$0) }.joined()
        // Two source names can map to the same Windows name. Keep their retries separate.
        let key = "upload." + String(peer.key.prefix(8)) + digest + (name == original ? "" : "." + original)
        let defaults = UserDefaults.standard
        let id = defaults.string(forKey: String(key)) ?? UUID().uuidString
        defaults.set(id, forKey: String(key))
        let path = "/upload/"+id
        func resumePosition(replayable: Bool = true) async throws -> Int64? {
            let response = replayable
                ? try await replayAfterInterruption(onReconnect: onReconnect) { try await call(path) }
                : try await call(path)
            let state = String(decoding: response, as: UTF8.self)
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
                // Ask for the committed offset before attempting any further write.
                recovered = true
                switch error {
                case .offsetChanged:
                    offset = try await resumePosition()
                case _ where error.canReconnect:
                    try await reconnect(onReconnect)
                    offset = try await resumePosition(replayable: false)
                default: throw error
                }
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

    func collect(onReconnect: @MainActor () -> Void = {}, onSaved: @MainActor (URL) -> Void = { _ in },
                 onIssue: @MainActor (DeliveryIssue) -> Void = { _ in },
                 progress: @MainActor (TransferProgress) -> Void) async throws -> Int {
        let fm = FileManager.default
        let docs = try fm.url(for:.documentDirectory, in:.userDomainMask, appropriateFor:nil, create:true)
        let staging = try fm.url(for:.applicationSupportDirectory, in:.userDomainMask, appropriateFor:nil, create:true)
        return try await collect(into: docs, staging: staging, onReconnect: onReconnect, onSaved: onSaved,
                                 onIssue: onIssue, progress: progress)
    }

    func collect(into docs: URL, staging: URL, onReconnect: @MainActor () -> Void = {},
                 onSaved: @MainActor (URL) -> Void = { _ in },
                 onIssue: @MainActor (DeliveryIssue) -> Void = { _ in },
                 progress: @MainActor (TransferProgress) -> Void) async throws -> Int {
        let data = try await replayAfterInterruption(onReconnect: onReconnect) {
            try await call("/queue", query: [URLQueryItem(name: "includeUnavailable", value: "1")])
        }
        let decoder = JSONDecoder()
        let manifest: DeliveryManifest
        if let files = try? decoder.decode([Item].self, from: data) {
            manifest = DeliveryManifest(files: files, unavailable: [])
        } else {
            manifest = try decoder.decode(DeliveryManifest.self, from: data)
        }
        var pending = Set<UUID>()
        for item in manifest.files {
            guard let id = UUID(uuidString: item.id), !item.name.contains("/"), !item.name.contains("\0"),
                  !["", ".", ".."].contains(item.name), item.size >= 0 else { throw Failure("Invalid file metadata.") }
            pending.insert(id)
        }
        try Task.checkCancellation()
        let unavailable = manifest.unavailable.subtracting(pending)
        pending.formUnion(unavailable)
        if docs.standardizedFileURL != staging.standardizedFileURL {
            discardStaleDownloads(in: staging, pending: pending)
        }
        if !unavailable.isEmpty { await onIssue(.unavailable(unavailable.count)) }
        let fm = FileManager.default
        var collected = 0
        var unverified: [String] = []
        deliveries: for item in manifest.files {
            try Task.checkCancellation()
            let path = "/queue/"+item.id
            let partial = staging.appendingPathComponent(item.id)
            let receipt = "received."+item.id
            // Write the commit marker before moving the completed partial into
            // Documents. If Relay quits between the move and the acknowledgement,
            // an absent partial and a present marker mean the move already ran.
            let marker = staging.appendingPathComponent(item.id + ".commit")
            let moved = fm.fileExists(atPath: marker.path) && !fm.fileExists(atPath: partial.path)
            if !moved && !UserDefaults.standard.bool(forKey:receipt) {
                if !fm.fileExists(atPath: partial.path) {
                    try Data().write(to: partial, options: .withoutOverwriting)
                }
                let out = try FileHandle(forWritingTo: partial)
                defer { try? out.close() }
                var offset = Int64(try out.seekToEnd())
                if offset > item.size {
                    try out.truncate(atOffset: 0)
                    try out.seek(toOffset: 0)
                    offset = 0
                }
                while offset < item.size {
                    try Task.checkCancellation()
                    let started = DispatchTime.now().uptimeNanoseconds
                    let end = offset + min(chunk, item.size - offset) - 1
                    let data: Data
                    do {
                        data = try await replayAfterInterruption(onReconnect: onReconnect) {
                            try await call(path, headers: ["Range":"bytes=\(offset)-\(end)"],
                                           contentRange: "bytes \(offset)-\(end)/\(item.size)")
                        }
                    } catch TransferResponse.deliveryRemoved {
                        try out.close()
                        try? fm.removeItem(at: marker)
                        try fm.removeItem(at: partial)
                        continue deliveries
                    } catch TransferResponse.deliveryUnavailable {
                        await onIssue(.unavailable(1))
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
                    unverified.append(item.id)
                    await onIssue(.verificationFailed(item.name))
                    continue deliveries
                }
                try Data().write(to: marker, options: .atomic)
                let file = try moveDownload(partial, named: item.name, into: docs)
                await onSaved(file)
            }
            // Acknowledgement is idempotent for this delivery. Its receipt
            // stays in place until the PC confirms the delete.
            _ = try await replayAfterInterruption(onReconnect: onReconnect) { try await call(path,"DELETE") }
            try? fm.removeItem(at: marker)
            UserDefaults.standard.removeObject(forKey:receipt)
            collected += 1
        }
        if !unverified.isEmpty {
            // A report is advisory. Older Windows builds may not accept it.
            let report = try JSONEncoder().encode(unverified)
            _ = try? await call("/queue/verification-failed", "POST", headers: ["Content-Type": "application/json"],
                                body: report, timeout: 2)
        }
        return collected
    }

    private func moveDownload(_ partial: URL, named name: String, into docs: URL) throws -> URL {
        let probedLimit = docs.withUnsafeFileSystemRepresentation { path in
            path.map { pathconf($0, _PC_NAME_MAX) } ?? -1
        }
        let maximumBytes = probedLimit > 0 ? probedLimit : 255
        let component = name as NSString
        let ext = component.pathExtension.isEmpty ? "" : "." + component.pathExtension
        let fm = FileManager.default
        var number = 1
        while true {
            try Task.checkCancellation()
            let suffix = number == 1 ? "" : " (\(number))"
            let filename: String
            if number == 1 && name.utf8.count <= maximumBytes {
                filename = name
            } else {
                let keepExtension = ext.utf8.count + suffix.utf8.count < maximumBytes
                let ending = suffix + (keepExtension ? ext : "")
                let stem = keepExtension ? component.deletingPathExtension : name
                var remaining = maximumBytes - ending.utf8.count
                let prefix = stem.prefix { character in
                    remaining -= String(character).utf8.count
                    return remaining >= 0
                }
                filename = (prefix.isEmpty || prefix == "." || prefix == ".." ? "_" : String(prefix)) + ending
            }
            let destination = docs.appendingPathComponent(filename)
            do {
                try fm.moveItem(at: partial, to: destination)
                return destination
            } catch let error as CocoaError where error.code == .fileWriteFileExists {
                // Files can add a name to Documents while Relay is open.
                number += 1
            }
        }
    }

    private func discardStaleDownloads(in staging: URL, pending: Set<UUID>) {
        let fm = FileManager.default
        let keys: Set<URLResourceKey> = [.isRegularFileKey, .isSymbolicLinkKey]
        guard let files = try? fm.contentsOfDirectory(at: staging, includingPropertiesForKeys: Array(keys)) else { return }
        for file in files {
            // Only Relay's UUID-named partials and commit markers belong to deliveries.
            let name = file.pathExtension == "commit" ? file.deletingPathExtension().lastPathComponent : file.lastPathComponent
            guard let id = UUID(uuidString: name), !pending.contains(id),
                  let values = try? file.resourceValues(forKeys: keys),
                  values.isRegularFile == true, values.isSymbolicLink == false else { continue }
            try? fm.removeItem(at: file)
        }
    }
}
