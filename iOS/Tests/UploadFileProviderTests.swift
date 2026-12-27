import Foundation
import UniformTypeIdentifiers
import XCTest
import os
@testable import Relay

final class UploadFileProviderTests: XCTestCase {
    @MainActor
    func testCancellingWithoutAProviderReplyCompletesAndIgnoresTheLateFile() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let original = root.appendingPathComponent("Original.txt")
        try Data("original".utf8).write(to: original)

        let type = UTType.plainText.identifier
        let started = expectation(description: "Provider received a request")
        let finished = expectation(description: "Cancellation finished before the provider replied")
        let callback = OSAllocatedUnfairLock<((URL?, Bool, Error?) -> Void)?>(uncheckedState: nil)
        let provider = NSItemProvider()
        provider.registerFileRepresentation(forTypeIdentifier: type, fileOptions: [], visibility: .all) { reply in
            callback.withLockUnchecked { $0 = reply }
            started.fulfill()
            return Progress(totalUnitCount: 1)
        }
        let attempt = Task { @MainActor in
            defer { finished.fulfill() }
            do {
                _ = try await stageUploadFile(from: provider, type: type, in: staging, missingFileMessage: "Missing file") {
                    XCTFail("A late provider callback must not copy a file after cancellation.")
                    return $0.lastPathComponent
                }
                XCTFail("The provider import should have stopped.")
            } catch is CancellationError { }
            catch { XCTFail("Unexpected error: \(error)") }
        }
        await fulfillment(of: [started], timeout: 5)
        attempt.cancel()
        await fulfillment(of: [finished], timeout: 5)
        callback.withLockUnchecked { $0 }?(original, false, nil)
        await attempt.value
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: staging.path).isEmpty)
        XCTAssertEqual(try Data(contentsOf: original), Data("original".utf8))
    }

    func testProviderFileIsCopiedWithTheRequestedName() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let staging = root.appendingPathComponent("staging")
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let original = root.appendingPathComponent("Original.txt")
        let contents = Data("relay fixture".utf8)
        try contents.write(to: original)

        let type = UTType.plainText.identifier
        let provider = NSItemProvider()
        provider.registerFileRepresentation(forTypeIdentifier: type, fileOptions: [], visibility: .all) { reply in
            reply(original, false, nil)
            return nil
        }
        let staged = try await stageUploadFile(from: provider, type: type, in: staging, missingFileMessage: "Missing file") { _ in
            "Staged.txt"
        }
        XCTAssertEqual(staged.lastPathComponent, "Staged.txt")
        XCTAssertEqual(try Data(contentsOf: staged), contents)
    }
}
