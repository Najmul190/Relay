struct ForegroundPickup {
    enum Action: Equatable {
        case check
        case checkKeepingStatus
    }

    private var awaitingActivation = true
    private var deferred = false

    mutating func enteredBackground() {
        awaitingActivation = true
    }

    mutating func becameActive(hasPairing: Bool, alreadyChecking: Bool, ready: Bool) -> Action? {
        guard awaitingActivation else { return nil }
        awaitingActivation = false
        guard hasPairing && !alreadyChecking else {
            deferred = false
            return nil
        }
        guard ready else {
            deferred = true
            return nil
        }
        let action: Action = deferred ? .checkKeepingStatus : .check
        deferred = false
        return action
    }

    mutating func takeDeferredCheck() -> Bool {
        guard deferred && !awaitingActivation else { return false }
        deferred = false
        return true
    }

    mutating func clearDeferredCheck() {
        deferred = false
    }
}
