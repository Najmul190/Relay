import UIKit
import XCTest

final class ShareTransferViewTests: XCTestCase {
    @MainActor
    func testLongStatusScrollsWithoutMovingTheCloseButtonOffscreen() throws {
        let sheet = ShareTransferView(frame: CGRect(x: 0, y: 0, width: 320, height: 260))
        sheet.showMessage(String(repeating: "The PC confirmed the earlier items. Choose the remaining files again. ", count: 20))
        sheet.layoutIfNeeded()

        let scroll = try XCTUnwrap(sheet.subviews.compactMap { $0 as? UIScrollView }.first)
        let content = try XCTUnwrap(scroll.subviews.compactMap { $0 as? UIStackView }.first)
        XCTAssertTrue(content.arrangedSubviews.compactMap { $0 as? UILabel }.allSatisfy(\.adjustsFontForContentSizeCategory))
        XCTAssertGreaterThan(scroll.contentSize.height, scroll.bounds.height)
        XCTAssertGreaterThanOrEqual(sheet.action.frame.height, 44)
        XCTAssertLessThanOrEqual(sheet.action.frame.maxY, sheet.bounds.maxY)
        XCTAssertLessThanOrEqual(scroll.frame.maxY, sheet.action.frame.minY)
    }

    @MainActor
    func testProgressExposesThePhaseAndClearsForRecoveryMessages() throws {
        let sheet = ShareTransferView(frame: CGRect(x: 0, y: 0, width: 320, height: 260))
        let scroll = try XCTUnwrap(sheet.subviews.compactMap { $0 as? UIScrollView }.first)
        let content = try XCTUnwrap(scroll.subviews.compactMap { $0 as? UIStackView }.first)
        let bar = try XCTUnwrap(content.arrangedSubviews.compactMap { $0 as? UIProgressView }.first)
        sheet.showProgress(name: "Video.mov", completed: 1, total: 4, checking: true)
        XCTAssertFalse(bar.isHidden)
        XCTAssertEqual(bar.accessibilityLabel, "Checking file")
        XCTAssertEqual(bar.accessibilityValue, "25%")
        sheet.showProgress(name: "Video.mov", completed: 3, total: 4, checking: false)
        XCTAssertEqual(bar.accessibilityLabel, "Sending to PC")
        XCTAssertEqual(bar.accessibilityValue, "75%")
        sheet.showMessage("Reconnecting to your PC…")
        XCTAssertTrue(bar.isHidden)
    }
}
