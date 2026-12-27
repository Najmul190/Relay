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

    @MainActor
    func testCancellingSharedTextDoesNotWaitForTheProvider() async {
        let type = UTType.plainText.identifier
        let started = expectation(description: "Provider received a request for shared text")
        let finished = expectation(description: "Shared text was cancelled before the provider replied")
        let callback = OSAllocatedUnfairLock<((NSSecureCoding?, Error?) -> Void)?>(uncheckedState: nil)
        let provider = NSItemProvider()
        provider.registerItem(forTypeIdentifier: type) { reply, _, _ in
            callback.withLockUnchecked { $0 = reply }
            started.fulfill()
        }

        let attempt = Task { @MainActor in
            defer { finished.fulfill() }
            do {
                _ = try await loadUploadValue(from: provider, type: type, as: String.self)
                XCTFail("Cancelled shared text must not be returned for upload.")
            } catch is CancellationError { }
            catch { XCTFail("Unexpected error: \(error)") }
        }
        await fulfillment(of: [started], timeout: 5)
        attempt.cancel()
        await fulfillment(of: [finished], timeout: 5)
        callback.withLockUnchecked { $0 }?("This arrived after cancellation" as NSString, nil)
        await attempt.value
    }

    func testProviderTextAndWebLinksStillLoadAsNativeValues() async throws {
        let note = "Résumé from Relay\nSecond line"
        let text = NSItemProvider(item: note as NSString, typeIdentifier: UTType.plainText.identifier)
        let loadedNote = try await loadUploadValue(from: text, type: UTType.plainText.identifier, as: String.self)
        XCTAssertEqual(loadedNote, note)

        let address = try XCTUnwrap(URL(string: "https://example.test/relay"))
        let link = NSItemProvider(item: address as NSURL, typeIdentifier: UTType.url.identifier)
        let loadedLink = try await loadUploadValue(from: link, type: UTType.url.identifier, as: URL.self)
        XCTAssertEqual(loadedLink, address)
    }
}
