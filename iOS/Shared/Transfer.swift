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

struct Invite: Decodable { let host, pin, ticket: String }
struct Peer: Codable {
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

struct Item: Decodable { let id, name, kind: String; let size: Int64 }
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
        config.urlCache = nil
        session = URLSession(configuration: config, delegate: Pin(peer.pin), delegateQueue: nil)
    }
    deinit { session.invalidateAndCancel() }

    static func pair(_ json: String) async throws {
        let invite = try JSONDecoder().decode(Invite.self, from: Data(json.utf8))
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { $0.map { String(format:"%02X",$0) }.joined() }
        let peer = Peer(host: invite.host, pin: invite.pin, key: key)
        _ = try Peer.storage()
        let client = try Transfer(peer)
        _ = try await client.call("/pair", "POST", headers: ["X-Key":key,"X-Ticket":invite.ticket])
        try peer.save()
    }

    func call(_ path: String, _ method: String = "GET", headers: [String:String] = [:],
              query: [URLQueryItem] = [], body: Data? = nil) async throws -> Data {
        var parts = URLComponents()
        parts.scheme = "https"; parts.host = peer.host; parts.port = 48731; parts.path = path
        if !query.isEmpty { parts.queryItems = query }
        guard let url = parts.url else { throw Failure("Invalid request.") }
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpBody = body
        if path != "/pair" { request.setValue("Bearer "+peer.key, forHTTPHeaderField:"Authorization") }
        for (k,v) in headers { request.setValue(v, forHTTPHeaderField:k) }
        if path == "/pair" { request.timeoutInterval = 10 }
        let data: Data
        let response: URLResponse
        do {
            (data, response) = try await session.data(for: request)
        } catch let error as URLError {
            let app = Peer.localOnly ? "LiveContainer" : "Relay"
            switch error.code {
            case .timedOut, .cannotConnectToHost, .notConnectedToInternet, .networkConnectionLost:
                throw Failure("Couldn’t reach \(peer.host):48731 (\(error.errorCode)). Check Local Network access for \(app), Wi-Fi, the PC address and Windows Firewall.")
            case .cancelled, .serverCertificateUntrusted, .secureConnectionFailed, .userCancelledAuthentication:
                throw Failure("Couldn’t verify the PC at \(peer.host). Check its address and scan a fresh QR code.")
            default: throw error
            }
        }
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 403 { throw Failure("The PC rejected this network. Connect to the same home network.") }
        guard (200...299).contains(status) else {
            throw Failure(status == 401 ? "Pairing expired or revoked. Open Pair iPhone on the PC." : "PC returned HTTP \(status).")
        }
        return data
    }

    func ping() async throws {
        _ = try await call("/health")
    }

    func send(_ file: URL, kind: String = "file", progress: @escaping (String, Double?) -> Void) async throws {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        let size = Int64(try handle.seekToEnd())
        let name = file.lastPathComponent
        progress("Preparing \(name)…", nil)
        // Include the entire content so a changed file never resumes an unrelated upload.
        try handle.seek(toOffset: 0)
        var hash = SHA256()
        hash.update(data: Data(name.utf8))
        hash.update(data: Data([0]))
        while let bytes = try handle.read(upToCount: Int(chunk)), !bytes.isEmpty {
            hash.update(data: bytes)
        }
        let key = "upload." + String(peer.key.prefix(8)) + hash.finalize().map { String(format:"%02x",$0) }.joined()
        let defaults = UserDefaults.standard
        let id = defaults.string(forKey: String(key)) ?? UUID().uuidString
        defaults.set(id, forKey: String(key))
        let path = "/upload/"+id
        let state = String(decoding: try await call(path), as: UTF8.self)
        if state != "done" {
            guard var offset = Int64(state), offset >= 0, offset <= size else { throw Failure("Invalid resume position.") }
            try handle.seek(toOffset: UInt64(offset))
            repeat {
                let data = try handle.read(upToCount: Int(min(chunk,size-offset))) ?? Data()
                if data.isEmpty && offset < size { throw Failure("The file changed while sending.") }
                _ = try await call(path,"PUT",query:[
                    URLQueryItem(name:"size",value:String(size)), URLQueryItem(name:"offset",value:String(offset)),
                    URLQueryItem(name:"name",value:name), URLQueryItem(name:"kind",value:kind)],body:data)
                offset += Int64(data.count)
                let fraction = Double(offset) / Double(max(size, 1))
                progress("\(name) · \(Int(fraction * 100))%", fraction)
            } while offset < size
        }
        defaults.removeObject(forKey: String(key))
    }

    func collect(progress: @escaping (String, Double?) -> Void) async throws -> CollectResult {
        let items = try JSONDecoder().decode([Item].self, from: await call("/queue"))
        let fm = FileManager.default
        let docs = try fm.url(for:.documentDirectory, in:.userDomainMask, appropriateFor:nil, create:true)
        let staging = try fm.url(for:.applicationSupportDirectory, in:.userDomainMask, appropriateFor:nil, create:true)
        var savedFiles: [URL] = []
        var receivedMessages: [ReceivedMessage] = []
        for item in items {
            guard UUID(uuidString:item.id) != nil, !item.name.contains("/"), !["",".",".."].contains(item.name),
                  item.size >= 0 else { throw Failure("Invalid file metadata.") }
            let path = "/queue/"+item.id
            let partial = staging.appendingPathComponent(item.id)
            let receipt = "received."+item.id
            if !UserDefaults.standard.bool(forKey:receipt) {
                if !fm.fileExists(atPath:partial.path) { fm.createFile(atPath:partial.path,contents:nil) }
                let out = try FileHandle(forWritingTo: partial)
                defer { try? out.close() }
                var offset = Int64(try out.seekToEnd())
                guard offset <= item.size else { throw Failure("Invalid partial download.") }
                while offset < item.size {
                    let end = min(offset+chunk,item.size)-1
                    let data = try await call(path,headers:["Range":"bytes=\(offset)-\(end)"])
                    guard data.count == end-offset+1 else { throw Failure("Incomplete download.") }
                    try out.write(contentsOf:data)
                    offset += Int64(data.count)
                    let fraction = Double(offset) / Double(max(item.size, 1))
                    progress("\(item.name) · \(Int(fraction * 100))%", fraction)
                }
                try out.synchronize()
                if item.kind == "text" && item.size <= Self.maxInlineTextBytes,
                   let text = try? String(contentsOf: partial, encoding: .utf8) {
                    try? fm.removeItem(at: partial)
                    receivedMessages.append(ReceivedMessage(id: item.id, text: text, receivedAt: Date(), savedFileName: nil))
                } else {
                    var dest = docs.appendingPathComponent(item.name)
                    if fm.fileExists(atPath: dest.path) { dest = docs.appendingPathComponent(String(item.id.prefix(8))+"-"+item.name) }
                    try fm.moveItem(at:partial,to:dest)
                    savedFiles.append(dest)
                }
                UserDefaults.standard.set(true,forKey:receipt)
            }
            _ = try await call(path,"DELETE")
            UserDefaults.standard.removeObject(forKey:receipt)
        }
        return CollectResult(files: savedFiles, messages: receivedMessages)
    }
}
