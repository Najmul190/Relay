import XCTest

final class RelayUITests: XCTestCase {
    override func setUpWithError() throws {
        continueAfterFailure = false
    }

    func testFirstLaunchOffersPairingAndExplainsSimulatorCameraLimit() {
        let app = XCUIApplication()
        app.launch()

        XCTAssertTrue(app.staticTexts["Pair with your PC"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts["Your received files will appear here."].exists)
        XCTAssertFalse(app.textFields["Search received files"].exists)
        XCTAssertFalse(app.buttons["Connection settings"].exists)
        let screenshot = XCTAttachment(screenshot: app.screenshot())
        screenshot.name = "Relay pairing screen"
        screenshot.lifetime = .keepAlways
        add(screenshot)

        app.buttons["Scan QR code"].tap()
        XCTAssertTrue(app.staticTexts["QR scanning needs camera access on an iPhone with A12 or newer."]
            .waitForExistence(timeout: 5))
    }
}
