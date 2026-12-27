import Foundation
import CryptoKit
import Security
import Darwin
import UniformTypeIdentifiers

struct Failure: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

enum RelayFilename {
    private static let windowsIllegal = CharacterSet(charactersIn: "<>:\"/\\|?*")
    private static let reservedDosNames: Set<String> = [
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ]

    static func hasDangerousCharacters(_ value: String) -> Bool {
        for scalar in value.unicodeScalars {
            let v = scalar.value
            if v < 0x20 || v == 0x7F { return true }
            if (0x202A...0x202E).contains(v) || (0x2066...0x2069).contains(v) || v == 0x200E || v == 0x200F || v == 0x061C {
                return true
            }
        }
        return false
    }

    static func sanitizeForWindows(_ raw: String, fallback: String = "File") -> String {
        var cleanedScalars: [UnicodeScalar] = []
        cleanedScalars.reserveCapacity(raw.unicodeScalars.count)
        for scalar in raw.unicodeScalars {
            let v = scalar.value
            if v < 0x20 || v == 0x7F { continue }
            if (0x202A...0x202E).contains(v) || (0x2066...0x2069).contains(v) || v == 0x200E || v == 0x200F || v == 0x061C {
                continue
            }
            if windowsIllegal.contains(scalar) {
                cleanedScalars.append("_")
            } else {
                cleanedScalars.append(scalar)
            }
        }
        var result = String(String.UnicodeScalarView(cleanedScalars))
            .trimmingCharacters(in: CharacterSet(charactersIn: " ."))
        if result.isEmpty || result == "." || result == ".." {
            result = fallback
        }
        let stem = (result as NSString).deletingPathExtension.uppercased()
        if reservedDosNames.contains(stem) {
            result = "_" + result
        }
        if result.count > 160 {
            let ext = (result as NSString).pathExtension
            let suffix = ext.isEmpty || ext.count > 16 ? "" : "." + ext
            let keep = max(1, 160 - suffix.count)
            result = String(result.prefix(keep)).trimmingCharacters(in: CharacterSet(charactersIn: " .")) + suffix
        }
        return result
    }

    static func isSafeIncomingName(_ name: String) -> Bool {
        guard !name.isEmpty, name.count <= 200,
              !name.contains("/"), !name.contains("\\"),
              !name.hasPrefix("."), !["", ".", ".."].contains(name),
              !hasDangerousCharacters(name) else { return false }
        return true
    }

    static func extractLink(from text: String) -> URL? {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed.count <= 2048,
              trimmed.rangeOfCharacter(from: .whitespacesAndNewlines) == nil,
              let parsed = URL(string: trimmed),
              let scheme = parsed.scheme?.lowercased(),
              (scheme == "http" || scheme == "https"),
              parsed.host != nil else { return nil }
        return parsed
    }

    static func excludeFromBackup(_ url: URL) {
        var mutable = url
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? mutable.setResourceValues(values)
    }
}

struct Invite: Decodable { let host, pin, ticket: String }

struct Peer: Codable {
    var host: String
    let pin, key: String

    private static let keychainService = "dev.relaydrop.peer"
    private static let keychainAccount = "default"

    static var localOnly: Bool {
        Bundle.main.object(forInfoDictionaryKey: "RelayLocalOnly") as? Bool == true
    }

    private static let cachedStorageURL: Result<URL, Error> = {
        do {
            if localOnly {
                let root = try FileManager.default.url(for: .applicationSupportDirectory, in: .userDomainMask,
                                                       appropriateFor: nil, create: true)
                RelayFilename.excludeFromBackup(root)
                return .success(root.appendingPathComponent("peer.json"))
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
                    return .success(url.appendingPathComponent("peer.json"))
                }
            }
            return .failure(Failure("No shared App Group. Reinstall via SideStore with extensions enabled."))
        } catch {
            return .failure(error)
        }
    }()

    static func storage() throws -> URL {
        try cachedStorageURL.get()
    }

    private static func loadFromKeychain() -> Peer? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: keychainAccount,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne
        ]
        var result: AnyObject?
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess,
              let data = result as? Data,
              let peer = try? JSONDecoder().decode(Peer.self, from: data) else { return nil }
        return peer
    }

    private static func saveToKeychain(_ peer: Peer) -> Bool {
        guard let data = try? JSONEncoder().encode(peer) else { return false }
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: keychainAccount
        ]
        SecItemDelete(query as CFDictionary)
        var add = query
        add[kSecValueData as String] = data
        add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        return SecItemAdd(add as CFDictionary, nil) == errSecSuccess
    }

    private static func deleteFromKeychain() {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: keychainAccount
        ]
        SecItemDelete(query as CFDictionary)
    }

    static func load() throws -> Self {
        if localOnly, let kc = loadFromKeychain() {
            return kc
        }
        let url = try storage()
        guard FileManager.default.fileExists(atPath: url.path) else { throw Failure("Pair in Relay first.") }
        let peer = try JSONDecoder().decode(Self.self, from: Data(contentsOf: url))
        if localOnly && saveToKeychain(peer) {
            try? FileManager.default.removeItem(at: url)
        }
        return peer
    }

    func save() throws {
        if Self.localOnly, Self.saveToKeychain(self) {
            if let url = try? Self.storage() {
                try? FileManager.default.removeItem(at: url)
            }
            return
        }
        let url = try Self.storage()
        try JSONEncoder().encode(self).write(to: url, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
        RelayFilename.excludeFromBackup(url)
    }

    static func remove() throws {
        deleteFromKeychain()
        if let url = try? storage(), FileManager.default.fileExists(atPath: url.path) {
            try FileManager.default.removeItem(at: url)
        }
    }
}

final class Pin: NSObject, URLSessionDelegate, URLSessionTaskDelegate {
    let expected: String
    init(_ value: String) { expected = value.trimmingCharacters(in: .whitespacesAndNewlines).uppercased() }
    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        if expected.count == 64,
           challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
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

struct Item: Decodable {
    let id, name, kind: String
    let size: Int64
    let sha256: String?
}

struct ReceivedMessage: Identifiable, Codable, Hashable {
    let id: String
    let text: String
    let receivedAt: Date
    var savedFileName: String?
}

struct CollectResult {
    let files: [URL]
    let messages: [ReceivedMessage]
}

final class Transfer {
    static let maxInlineTextBytes: Int64 = 8192
    let peer: Peer
    let session: URLSession
    let chunk: Int64 = 4 * 1024 * 1024

    init(_ peer: Peer) throws {
        var address = in_addr()
        guard inet_pton(AF_INET, peer.host, &address) == 1 else { throw Failure("Invalid PC address.") }
        self.peer = peer
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 20
        config.timeoutIntervalForResource = 300
        config.urlCache = nil
        session = URLSession(configuration: config, delegate: Pin(peer.pin), delegateQueue: nil)
    }
    deinit { session.invalidateAndCancel() }

    static func pair(_ json: String, deviceName: String = "iPhone") async throws {
        let trimmed = json.trimmingCharacters(in: .whitespacesAndNewlines)
        let invite = try JSONDecoder().decode(Invite.self, from: Data(trimmed.utf8))
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { $0.map { String(format: "%02X", $0) }.joined() }
        let peer = Peer(host: invite.host, pin: invite.pin.uppercased(), key: key)
        if !Peer.localOnly { _ = try Peer.storage() }
        let client = try Transfer(peer)
        let safeDevice = RelayFilename.sanitizeForWindows(deviceName, fallback: "iPhone")
        _ = try await client.call("/pair", "POST", headers: [
            "X-Key": key,
            "X-Ticket": invite.ticket,
            "X-Device-Name": safeDevice
        ])
        try peer.save()
    }

    // Loads paired peer and automatically rediscovers its IPv4 via Bonjour if the saved address times out.
    static func connectWithDiscovery() async throws -> Transfer {
        var peer = try Peer.load()
        let initial = try Transfer(peer)
        do {
            try await initial.ping()
            return initial
        } catch let error as Failure where error.message.contains("Couldn’t reach") {
            if let discovered = await BonjourDiscovery.findHost(matchingPin: peer.pin), discovered != peer.host {
                peer.host = discovered
                let updated = try Transfer(peer)
                try await updated.ping()
                try? peer.save()
                return updated
            }
            throw error
        }
    }

    private func isRetryable(_ error: URLError) -> Bool {
        switch error.code {
        case .timedOut, .networkConnectionLost, .cannotConnectToHost: return true
        default: return false
        }
    }

    func call(_ path: String, _ method: String = "GET", headers: [String: String] = [:],
              query: [URLQueryItem] = [], body: Data? = nil, maxRetries: Int = 2) async throws -> Data {
        var parts = URLComponents()
        parts.scheme = "https"; parts.host = peer.host; parts.port = 48731; parts.path = path
        if !query.isEmpty { parts.queryItems = query }
        guard let url = parts.url else { throw Failure("Invalid request.") }
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpBody = body
        if path != "/pair" { request.setValue("Bearer " + peer.key, forHTTPHeaderField: "Authorization") }
        for (k, v) in headers { request.setValue(v, forHTTPHeaderField: k) }
        if path == "/pair" { request.timeoutInterval = 10 }

        var attempt = 0
        while true {
            try Task.checkCancellation()
            do {
                let (data, response) = try await session.data(for: request)
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                if status == 403 { throw Failure("The PC rejected this network. Connect to the same home network.") }
                if status == 429 { throw Failure("Too many pairing attempts. Wait a minute and generate a new QR code.") }
                if status == 422 { throw Failure("File checksum verification failed. Please try sending again.") }
                if status == 507 { throw Failure("Not enough free disk space on your PC.") }
                guard (200...299).contains(status) else {
                    throw Failure(status == 401 ? "Pairing expired or revoked. Open Pair iPhone on the PC." : "PC returned HTTP \(status).")
                }
                return data
            } catch let error as URLError {
                if attempt < maxRetries && path != "/pair" && isRetryable(error) {
                    attempt += 1
                    try await Task.sleep(nanoseconds: UInt64(attempt) * 600_000_000)
                    continue
                }
                let app = Peer.localOnly ? "LiveContainer" : "Relay"
                switch error.code {
                case .timedOut, .cannotConnectToHost, .notConnectedToInternet, .networkConnectionLost:
                    throw Failure("Couldn’t reach \(peer.host):48731 (\(error.errorCode)). Check Local Network access for \(app), Wi-Fi, the PC address and Windows Firewall.")
                case .cancelled:
                    if Task.isCancelled { throw CancellationError() }
                    throw Failure("Transfer was cancelled.")
                case .serverCertificateUntrusted, .secureConnectionFailed, .userCancelledAuthentication:
                    throw Failure("Couldn’t verify the PC at \(peer.host). Check its address and scan a fresh QR code.")
                default: throw error
                }
            }
        }
    }

    func ping() async throws {
        _ = try await call("/health", maxRetries: 0)
    }

    // Listens to Server-Sent Events (/events) while app is foregrounded for instant PC -> iPhone pickup.
    func watchEvents(onQueueEvent: @escaping () -> Void) async {
        var parts = URLComponents()
        parts.scheme = "https"; parts.host = peer.host; parts.port = 48731; parts.path = "/events"
        guard let url = parts.url else { return }
        var request = URLRequest(url: url)
        request.setValue("Bearer " + peer.key, forHTTPHeaderField: "Authorization")
        request.timeoutInterval = 3600
        do {
            let (bytes, response) = try await session.bytes(for: request)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { return }
            for try await line in bytes.lines {
                if Task.isCancelled { break }
                if line == "event: queue" {
                    onQueueEvent()
                }
            }
        } catch {
            // Silent disconnect; caller handles reconnect when returning to foreground.
        }
    }

    // Fast sampled fingerprint for resume ID (avoids reading multi-GB videos twice).
    private func fastFingerprint(handle: FileHandle, name: String, size: Int64, mtime: TimeInterval) throws -> String {
        var hash = SHA256()
        hash.update(data: Data(name.utf8))
        hash.update(data: Data([0]))
        var s = size; hash.update(data: Data(bytes: &s, count: MemoryLayout<Int64>.size))
        var m = Int64(mtime); hash.update(data: Data(bytes: &m, count: MemoryLayout<Int64>.size))
        let sampleSize = 64 * 1024
        let offsets: [UInt64] = size <= Int64(sampleSize * 3)
            ? [0]
            : [0, UInt64(size / 2), UInt64(max(0, size - Int64(sampleSize)))]
        for off in offsets {
            try autoreleasepool {
                try handle.seek(toOffset: off)
                if let sample = try handle.read(upToCount: size <= Int64(sampleSize * 3) ? Int(size) : sampleSize) {
                    hash.update(data: sample)
                }
            }
        }
        return "upload." + String(peer.key.prefix(8)) + "." + hash.finalize().map { String(format: "%02x", $0) }.joined()
    }

    func send(_ file: URL, kind: String = "file", progress: @escaping (String, Double?) -> Void) async throws {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        let size = Int64(try handle.seekToEnd())
        let mtime = (try? file.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate?.timeIntervalSince1970) ?? 0
        let name = RelayFilename.sanitizeForWindows(file.lastPathComponent, fallback: kind == "text" ? "Message.txt" : "File")
        progress("Preparing \(name)…", nil)

        let key = try fastFingerprint(handle: handle, name: name, size: size, mtime: mtime)
        let defaults = UserDefaults.standard
        let id = defaults.string(forKey: key) ?? UUID().uuidString
        defaults.set(id, forKey: key)
        let path = "/upload/" + id
        let state = String(decoding: try await call(path), as: UTF8.self)
        if state != "done" {
            guard var offset = Int64(state), offset >= 0, offset <= size else { throw Failure("Invalid resume position.") }
            var fullHash = SHA256()
            if offset > 0 {
                // Hash already-uploaded prefix once in small autoreleased chunks so final X-SHA256 covers the whole file.
                try handle.seek(toOffset: 0)
                var hashed: Int64 = 0
                while hashed < offset {
                    try Task.checkCancellation()
                    let toRead = Int(min(chunk, offset - hashed))
                    let slice: Data = try autoreleasepool {
                        try handle.read(upToCount: toRead) ?? Data()
                    }
                    if slice.isEmpty { throw Failure("The file changed while resuming.") }
                    fullHash.update(data: slice)
                    hashed += Int64(slice.count)
                }
            }
            try handle.seek(toOffset: UInt64(offset))
            let startTime = Date()
            let initialOffset = offset
            repeat {
                try Task.checkCancellation()
                let data: Data = try autoreleasepool {
                    try handle.read(upToCount: Int(min(chunk, size - offset))) ?? Data()
                }
                if data.isEmpty && offset < size { throw Failure("The file changed while sending.") }
                fullHash.update(data: data)
                let nextOffset = offset + Int64(data.count)
                var headers: [String: String] = [:]
                if nextOffset == size {
                    headers["X-SHA256"] = fullHash.finalize().map { String(format: "%02X", $0) }.joined()
                }
                _ = try await call(path, "PUT", headers: headers, query: [
                    URLQueryItem(name: "size", value: String(size)),
                    URLQueryItem(name: "offset", value: String(offset)),
                    URLQueryItem(name: "name", value: name),
                    URLQueryItem(name: "kind", value: kind)
                ], body: data)
                offset = nextOffset
                let fraction = Double(offset) / Double(max(size, 1))
                let elapsed = max(Date().timeIntervalSince(startTime), 0.05)
                let speed = Double(offset - initialOffset) / elapsed
                let speedLabel = speed > 1024 ? " · \(ByteCountFormatter.string(fromByteCount: Int64(speed), countStyle: .file))/s" : ""
                progress("\(name) · \(Int(fraction * 100))%\(speedLabel)", fraction)
            } while offset < size
        }
        defaults.removeObject(forKey: key)
    }

    func collect(progress: @escaping (String, Double?) -> Void) async throws -> CollectResult {
        let items = try JSONDecoder().decode([Item].self, from: await call("/queue"))
        let fm = FileManager.default
        let docs = try fm.url(for: .documentDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
        let staging = try fm.url(for: .applicationSupportDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
        RelayFilename.excludeFromBackup(staging)
        var savedFiles: [URL] = []
        var receivedMessages: [ReceivedMessage] = []
        for item in items {
            try Task.checkCancellation()
            guard UUID(uuidString: item.id) != nil, RelayFilename.isSafeIncomingName(item.name), item.size >= 0 else {
                throw Failure("Invalid file metadata.")
            }
            let path = "/queue/" + item.id
            let partial = staging.appendingPathComponent(item.id)
            let receipt = "received." + item.id
            if !UserDefaults.standard.bool(forKey: receipt) {
                if !fm.fileExists(atPath: partial.path) {
                    fm.createFile(atPath: partial.path, contents: nil)
                }
                var currentOffset: Int64 = 0
                if let attrs = try? fm.attributesOfItem(atPath: partial.path), let fileSize = attrs[.size] as? Int64 {
                    if fileSize > item.size {
                        // Recover from corrupt oversized partial instead of wedging the entire queue.
                        try? fm.removeItem(at: partial)
                        fm.createFile(atPath: partial.path, contents: nil)
                        currentOffset = 0
                    } else {
                        currentOffset = fileSize
                    }
                }
                let out = try FileHandle(forWritingTo: partial)
                defer { try? out.close() }
                try out.seek(toOffset: UInt64(currentOffset))
                var offset = currentOffset
                let startTime = Date()
                let initialOffset = offset
                while offset < item.size {
                    try Task.checkCancellation()
                    let end = min(offset + chunk, item.size) - 1
                    let data = try await call(path, headers: ["Range": "bytes=\(offset)-\(end)"])
                    guard data.count == end - offset + 1 else { throw Failure("Incomplete download.") }
                    try autoreleasepool {
                        try out.write(contentsOf: data)
                    }
                    offset += Int64(data.count)
                    let fraction = Double(offset) / Double(max(item.size, 1))
                    let elapsed = max(Date().timeIntervalSince(startTime), 0.05)
                    let speed = Double(offset - initialOffset) / elapsed
                    let speedLabel = speed > 1024 ? " · \(ByteCountFormatter.string(fromByteCount: Int64(speed), countStyle: .file))/s" : ""
                    progress("\(item.name) · \(Int(fraction * 100))%\(speedLabel)", fraction)
                }
                try out.synchronize()

                if let expectedSha = item.sha256?.uppercased(), expectedSha.count == 64 {
                    let actualSha = try computeSha256(of: partial)
                    if actualSha != expectedSha {
                        try? fm.removeItem(at: partial)
                        throw Failure("Downloaded file \(item.name) failed checksum verification. Try again.")
                    }
                }

                if item.kind == "text" && item.size <= Self.maxInlineTextBytes,
                   let text = try? String(contentsOf: partial, encoding: .utf8) {
                    try? fm.removeItem(at: partial)
                    receivedMessages.append(ReceivedMessage(id: item.id, text: text, receivedAt: Date(), savedFileName: nil))
                } else {
                    var dest = docs.appendingPathComponent(item.name)
                    if fm.fileExists(atPath: dest.path) {
                        dest = docs.appendingPathComponent(String(item.id.prefix(8)) + "-" + item.name)
                    }
                    try fm.moveItem(at: partial, to: dest)
                    savedFiles.append(dest)
                }
                UserDefaults.standard.set(true, forKey: receipt)
            }
            _ = try await call(path, "DELETE")
            UserDefaults.standard.removeObject(forKey: receipt)
        }
        return CollectResult(files: savedFiles, messages: receivedMessages)
    }

    private func computeSha256(of file: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        var hasher = SHA256()
        while true {
            let bytes: Data? = try autoreleasepool {
                try handle.read(upToCount: Int(chunk))
            }
            guard let bytes, !bytes.isEmpty else { break }
            hasher.update(data: bytes)
        }
        return hasher.finalize().map { String(format: "%02X", $0) }.joined()
    }
}
