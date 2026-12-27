import Foundation
import XCTest
@testable import Relay

final class ReceivedFilesTests: XCTestCase {
    @MainActor
    func testFilenameSearchPreservesOrderAndIgnoresCaseAndAccents() async {
        let folder = URL(fileURLWithPath: "/Documents")
        let first = folder.appendingPathComponent("Résumé Final.pdf")
        let photo = folder.appendingPathComponent("Vacation.jpg")
        let second = folder.appendingPathComponent("Resume Notes.txt")
        let files = [first, photo, second]

        XCTAssertEqual(Home.matchingReceivedFiles(files, query: " RESUME "), [first, second])
        XCTAssertEqual(Home.matchingReceivedFiles(files, query: ".jpg"), [photo])
        XCTAssertEqual(Home.matchingReceivedFiles(files, query: "Documents"), [])
        XCTAssertEqual(Home.matchingReceivedFiles(files, query: " \n "), files)
    }
}
