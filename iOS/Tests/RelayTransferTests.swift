import Foundation
import XCTest
import os
import Darwin
@testable import Relay

final class RelayTransferTests: XCTestCase {
    private struct Reply: Sendable {
        let status: Int
        var data = Data()
        var headers: [String: String] = [:]
        var networkError: URLError.Code?
    }

    private final class Stub: URLProtocol {
        private static let handler = OSAllocatedUnfairLock<(@Sendable (URLRequest) -> Reply)?>(initialState: nil)

        static func respond(using response: (@Sendable (URLRequest) -> Reply)?) {
            handler.withLock { $0 = response }
        }
        override class func canInit(with request: URLRequest) -> Bool { true }
        override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
        override func startLoading() {
            guard let client, let url = request.url, let reply = Self.handler.withLock({ $0 })?(request) else {
                client?.urlProtocol(self, didFailWithError: URLError(.badServerResponse))
                return
            }
            if let error = reply.networkError {
                client.urlProtocol(self, didFailWithError: URLError(error))
                return
            }
            guard let response = HTTPURLResponse(url: url, statusCode: reply.status,
                                                 httpVersion: "HTTP/1.1", headerFields: reply.headers) else {
                client.urlProtocol(self, didFailWithError: URLError(.badServerResponse))
                return
            }
            client.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            client.urlProtocol(self, didLoad: reply.data)
            client.urlProtocolDidFinishLoading(self)
        }

        override func stopLoading() {}
    }

    private static func configuration() -> URLSessionConfiguration {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [Stub.self]
        return config
    }

    private func transfer() throws -> Transfer {
        try Transfer(Peer(host: "127.0.0.1", pin: "", key: "test"), configuration: Self.configuration())
    }

    @MainActor
    func testCancellingPreparationDoesNotStartAnUpload() async throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try Data("abc".utf8).write(to: file)
        defer { try? FileManager.default.removeItem(at: file); Stub.respond(using: nil) }
        Stub.respond { _ in
            XCTFail("Cancelling preparation must not contact the PC to start an upload.")
            return Reply(status: 500)
        }
        let client = try transfer()
        let attempt = Task { @MainActor in
            try await client.send(file, onPreparationProgress: { update in
                XCTAssertEqual(update.total, 3)
                if update.completed == update.total { withUnsafeCurrentTask { $0?.cancel() } }
            }) { _ in XCTFail("A cancelled preparation must not report uploaded bytes.") }
        }
        do {
            try await attempt.value
            XCTFail("The send should stop during preparation.")
        } catch is CancellationError { }
    }

    func testWindowsUploadNamesPreserveUsableNamesAndExtensions() {
        XCTAssertEqual(windowsUploadName("Résumé Final 🚀.pdf"), "Résumé Final 🚀.pdf")
        XCTAssertEqual(windowsUploadName("Does it fit?.txt. "), "Does it fit_.txt")
        XCTAssertEqual(windowsUploadName("Quick\nNote.txt"), "Quick_Note.txt")
        XCTAssertEqual(windowsUploadName("aux.txt"), "_aux.txt")
        XCTAssertEqual(windowsUploadName("LPT² .bak.zip"), "_LPT² .bak.zip")
        XCTAssertEqual(windowsUploadName("conifer.txt"), "conifer.txt")
        XCTAssertEqual(windowsUploadName("... "), "File")
        let long = windowsUploadName(String(repeating: "🚀", count: 130) + ".zip")
        XCTAssertEqual(long, String(repeating: "🚀", count: 125) + ".zip")
        XCTAssertLessThanOrEqual(long.utf16.count, 255)
    }

    @MainActor
    func testUploadBatchIdentifiesLastConfirmedFileWhenSendingIsDisabled() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder); Stub.respond(using: nil) }
        let files = try (1...3).map { index in
            let file = folder.appendingPathComponent("File \(index).txt")
            try Data(folder.lastPathComponent.utf8).write(to: file)
            return file
        }
        Stub.respond { request in
            if request.httpMethod == "GET" { return Reply(status: 200, data: Data("0".utf8)) }
            let components = request.url.flatMap { URLComponents(url: $0, resolvingAgainstBaseURL: false) }
            let name = components?.queryItems?.first(where: { $0.name == "name" })?.value
            switch name {
            case "File 1.txt": return Reply(status: 200)
            case "File 2.txt": return Reply(status: 403, data: Data("send-disabled".utf8))
            default: XCTFail("A batch must stop after the denial"); return Reply(status: 500)
            }
        }
        let client = try transfer()
        do {
            try await sendBatch(files, name: { $0.lastPathComponent }) { file, _ in
                try await client.send(file) { _ in }
            }
            XCTFail("Expected the second file to be interrupted")
        } catch let issue as BatchSendInterruption {
            XCTAssertEqual(issue.confirmed, 1)
            XCTAssertEqual(issue.total, 3)
            XCTAssertEqual(issue.itemName, "File 2.txt")
            XCTAssertFalse(issue.wasCancelled)
            XCTAssertTrue(issue.localizedDescription.contains("PC confirmed 1 of 3 items"))
            XCTAssertTrue(issue.localizedDescription.contains("Sending to the PC is disabled"))
        }
    }

    @MainActor
    func testFullPCStorageExplainsRecoveryAndKeepsTheUploadID() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: folder); Stub.respond(using: nil) }
        let file = folder.appendingPathComponent(folder.lastPathComponent + ".txt")
        try Data("abc".utf8).write(to: file)
        let paths = OSAllocatedUnfairLock(initialState: [String]())
        Stub.respond { request in
            let step = paths.withLock { seen in
                seen.append(request.url?.path ?? "")
                return seen.count
            }
            switch step {
            case 1, 3:
                XCTAssertEqual(request.httpMethod, "GET")
                return Reply(status: 200, data: Data((step == 1 ? "0" : "1").utf8))
            case 2, 4:
                XCTAssertEqual(request.httpMethod, "PUT")
                let components = request.url.flatMap { URLComponents(url: $0, resolvingAgainstBaseURL: false) }
                let offset = components?.queryItems?.first(where: { $0.name == "offset" })?.value
                XCTAssertEqual(offset, step == 2 ? "0" : "1")
                return Reply(status: step == 2 ? 507 : 200)
            default:
                XCTFail("Unexpected request after a storage failure")
                return Reply(status: 500)
            }
        }
        let client = try transfer()
        do {
            try await client.send(file) { _ in }
            XCTFail("A full PC disk should stop the upload.")
        } catch let failure as Failure {
            XCTAssertTrue(failure.message.contains("Free some space on Windows"))
            XCTAssertTrue(failure.message.contains("select the same file again"))
        }
        try await transfer().send(file) { _ in }
        let seen = paths.withLock { $0 }
        XCTAssertEqual(seen.count, 4)
        XCTAssertEqual(Set(seen).count, 1)
        XCTAssertTrue(seen.first?.hasPrefix("/upload/") == true)
    }

    @MainActor
    func testCancellingAnUploadBatchKeepsItsConfirmedCount() async {
        let task = Task { @MainActor in
            var started: [Int] = []
            do {
                try await sendBatch(["First", "Second", "Third"], name: { $0 }) { _, position in
                    started.append(position)
                    if position == 2 { withUnsafeCurrentTask { $0?.cancel() } }
                    try Task.checkCancellation()
                }
                XCTFail("Expected cancellation")
            } catch let issue as BatchSendInterruption {
                XCTAssertEqual(started, [1, 2])
                XCTAssertEqual(issue.confirmed, 1)
                XCTAssertEqual(issue.itemName, "Second")
                XCTAssertTrue(issue.wasCancelled)
                XCTAssertTrue(issue.localizedDescription.contains("Stopped at item 2"))
            } catch {
                XCTFail("Unexpected error \(error)")
            }
        }
        await task.value
    }

    func testPermissionDenialsAreDistinctFromNetworkDenials() async throws {
        defer { Stub.respond(using: nil) }
        Stub.respond { request in
            let body = request.url?.path.hasPrefix("/upload") == true ? "send-disabled" :
                request.url?.path == "/queue" ? "receive-disabled" : ""
            return Reply(status: 403, data: Data(body.utf8))
        }
        let client = try transfer()
        do {
            _ = try await client.call("/upload/" + UUID().uuidString)
            XCTFail("Expected sending permission error")
        } catch TransferPermission.sendingDisabled { }
        do {
            _ = try await client.call("/queue")
            XCTFail("Expected receiving permission error")
        } catch TransferPermission.receivingDisabled { }
        do {
            _ = try await client.call("/health")
            XCTFail("Expected a network denial")
        } catch let failure as Failure {
            XCTAssertTrue(failure.message.contains("rejected this network"))
        }
    }

    func testRememberedAddressIsBoundToTheOriginalPairingAndConfiguredHost() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: folder) }
        let hint = folder.appendingPathComponent("recent-pc-address.json")
        let saved = Peer(host: "192.168.1.2", pin: "paired-pin", key: "original-key")
        try saved.rememberVerifiedAddress("192.168.1.3", at: hint)
        XCTAssertEqual(saved.rememberedAddress(at: hint), "192.168.1.3")

        let edited = Peer(host: "192.168.1.4", pin: saved.pin, key: saved.key)
        let repaired = Peer(host: saved.host, pin: saved.pin, key: "replacement-key")
        let otherPC = Peer(host: saved.host, pin: "new-pin", key: saved.key)
        XCTAssertNil(edited.rememberedAddress(at: hint))
        XCTAssertNil(repaired.rememberedAddress(at: hint))
        XCTAssertNil(otherPC.rememberedAddress(at: hint))
        XCTAssertFalse(try String(contentsOf: hint, encoding: .utf8).contains(saved.key))
    }

    @MainActor
    func testRememberedAddressIsProbedAndFallsBackWhenUnavailable() async throws {
        defer { Stub.respond(using: nil) }
        let peer = Peer(host: "192.168.1.2", pin: "paired-pin", key: "paired-key")
        let preferred = "192.168.1.3"
        let attempts = OSAllocatedUnfairLock(initialState: [String]())
        Stub.respond { request in
            XCTAssertEqual(request.url?.path, "/health")
            XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer paired-key")
            let host = request.url?.host ?? ""
            let step = attempts.withLock { hosts in
                hosts.append(host)
                return hosts.count
            }
            if step == 2 && host == preferred { return Reply(status: 0, networkError: .cannotConnectToHost) }
            return Reply(status: 204)
        }
        let direct = try await Transfer.connect(peer, preferredAddress: preferred, discover: { [] },
                                                configuration: { Self.configuration() })
        let fallback = try await Transfer.connect(peer, preferredAddress: preferred, discover: { [] },
                                                  configuration: { Self.configuration() })
        XCTAssertEqual(direct.peer.host, preferred)
        XCTAssertEqual(fallback.peer.host, peer.host)
        XCTAssertEqual(attempts.withLock { $0 }, [preferred, preferred, peer.host])
    }

    @MainActor
    func testRediscoveryChecksThePairedPeerAndRejectsPublicAddresses() async throws {
        defer { Stub.respond(using: nil) }
        let peer = Peer(host: "192.168.1.2", pin: "paired-pin", key: "paired-key")
        Stub.respond { request in
            XCTAssertEqual(request.url?.path, "/health")
            XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer paired-key")
            switch request.url?.host {
            case "192.168.1.2": return Reply(status: 0, networkError: .cannotConnectToHost)
            case "192.168.1.3": return Reply(status: 401)
            case "192.168.1.4": return Reply(status: 204)
            default: XCTFail("An out-of-scope address was contacted"); return Reply(status: 400)
            }
        }
        let client = try await Transfer.connect(peer, discover: {
            ["203.0.113.10", "192.168.1.2", "192.168.1.3", "192.168.1.4", "192.168.1.4"]
        }, configuration: { Self.configuration() })
        XCTAssertEqual(client.peer.host, "192.168.1.4")
        XCTAssertEqual(client.peer.pin, peer.pin)
        XCTAssertEqual(client.peer.key, peer.key)
    }

    @MainActor
    func testRevokedPairingDoesNotDiscoverAnotherPC() async {
        defer { Stub.respond(using: nil) }
        Stub.respond { _ in Reply(status: 401) }
        let peer = Peer(host: "192.168.1.2", pin: "paired-pin", key: "paired-key")
        do {
            _ = try await Transfer.connect(peer, discover: {
                XCTFail("A revoked pairing should not start discovery")
                return []
            }, configuration: { Self.configuration() })
            XCTFail("Expected revoked pairing to fail")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("revoked"))
        }
    }

    @MainActor
    func testAnOlderPairedPCStillWorksWithoutDiscovery() async throws {
        defer { Stub.respond(using: nil) }
        Stub.respond { request in Reply(status: request.url?.path == "/health" ? 404 : 200) }
        let peer = Peer(host: "192.168.1.2", pin: "paired-pin", key: "paired-key")
        let client = try await Transfer.connect(peer, discover: {
            XCTFail("A reachable PC should keep its original address")
            return []
        }, configuration: { Self.configuration() })
        XCTAssertEqual(client.peer.host, peer.host)
    }

    @MainActor
    func testUploadResumesAfterThePCReportsAChangedOffset() async throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try Data("abcdef".utf8).write(to: url)
        defer { try? FileManager.default.removeItem(at: url); Stub.respond(using: nil) }
        // Every request waits for its response, so the next call sees this step's update.
        let requests = OSAllocatedUnfairLock(initialState: 0)
        Stub.respond { request in
            let step = requests.withLock { count in
                defer { count += 1 }
                return count
            }
            let query = URLComponents(url: request.url!, resolvingAgainstBaseURL: false)?.queryItems
            let offset = query?.first(where: { $0.name == "offset" })?.value
            switch step {
            case 0:
                XCTAssertEqual(request.httpMethod, "GET")
                return Reply(status: 200, data: Data("0".utf8))
            case 1:
                XCTAssertEqual(request.httpMethod, "PUT")
                XCTAssertEqual(offset, "0")
                return Reply(status: 409)
            case 2:
                XCTAssertEqual(request.httpMethod, "GET")
                return Reply(status: 200, data: Data("3".utf8))
            case 3:
                XCTAssertEqual(request.httpMethod, "PUT")
                XCTAssertEqual(offset, "3")
                XCTAssertNotNil(query?.first(where: { $0.name == "digest" }))
                return Reply(status: 200)
            default:
                XCTFail("Unexpected upload request")
                return Reply(status: 500)
            }
        }
        var completed: Int64?
        try await transfer().send(url) { completed = $0.completed }
        XCTAssertEqual(completed, 6)
    }

    @MainActor
    func testUploadRediscoversThePCAndChecksItsOffsetBeforeRetrying() async throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try Data("abcdef".utf8).write(to: url)
        defer { try? FileManager.default.removeItem(at: url); Stub.respond(using: nil) }
        let original = Peer(host: "192.168.1.2", pin: "paired-pin", key: "paired-key")
        let newHost = "192.168.1.4"
        let requests = OSAllocatedUnfairLock(initialState: (count: 0, uploadPath: ""))
        Stub.respond { request in
            let step = requests.withLock { state in
                defer { state.count += 1 }
                if state.count == 0 { state.uploadPath = request.url?.path ?? "" }
                return state
            }
            let offset = request.url.flatMap { URLComponents(url: $0, resolvingAgainstBaseURL: false) }?
                .queryItems?.first(where: { $0.name == "offset" })?.value
            XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer paired-key")
            switch step.count {
            case 0:
                XCTAssertEqual(request.url?.host, original.host)
                XCTAssertEqual(request.httpMethod, "GET")
                return Reply(status: 200, data: Data("0".utf8))
            case 1:
                XCTAssertEqual(request.url?.path, step.uploadPath)
                XCTAssertEqual(request.httpMethod, "PUT")
                XCTAssertEqual(offset, "0")
                return Reply(status: 0, networkError: .networkConnectionLost)
            case 2:
                XCTAssertEqual(request.url?.host, original.host)
                XCTAssertEqual(request.url?.path, "/health")
                return Reply(status: 0, networkError: .cannotConnectToHost)
            case 3:
                XCTAssertEqual(request.url?.host, newHost)
                XCTAssertEqual(request.url?.path, "/health")
                return Reply(status: 204)
            case 4:
                XCTAssertEqual(request.url?.host, newHost)
                XCTAssertEqual(request.url?.path, step.uploadPath)
                XCTAssertEqual(request.httpMethod, "GET")
                return Reply(status: 200, data: Data("3".utf8))
            case 5:
                XCTAssertEqual(request.url?.host, newHost)
                XCTAssertEqual(request.url?.path, step.uploadPath)
                XCTAssertEqual(request.httpMethod, "PUT")
                XCTAssertEqual(offset, "3")
                return Reply(status: 200)
            default:
                XCTFail("Unexpected recovery request")
                return Reply(status: 500)
            }
        }
        let client = try Transfer(original, configuration: Self.configuration(), discover: { [newHost] })
        var reconnects = 0
        var completed: Int64?
        try await client.send(url, onReconnect: { reconnects += 1 }) { completed = $0.completed }
        XCTAssertEqual(requests.withLock { $0.count }, 6)
        XCTAssertEqual(client.peer.host, newHost)
        XCTAssertEqual(client.peer.pin, original.pin)
        XCTAssertEqual(reconnects, 1)
        XCTAssertEqual(completed, 6)
    }

    @MainActor
    func testDownloadRecoversItsRangeAndAcknowledgementWithoutSavingTwice() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let id = UUID().uuidString
        let path = "/queue/" + id
        try Data("a".utf8).write(to: staging.appendingPathComponent(id))
        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": id, "size": 3, "kind": "file", "name": "hello.txt",
             "sha256": "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"]
        ])
        let requests = OSAllocatedUnfairLock(initialState: 0)
        Stub.respond { request in
            let step = requests.withLock { count in defer { count += 1 }; return count }
            switch step {
            case 0:
                XCTAssertEqual(request.url?.path, "/queue")
                return Reply(status: 200, data: manifest)
            case 1, 3:
                XCTAssertEqual(request.url?.path, path)
                XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=1-2")
                if step == 1 { return Reply(status: 0, networkError: .networkConnectionLost) }
                return Reply(status: 206, data: Data("bc".utf8), headers: ["Content-Range": "bytes 1-2/3"])
            case 2, 5:
                XCTAssertEqual(request.url?.path, "/health")
                return Reply(status: 204)
            case 4, 6:
                XCTAssertEqual(request.url?.path, path)
                XCTAssertEqual(request.httpMethod, "DELETE")
                return step == 4 ? Reply(status: 0, networkError: .networkConnectionLost) : Reply(status: 200)
            default:
                XCTFail("Unexpected download request")
                return Reply(status: 500)
            }
        }
        var reconnects = 0
        let count = try await transfer().collect(into: inbox, staging: staging, onReconnect: { reconnects += 1 }) { _ in }
        XCTAssertEqual(requests.withLock { $0 }, 7)
        XCTAssertEqual(reconnects, 2)
        XCTAssertEqual(count, 1)
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent("hello.txt")), Data("abc".utf8))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: inbox.path), ["hello.txt"])
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }

    @MainActor
    func testDownloadStorageFailureDescribesLocalRecovery() {
        let fullDisk = NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC))
        let wrapped = NSError(domain: NSCocoaErrorDomain, code: CocoaError.fileWriteUnknown.rawValue,
                              userInfo: [NSUnderlyingErrorKey: fullDisk])
        let quota = NSError(domain: NSPOSIXErrorDomain, code: Int(EDQUOT))
        for failure in [fullDisk, wrapped, quota, CocoaError(.fileWriteOutOfSpace) as NSError] {
            let message = downloadFailure(failure).localizedDescription
            XCTAssertTrue(message.contains("This iPhone ran out of storage space"))
            XCTAssertTrue(message.contains("Check for deliveries"))
        }
        let refused = CocoaError(.fileWriteNoPermission)
        XCTAssertEqual((downloadFailure(refused) as? CocoaError)?.code, .fileWriteNoPermission)
        XCTAssertTrue(downloadFailure(CancellationError()) is CancellationError)
    }

    @MainActor
    func testFullIPhoneStorageCleansTemporaryUploadsAndKeepsTheBatchCount() async {
        let diskFull = NSError(domain: NSPOSIXErrorDomain, code: Int(ENOSPC))
        let copyError = NSError(domain: NSCocoaErrorDomain, code: CocoaError.fileWriteUnknown.rawValue,
                                userInfo: [NSUnderlyingErrorKey: diskFull])
        let providerError = NSError(domain: "RelayTestProvider", code: -1,
                                    userInfo: [NSUnderlyingErrorKey: copyError])
        var folders: [URL] = []
        do {
            try await sendBatch(["Note.txt", "Video.mov", "Next.jpg"], name: { $0 }) { name, position in
                try await withUploadStaging { folder in
                    folders.append(folder)
                    try Data("Fixture".utf8).write(to: folder.appendingPathComponent(name))
                    if position == 2 { throw providerError }
                }
            }
            XCTFail("Low storage should stop the remaining uploads.")
        } catch let interruption as BatchSendInterruption {
            XCTAssertEqual(interruption.confirmed, 1)
            XCTAssertEqual(interruption.itemName, "Video.mov")
            XCTAssertFalse(interruption.wasCancelled)
            XCTAssertTrue(interruption.localizedDescription.contains("Free some space on this iPhone"))
        } catch {
            XCTFail("Unexpected error \(error)")
        }
        XCTAssertEqual(folders.count, 2)
        for folder in folders {
            XCTAssertFalse(FileManager.default.fileExists(atPath: folder.path))
        }
    }

    @MainActor
    func testOverlongPartialRestartsAndSavesVerifiedContents() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let id = UUID().uuidString
        let partial = staging.appendingPathComponent(id)
        try Data("overlong partial".utf8).write(to: partial)
        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": id, "size": 3, "kind": "file", "name": "verified.txt",
             "sha256": "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"]
        ])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if request.httpMethod == "DELETE" { return Reply(status: 200) }
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=0-2")
            return Reply(status: 206, data: Data("abc".utf8), headers: ["Content-Range": "bytes 0-2/3"])
        }
        let count = try await transfer().collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent("verified.txt")), Data("abc".utf8))
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }

    @MainActor
    func testUnavailableDeliveryKeepsPartialAndLetsTheNextFileFinish() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let first = UUID().uuidString
        let next = UUID().uuidString
        let partial = staging.appendingPathComponent(first)
        try Data("a".utf8).write(to: partial)
        let firstItem: [String: Any] = ["id": first, "size": 3, "kind": "file", "name": "First.txt"]
        let nextItem: [String: Any] = ["id": next, "size": 3, "kind": "file", "name": "Next.txt"]
        let manifest = try JSONSerialization.data(withJSONObject: [firstItem, nextItem])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if request.url?.path == "/queue/" + first {
                XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=1-2")
                return Reply(status: 503, data: Data("delivery-unavailable".utf8))
            }
            XCTAssertEqual(request.url?.path, "/queue/" + next)
            if request.httpMethod == "DELETE" { return Reply(status: 200) }
            return Reply(status: 206, data: Data("xyz".utf8), headers: ["Content-Range": "bytes 0-2/3"])
        }
        var issues: [DeliveryIssue] = []
        let count = try await transfer().collect(into: inbox, staging: staging, onIssue: { issues.append($0) }) { _ in }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(issues, [.unavailable(1)])
        XCTAssertEqual(try Data(contentsOf: partial), Data("a".utf8))
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent("Next.txt")), Data("xyz".utf8))

        let cancelled = staging.appendingPathComponent(UUID().uuidString)
        try Data("cancelled".utf8).write(to: cancelled)
        let unavailableManifest = try JSONSerialization.data(withJSONObject: [
            "files": [[String: Any]](), "unavailable": [first]
        ] as [String: Any])
        Stub.respond { request in
            XCTAssertEqual(request.url?.path, "/queue")
            XCTAssertEqual(request.url?.query, "includeUnavailable=1")
            return Reply(status: 200, data: unavailableManifest)
        }
        let skipped = try await transfer().collect(into: inbox, staging: staging, onIssue: { issues.append($0) }) { _ in
            XCTFail("An unavailable delivery should not request a range.")
        }
        XCTAssertEqual(skipped, 0)
        XCTAssertEqual(issues, [.unavailable(1), .unavailable(1)])
        XCTAssertEqual(try Data(contentsOf: partial), Data("a".utf8))
        XCTAssertFalse(FileManager.default.fileExists(atPath: cancelled.path))

        let restored = try JSONSerialization.data(withJSONObject: [
            "files": [firstItem], "unavailable": [String]()
        ] as [String: Any])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: restored) }
            XCTAssertEqual(request.url?.path, "/queue/" + first)
            if request.httpMethod == "DELETE" { return Reply(status: 200) }
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=1-2")
            return Reply(status: 206, data: Data("bc".utf8), headers: ["Content-Range": "bytes 1-2/3"])
        }
        let recovered = try await transfer().collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(recovered, 1)
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent("First.txt")), Data("abc".utf8))
        XCTAssertFalse(FileManager.default.fileExists(atPath: partial.path))
    }

    @MainActor
    func testFailedVerificationLetsOtherFilesFinishAndRetriesFromZero() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let first = UUID().uuidString
        let next = UUID().uuidString
        let checksum = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"
        let firstItem: [String: Any] = ["id": first, "name": "First.txt", "size": 3, "kind": "file", "sha256": checksum]
        let nextItem: [String: Any] = ["id": next, "name": "Next.txt", "size": 3, "kind": "file", "sha256": checksum]
        let manifest = try JSONSerialization.data(withJSONObject: [firstItem, nextItem])
        let corrupt = staging.appendingPathComponent(first)
        try Data("X".utf8).write(to: corrupt)
        let requests = OSAllocatedUnfairLock(initialState: [String]())
        Stub.respond { request in
            let path = request.url?.path ?? ""
            requests.withLock { $0.append("\(request.httpMethod ?? "") \(path)") }
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if path == "/queue/verification-failed" {
                XCTAssertEqual(request.httpMethod, "POST")
                XCTAssertEqual(request.value(forHTTPHeaderField: "Content-Type"), "application/json")
                return Reply(status: 404) // An older PC can still serve the batch.
            }
            if request.url?.path == "/queue/" + first {
                XCTAssertEqual(request.httpMethod, "GET", "An unverified file must stay in the queue.")
                XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=1-2")
                return Reply(status: 206, data: Data("bc".utf8), headers: ["Content-Range": "bytes 1-2/3"])
            }
            XCTAssertEqual(request.url?.path, "/queue/" + next)
            if request.httpMethod == "DELETE" { return Reply(status: 200) }
            return Reply(status: 206, data: Data("abc".utf8), headers: ["Content-Range": "bytes 0-2/3"])
        }
        var issues: [DeliveryIssue] = []
        let count = try await transfer().collect(into: inbox, staging: staging, onIssue: { issues.append($0) }) { _ in }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(issues, [.verificationFailed("First.txt")])
        XCTAssertEqual(Array(requests.withLock { $0 }.suffix(2)), ["DELETE /queue/" + next, "POST /queue/verification-failed"])
        XCTAssertFalse(FileManager.default.fileExists(atPath: corrupt.path))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: inbox.path), ["Next.txt"])

        let remaining = try JSONSerialization.data(withJSONObject: [firstItem])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: remaining) }
            XCTAssertEqual(request.url?.path, "/queue/" + first)
            if request.httpMethod == "DELETE" { return Reply(status: 200) }
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=0-2")
            return Reply(status: 206, data: Data("abc".utf8), headers: ["Content-Range": "bytes 0-2/3"])
        }
        let recovered = try await transfer().collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(recovered, 1)
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent("First.txt")), Data("abc".utf8))
    }

    @MainActor
    func testQueueRefreshDiscardsOnlyAbandonedDownloadStaging() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let pending = UUID().uuidString
        let partial = staging.appendingPathComponent(pending)
        let abandoned = staging.appendingPathComponent(UUID().uuidString)
        let marker = staging.appendingPathComponent(UUID().uuidString + ".commit")
        let pairing = staging.appendingPathComponent("peer.json")
        let folder = staging.appendingPathComponent(UUID().uuidString)
        let saved = inbox.appendingPathComponent("saved.txt")
        let link = staging.appendingPathComponent(UUID().uuidString)
        try Data("a".utf8).write(to: partial)
        try Data("old bytes".utf8).write(to: abandoned)
        try Data().write(to: marker)
        try Data("pairing".utf8).write(to: pairing)
        try Data("saved".utf8).write(to: saved)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: saved)

        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": pending, "size": 3, "kind": "file", "name": "resumed.txt",
             "sha256": "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"]
        ])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if request.httpMethod == "DELETE" { return Reply(status: 200) }
            XCTAssertEqual(request.url?.path, "/queue/" + pending)
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=1-2")
            return Reply(status: 206, data: Data("bc".utf8), headers: ["Content-Range": "bytes 1-2/3"])
        }
        let count = try await transfer().collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(Set(try FileManager.default.contentsOfDirectory(atPath: staging.path)),
                       Set([pairing.lastPathComponent, folder.lastPathComponent, link.lastPathComponent]))
        XCTAssertEqual(try Data(contentsOf: saved), Data("saved".utf8))
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent("resumed.txt")), Data("abc".utf8))
    }

    @MainActor
    func testInvalidQueueManifestLeavesExistingPartialIntact() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }
        let partial = staging.appendingPathComponent(UUID().uuidString)
        let saved = Data("existing partial".utf8)
        try saved.write(to: partial)
        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": UUID().uuidString, "size": -1, "kind": "file", "name": "invalid.bin"]
        ])
        Stub.respond { request in
            XCTAssertEqual(request.url?.path, "/queue")
            return Reply(status: 200, data: manifest)
        }
        do {
            _ = try await transfer().collect(into: root.appendingPathComponent("inbox"), staging: staging) { _ in }
            XCTFail("Expected invalid file metadata to stop collection.")
        } catch let error as Failure {
            XCTAssertEqual(error.message, "Invalid file metadata.")
        }
        XCTAssertEqual(try Data(contentsOf: partial), saved)
    }

    @MainActor
    func testAnInterruptedTransferStopsIfThePairingWasRevoked() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 0, networkError: .networkConnectionLost) }
            XCTAssertEqual(request.url?.path, "/health")
            return Reply(status: 401)
        }
        let client = try Transfer(Peer(host: "192.168.1.2", pin: "paired-pin", key: "paired-key"),
                                  configuration: Self.configuration(), discover: {
            XCTFail("Revocation should stop mid-transfer discovery")
            return []
        })
        do {
            _ = try await client.collect(into: root, staging: root) { _ in }
            XCTFail("Expected the revoked pairing to stop the transfer")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("revoked"))
        }
    }

    @MainActor
    func testCancelDuringReconnectStopsFurtherRequests() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }
        let requests = OSAllocatedUnfairLock(initialState: 0)
        Stub.respond { request in
            requests.withLock { $0 += 1 }
            XCTAssertEqual(request.url?.path, "/queue")
            return Reply(status: 0, networkError: .networkConnectionLost)
        }
        let client = try transfer()
        let task = Task {
            try await client.collect(into: root, staging: root, onReconnect: {
                withUnsafeCurrentTask { $0?.cancel() }
            }) { _ in }
        }
        do {
            _ = try await task.value
            XCTFail("Expected cancellation before probing again")
        } catch is CancellationError { }
        XCTAssertEqual(requests.withLock { $0 }, 1)
    }

    @MainActor
    func testLongDuplicateNameFitsWithoutCuttingUnicodeOrOverwritingExistingFiles() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let stem = String(repeating: "a", count: 246)
        let name = stem + "🟢.txt"
        let original = inbox.appendingPathComponent(name)
        let second = inbox.appendingPathComponent(stem + " (2).txt")
        try Data("Original file".utf8).write(to: original)
        try Data("Existing second file".utf8).write(to: second)
        let id = UUID().uuidString
        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": id, "size": 3, "name": name, "kind": "file",
             "sha256": "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"]
        ])
        let acknowledgements = OSAllocatedUnfairLock(initialState: 0)
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if request.httpMethod == "DELETE" {
                acknowledgements.withLock { $0 += 1 }
                return Reply(status: 200)
            }
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=0-2")
            return Reply(status: 206, data: Data("abc".utf8), headers: ["Content-Range": "bytes 0-2/3"])
        }
        let count = try await transfer().collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(try String(contentsOf: original, encoding: .utf8), "Original file")
        XCTAssertEqual(try String(contentsOf: second, encoding: .utf8), "Existing second file")
        XCTAssertEqual(try String(contentsOf: inbox.appendingPathComponent(stem + " (3).txt"), encoding: .utf8), "abc")
        XCTAssertEqual(acknowledgements.withLock { $0 }, 1)
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }

    @MainActor
    func testRetryAcknowledgesAFileAlreadyMovedWithoutDownloadingItAgain() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root); Stub.respond(using: nil) }

        let id = UUID().uuidString
        let payload = Data("abc".utf8)
        let file = inbox.appendingPathComponent("hello.txt")
        let reported = OSAllocatedUnfairLock(initialState: [URL]())
        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": id, "size": 3, "kind": "file", "name": "hello.txt",
             "sha256": "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"]
        ])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if request.httpMethod == "DELETE" {
                XCTAssertEqual(reported.withLock { $0 }, [file])
                return Reply(status: 503)
            }
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=0-2")
            return Reply(status: 206, data: payload, headers: ["Content-Range": "bytes 0-2/3"])
        }
        let client = try transfer()
        do {
            _ = try await client.collect(into: inbox, staging: staging, onSaved: { saved in
                XCTAssertEqual(try? Data(contentsOf: saved), payload)
                reported.withLock { $0.append(saved) }
            }) { _ in }
            XCTFail("Acknowledgement should have failed")
        } catch {
            XCTAssertEqual(try Data(contentsOf: file), payload)
            XCTAssertTrue(FileManager.default.fileExists(atPath: staging.appendingPathComponent(id + ".commit").path))
        }

        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            XCTAssertEqual(request.httpMethod, "DELETE")
            return Reply(status: request.httpMethod == "DELETE" ? 200 : 500)
        }
        let completed = try await client.collect(into: inbox, staging: staging, onSaved: { _ in
            XCTFail("Acknowledgement retry must not report a new file")
        }) { _ in }
        XCTAssertEqual(completed, 1)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: inbox.path), ["hello.txt"])
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }
}
