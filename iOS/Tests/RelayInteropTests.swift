import Foundation
import CryptoKit
import XCTest
@testable import Relay

final class RelayInteropTests: XCTestCase {
    private let chunk = 4 * 1024 * 1024
    private let fullChunks = 16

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
        let firstManifest = try await client.call("/queue")
        XCTAssertEqual(try JSONDecoder().decode([Item].self, from: firstManifest).map(\.name), ["from-pc.bin"])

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

        let uploadTail = 17
        let downloadTail = 23
        let upload = root.appendingPathComponent("from-phone.bin")
        try writeUpload(to: upload, tail: uploadTail)
        var preparation: [Int64] = []
        var uploadProgress: [Int64] = []
        try await client.send(upload, onPreparationProgress: { preparation.append($0.completed) }) { update in
            XCTAssertEqual(preparation.last, update.total)
            uploadProgress.append(update.completed)
        }
        XCTAssertEqual(preparation.first, 0)
        XCTAssertEqual(preparation.last, Int64(fullChunks * chunk + uploadTail))
        XCTAssertEqual(preparation, preparation.sorted())
        // The server commits the ninth chunk and drops its reply. The client
        // checks the persisted offset before appending the remaining chunks.
        let lostReply = fullChunks / 2 + 1
        let completedChunks = (1...fullChunks).map { Int64($0 * chunk) }
        let confirmedChunks: [Int64] = completedChunks.enumerated().compactMap { index, size in
            index + 1 == lostReply ? nil : size
        }
        XCTAssertEqual(uploadProgress, confirmedChunks + [Int64(fullChunks * chunk + uploadTail)])

        let pauseOffset = Int64(fullChunks / 2 * chunk)
        let firstSession = Task { @MainActor in
            try await client.collect(into: inbox, staging: staging) { update in
                if update.completed == pauseOffset {
                    withUnsafeCurrentTask { $0?.cancel() }
                }
            }
        }
        do {
            _ = try await firstSession.value
            XCTFail("The download should stop at the requested offset.")
        } catch is CancellationError { }

        let pendingBeforeResume = try await client.call("/queue")
        let item = try XCTUnwrap(JSONDecoder().decode([Item].self, from: pendingBeforeResume).first)
        let partial = staging.appendingPathComponent(item.id)
        XCTAssertEqual(try partial.resourceValues(forKeys: [.fileSizeKey]).fileSize, Int(pauseOffset))
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: inbox.path).isEmpty)

        // Recreate the client with the same pairing and directories, as on a
        // later launch. The server then drops the first resumed range request.
        let reopened = try Transfer(peer)
        var downloadProgress: [Int64] = []
        let count = try await reopened.collect(into: inbox, staging: staging) { downloadProgress.append($0.completed) }
        XCTAssertEqual(count, 1)
        XCTAssertEqual(downloadProgress, completedChunks.filter { $0 > pauseOffset } + [Int64(fullChunks * chunk + downloadTail)])
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: inbox.path), ["from-pc.bin"])
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
        let pending = try await reopened.call("/queue")
        XCTAssertTrue(try JSONDecoder().decode([Item].self, from: pending).isEmpty)
        try await verifyEmptyFiles(using: reopened, root: root, inbox: inbox, staging: staging)
        try await verifyDuplicateNames(using: reopened, root: root, inbox: inbox, staging: staging)
        try verifyDownload(inbox.appendingPathComponent("from-pc.bin"), tail: downloadTail)
        try await verifyFolderDelivery(using: reopened, root: root, inbox: inbox, staging: staging)
        let renamedUpload = root.appendingPathComponent("Does it fit?.txt")
        let renamedPayload = Data("Name adapted for Windows".utf8)
        try renamedPayload.write(to: renamedUpload)
        try await reopened.send(renamedUpload) { _ in }
        XCTAssertEqual(try Data(contentsOf: renamedUpload), renamedPayload)
        try await verifyReportedDeliveryRepair(using: reopened, root: root, inbox: inbox, staging: staging)
    }

    private func verifyEmptyFiles(using client: Transfer, root: URL, inbox: URL, staging: URL) async throws {
        let emptyUpload = root.appendingPathComponent("empty-from-phone.bin")
        try Data().write(to: emptyUpload)
        var sent: [Int64] = []
        try await client.send(emptyUpload) { update in
            XCTAssertEqual(update.total, 0)
            sent.append(update.completed)
        }
        XCTAssertEqual(sent, [0])

        // The server queues the empty download once it has saved the upload.
        let pending = try await client.call("/queue")
        let items = try JSONDecoder().decode([Item].self, from: pending)
        XCTAssertEqual(items.map(\.name), ["empty-from-pc.bin"])
        XCTAssertEqual(items.first?.size, 0)
        let count = try await client.collect(into: inbox, staging: staging) { _ in
            XCTFail("A zero-byte file should not need a body range.")
        }
        XCTAssertEqual(count, 1)
        let saved = inbox.appendingPathComponent("empty-from-pc.bin")
        XCTAssertEqual(try Data(contentsOf: saved), Data())
        let after = try await client.call("/queue")
        XCTAssertTrue(try JSONDecoder().decode([Item].self, from: after).isEmpty)
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }

    private func verifyDuplicateNames(using client: Transfer, root: URL, inbox: URL, staging: URL) async throws {
        let duplicate = root.appendingPathComponent("duplicate")
        try FileManager.default.createDirectory(at: duplicate, withIntermediateDirectories: false)
        let upload = duplicate.appendingPathComponent("from-phone.bin")
        try Data("Second file from the phone".utf8).write(to: upload)
        try await client.send(upload) { _ in }

        // The receiver queues a second from-pc.bin once the second upload is committed.
        let pending = try await client.call("/queue")
        XCTAssertEqual(try JSONDecoder().decode([Item].self, from: pending).map(\.name), ["from-pc.bin"])
        let count = try await client.collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(count, 1)
        let saved = inbox.appendingPathComponent("from-pc (2).bin")
        XCTAssertEqual(try Data(contentsOf: saved), Data("Second file from the PC".utf8))
        XCTAssertEqual(Set(try FileManager.default.contentsOfDirectory(atPath: inbox.path)),
                       Set(["from-pc.bin", "from-pc (2).bin", "empty-from-pc.bin"]))
        let after = try await client.call("/queue")
        XCTAssertTrue(try JSONDecoder().decode([Item].self, from: after).isEmpty)
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }

    private func verifyFolderDelivery(using client: Transfer, root: URL, inbox: URL, staging: URL) async throws {
        let request = root.appendingPathComponent("request-folder.txt")
        try Data("request-folder.txt".utf8).write(to: request)
        try await client.send(request) { _ in }
        let pending = try await client.call("/queue")
        let entries = try JSONDecoder().decode([Item].self, from: pending)
        XCTAssertEqual(entries.map(\.name), ["Example folder.zip"])
        let folder = try XCTUnwrap(entries.first)
        let checksum = try XCTUnwrap(folder.sha256)
        let count = try await client.collect(into: inbox, staging: staging) { _ in }
        XCTAssertEqual(count, 1)
        let data = try Data(contentsOf: inbox.appendingPathComponent(folder.name))
        XCTAssertEqual(Int64(data.count), folder.size)
        XCTAssertEqual(Data(data.prefix(4)), Data([0x50, 0x4b, 0x03, 0x04]))
        let digest = SHA256.hash(data: data).map { String(format: "%02X", $0) }.joined()
        XCTAssertEqual(digest, checksum.uppercased())
        let after = try await client.call("/queue")
        XCTAssertTrue(try JSONDecoder().decode([Item].self, from: after).isEmpty)
    }

    private func verifyReportedDeliveryRepair(using client: Transfer, root: URL, inbox: URL, staging: URL) async throws {
        func request(_ name: String) async throws {
            let file = root.appendingPathComponent(name)
            try Data(name.utf8).write(to: file)
            try await client.send(file) { _ in }
        }

        let verificationName = "verification-from-pc.txt"
        let healthyName = "healthy-from-pc.txt"
        try await request("request-verification.txt")
        let manifest = try await client.call("/queue")
        let queued = try JSONDecoder().decode([Item].self, from: manifest)
        let delivery = try XCTUnwrap(queued.first { $0.name == verificationName })
        XCTAssertEqual(Set(queued.map(\.name)), Set([verificationName, healthyName]))

        var issues: [DeliveryIssue] = []
        let collected = try await client.collect(into: inbox, staging: staging, onIssue: { issues.append($0) }) { _ in }
        XCTAssertEqual(collected, 1)
        XCTAssertEqual(issues, [.verificationFailed(verificationName)])
        let destination = inbox.appendingPathComponent(verificationName)
        XCTAssertFalse(FileManager.default.fileExists(atPath: destination.path))
        XCTAssertEqual(try Data(contentsOf: inbox.appendingPathComponent(healthyName)), Data("healthy delivery".utf8))

        // The server only performs this repair if it received the iPhone's report.
        try await request("restore-verification.txt")
        let repairedManifest = try await client.call("/queue")
        XCTAssertEqual(try JSONDecoder().decode([Item].self, from: repairedManifest).map(\.id), [delivery.id])
        let recovered = try await client.collect(into: inbox, staging: staging, onIssue: { issues.append($0) }) { _ in }
        XCTAssertEqual(recovered, 1)
        XCTAssertEqual(issues, [.verificationFailed(verificationName)])
        XCTAssertEqual(try Data(contentsOf: destination), Data("original".utf8))
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
    }

    private func writeUpload(to url: URL, tail: Int) throws {
        try Data().write(to: url)
        let file = try FileHandle(forWritingTo: url)
        defer { try? file.close() }
        for index in 0...fullChunks {
            let count = index == fullChunks ? tail : chunk
            try file.write(contentsOf: Data(repeating: UInt8(0x53 + index), count: count))
        }
    }

    private func verifyDownload(_ url: URL, tail: Int) throws {
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        for index in 0...fullChunks {
            let count = index == fullChunks ? tail : chunk
            let block = try file.read(upToCount: count)
            XCTAssertEqual(block, Data(repeating: UInt8(0x41 + index), count: count), "Download block \(index + 1)")
        }
        XCTAssertTrue(try file.read(upToCount: 1)?.isEmpty ?? true)
    }
}
