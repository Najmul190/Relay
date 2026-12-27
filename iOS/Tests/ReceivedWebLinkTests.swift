import Foundation
import XCTest
@testable import Relay

final class ReceivedWebLinkTests: XCTestCase {
    func testSingleWebAddressKeepsItsDestinationAndEncodedPath() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: folder) }

        let file = folder.appendingPathComponent("Clipboard.TXT")
        let address = "https://example.test:8443/a%20b?x=1#section"
        try Data((" " + address + "\r\n").utf8).write(to: file)
        let link = try XCTUnwrap(ReceivedWebLink(file: file))
        XCTAssertEqual(link.file, file)
        XCTAssertEqual(link.host, "example.test")
        XCTAssertEqual(link.address.absoluteString, address)

        try Data("http://example.test".utf8).write(to: file)
        XCTAssertEqual(ReceivedWebLink(file: file)?.address.scheme, "http")
    }

    func testOtherFilesAndAmbiguousAddressesRemainPreviews() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: folder) }

        let file = folder.appendingPathComponent("Link.txt")
        for text in ["file:///tmp/received.txt", "relay://example.test", "https:/missing-host",
                     "https://trusted.test@destination.test", "https://host%2etest",
                     "https://host.test\\another.test", "https://one.test\nhttps://two.test",
                     "See https://example.test", "https://example.test/" + String(repeating: "x", count: 4096)] {
            try Data(text.utf8).write(to: file)
            XCTAssertNil(ReceivedWebLink(file: file), "Expected a file preview for candidate starting with \(text.prefix(40))")
        }

        try Data([0xff, 0xff]).write(to: file)
        XCTAssertNil(ReceivedWebLink(file: file))
        let other = folder.appendingPathComponent("Link.url")
        try Data("https://example.test".utf8).write(to: other)
        XCTAssertNil(ReceivedWebLink(file: other))
    }
}
