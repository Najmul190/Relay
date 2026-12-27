import Foundation
import CryptoKit
import XCTest
@testable import Relay

final class RelayInteropTests: XCTestCase {
    @MainActor
    func testActualHTTPSPairingAndInterruptedTransfers() async throws {
        guard let url = Bundle(for: Self.self).url(forResource: "RelayInteropFixture", withExtension: "json") else {
            throw XCTSkip("Start the isolated Relay HTTPS fixture to run this integration test.")
        }
        let invitation = try JSONDecoder().decode(Invite.self, from: Data(contentsOf: url))
        let key = SymmetricKey(size: .bits256).withUnsafeBytes {
            $0.map { String(format: "%02X", $0) }.joined()
        }
        let peer = Peer(host: invitation.host, pin: invitation.pin, key: key)
        let client = try Transfer(peer)
        _ = try await client.call("/pair", "POST", headers: ["X-Key": key, "X-Ticket": invitation.ticket])

        // Exercise actual URLSession trust evaluation, even with a valid bearer credential.
        let wrongPin = try Transfer(Peer(host: invitation.host, pin: String(repeating: "0", count: 64), key: key))
        do {
            _ = try await wrongPin.call("/health", timeout: 5)
            XCTFail("A Relay server with the wrong certificate pin was accepted.")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("Couldn’t verify the PC"))
        }

        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let inbox = root.appendingPathComponent("inbox")
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }

        let chunk = 4 * 1024 * 1024
        let upload = root.appendingPathComponent("from-phone.bin")
        try Data(repeating: 0x53, count: chunk + 17).write(to: upload)
        var uploadProgress: [Int64] = []
        try await client.send(upload) { uploadProgress.append($0.completed) }
        // The first PUT was committed by the server, but the response never came back.
        // The fixture independently checks the offset query and the next PUT.
        XCTAssertEqual(uploadProgress.last, Int64(chunk + 17))

        var downloadProgress: [Int64] = []
        let count = try await client.collect(into: inbox, staging: staging) { downloadProgress.append($0.completed) }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(downloadProgress, [Int64(chunk), Int64(chunk + 23)])
        let file = try Data(contentsOf: inbox.appendingPathComponent("from-pc.bin"))
        XCTAssertTrue(file == Data(repeating: 0x41, count: chunk + 23))
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
        let pending = try await client.call("/queue")
        XCTAssertTrue(try JSONDecoder().decode([Item].self, from: pending).isEmpty)
    }
}
