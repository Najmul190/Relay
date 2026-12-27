import Foundation
import os

// A provider's file URL is valid only during its callback. Once a copy has
// begun, keep the staging directory alive until that callback finishes.
private final class ProviderRequest<Value: Sendable>: Sendable {
    private struct State: Sendable {
        var continuation: CheckedContinuation<Value, Error>?
        var progress: Progress?
        var handlingResult = false
        var cancelled = false
    }

    private let state = OSAllocatedUnfairLock(initialState: State())

    func install(_ continuation: CheckedContinuation<Value, Error>) -> Bool {
        let installed = state.withLock { value in
            guard !value.cancelled else { return false }
            value.continuation = continuation
            return true
        }
        if !installed { continuation.resume(throwing: CancellationError()) }
        return installed
    }

    func attach(_ progress: Progress) {
        let cancel = state.withLock { value in
            if !value.handlingResult && value.continuation != nil { value.progress = progress }
            return value.cancelled && !value.handlingResult
        }
        if cancel { progress.cancel() }
    }

    func beginResult() -> Bool {
        state.withLock { value in
            guard !value.cancelled, !value.handlingResult, value.continuation != nil else { return false }
            value.handlingResult = true
            value.progress = nil
            return true
        }
    }

    func finish(_ result: Result<Value, Error>) {
        let (continuation, cancelled) = state.withLock { value in
            let continuation = value.continuation
            value.continuation = nil
            value.handlingResult = false
            return (continuation, value.cancelled)
        }
        continuation?.resume(with: cancelled ? .failure(CancellationError()) : result)
    }

    func cancel() {
        let (continuation, progress) = state.withLock { value -> (CheckedContinuation<Value, Error>?, Progress?) in
            value.cancelled = true
            if value.handlingResult { return (nil, nil) }
            let waiting = (value.continuation, value.progress)
            value.continuation = nil
            value.progress = nil
            return waiting
        }
        continuation?.resume(throwing: CancellationError())
        progress?.cancel()
    }
}

private func waitForProvider<Value: Sendable>(_ start: (ProviderRequest<Value>) -> Void) async throws -> Value {
    let request = ProviderRequest<Value>()
    let result: Value = try await withTaskCancellationHandler {
        try Task.checkCancellation()
        return try await withCheckedThrowingContinuation { continuation in
            guard request.install(continuation) else { return }
            start(request)
        }
    } onCancel: {
        request.cancel()
    }
    try Task.checkCancellation()
    return result
}

func stageUploadFile(from provider: NSItemProvider, type: String, in directory: URL, missingFileMessage: String,
                     filename: @escaping @Sendable (URL) -> String) async throws -> URL {
    try await waitForProvider { request in
        let progress = provider.loadFileRepresentation(forTypeIdentifier: type) { source, error in
            guard request.beginResult() else { return }
            request.finish(Result {
                guard let source else { throw error ?? Failure(missingFileMessage) }
                let destination = directory.appendingPathComponent(filename(source))
                try FileManager.default.copyItem(at: source, to: destination)
                return destination
            })
        }
        request.attach(progress)
    }
}

func loadUploadValue<Value: Sendable>(from provider: NSItemProvider, type: String, as _: Value.Type) async throws -> Value? {
    try await waitForProvider { request in
        provider.loadItem(forTypeIdentifier: type, options: nil) { value, error in
            guard request.beginResult() else { return }
            if let error {
                request.finish(.failure(error))
            } else {
                request.finish(.success(value as? Value))
            }
        }
    }
}
