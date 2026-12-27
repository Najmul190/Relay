import XCTest
@testable import Relay

final class ForegroundPickupTests: XCTestCase {
    func testTransientInactivityDoesNotScheduleAnotherPickup() {
        var pickup = ForegroundPickup()
        XCTAssertEqual(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: true), .check)
        XCTAssertNil(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: true))
        XCTAssertFalse(pickup.takeDeferredCheck())

        pickup.enteredBackground()
        XCTAssertEqual(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: true), .check)
    }

    func testDeferredPickupWaitsForARealForegroundReturnAndRunsOnce() {
        var pickup = ForegroundPickup()
        XCTAssertNil(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: false))
        pickup.enteredBackground()
        // Readiness may update before the scene's activation handler does.
        XCTAssertFalse(pickup.takeDeferredCheck())
        XCTAssertEqual(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: true), .checkKeepingStatus)
        XCTAssertFalse(pickup.takeDeferredCheck())

        pickup.enteredBackground()
        XCTAssertNil(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: false))
        XCTAssertTrue(pickup.takeDeferredCheck())
        XCTAssertFalse(pickup.takeDeferredCheck())
    }

    func testForegroundingDuringAnActivePickupDoesNotLeaveARetryBehind() {
        var pickup = ForegroundPickup()
        XCTAssertNil(pickup.becameActive(hasPairing: true, alreadyChecking: true, ready: false))
        XCTAssertFalse(pickup.takeDeferredCheck())
        XCTAssertNil(pickup.becameActive(hasPairing: true, alreadyChecking: false, ready: true))
    }
}
