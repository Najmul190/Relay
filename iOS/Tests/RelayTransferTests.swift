import Foundation
import XCTest
import os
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
        let manifest = try JSONSerialization.data(withJSONObject: [
            ["id": id, "size": 3, "kind": "file", "name": "hello.txt",
             "sha256": "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"]
        ])
        Stub.respond { request in
            if request.url?.path == "/queue" { return Reply(status: 200, data: manifest) }
            if request.httpMethod == "DELETE" { return Reply(status: 503) }
            XCTAssertEqual(request.value(forHTTPHeaderField: "Range"), "bytes=0-2")
            return Reply(status: 206, data: payload, headers: ["Content-Range": "bytes 0-2/3"])
        }
        let client = try transfer()
        do {
            _ = try await client.collect(into: inbox, staging: staging) { _ in }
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
        let completed = try await client.collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(completed, 1)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: inbox.path), ["hello.txt"])
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }
}
