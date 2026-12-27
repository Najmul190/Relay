import Foundation
import XCTest
@testable import Relay

final class ReceivedFilesTests: XCTestCase {
    func testFilenameSearchPreservesOrderAndIgnoresCaseAndAccents() {
        let folder = URL(fileURLWithPath: "/Documents")
        let first = folder.appendingPathComponent("Résumé Final.pdf")
        let photo = folder.appendingPathComponent("Vacation.jpg")
        let second = folder.appendingPathComponent("Resume Notes.txt")
        let files = [first, photo, second].map { ReceivedFile(url: $0, createdAt: nil, size: nil) }

        XCTAssertEqual(ReceivedFile.matching(files, query: " RESUME ").map(\.url), [first, second])
        XCTAssertEqual(ReceivedFile.matching(files, query: ".jpg").map(\.url), [photo])
        XCTAssertTrue(ReceivedFile.matching(files, query: "Documents").isEmpty)
        XCTAssertEqual(ReceivedFile.matching(files, query: " \n ").map(\.url), [first, photo, second])
    }

    func testReceivedFileDetailsUseActualFileSizeAndDate() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let folder = root.appendingPathComponent("Folder", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        try Data("Relay".utf8).write(to: root.appendingPathComponent("Note.txt"))
        try Data().write(to: root.appendingPathComponent("Empty.txt"))
        let files = ReceivedFile.list(in: root)
        XCTAssertEqual(files.count, 3)
        let note = try XCTUnwrap(files.first { $0.name == "Note.txt" })
        XCTAssertEqual(note.size, 5)
        XCTAssertNotNil(note.createdAt)
        XCTAssertFalse(note.details.isEmpty)
        let empty = try XCTUnwrap(files.first { $0.name == "Empty.txt" })
        XCTAssertEqual(empty.size, 0)
        let directory = try XCTUnwrap(files.first { $0.name == "Folder" })
        XCTAssertNil(directory.size)
    }
}
