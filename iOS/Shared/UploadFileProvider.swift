import Foundation
import os

// A provider's file URL is valid only during its callback. Once a copy has
// begun, keep the staging directory alive until that callback finishes.
private final class FileProviderRequest: Sendable {
    private struct State: Sendable {
        var continuation: CheckedContinuation<URL, Error>?
        var progress: Progress?
        var copying = false
        var cancelled = false
    }

    private let state = OSAllocatedUnfairLock(initialState: State())

    func install(_ continuation: CheckedContinuation<URL, Error>) -> Bool {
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
            if !value.copying && value.continuation != nil { value.progress = progress }
            return value.cancelled && !value.copying
        }
        if cancel { progress.cancel() }
    }

    func beginCopy() -> Bool {
        state.withLock { value in
            guard !value.cancelled, !value.copying, value.continuation != nil else { return false }
            value.copying = true
            value.progress = nil
            return true
        }
    }

    func finishCopy(_ result: Result<URL, Error>) {
        let (continuation, cancelled) = state.withLock { value in
            let continuation = value.continuation
            value.continuation = nil
            value.copying = false
            return (continuation, value.cancelled)
        }
        continuation?.resume(with: cancelled ? .failure(CancellationError()) : result)
    }

    func cancel() {
        let (continuation, progress) = state.withLock { value -> (CheckedContinuation<URL, Error>?, Progress?) in
            value.cancelled = true
            if value.copying { return (nil, nil) }
            let waiting = (value.continuation, value.progress)
            value.continuation = nil
            value.progress = nil
            return waiting
        }
        continuation?.resume(throwing: CancellationError())
        progress?.cancel()
    }
}

func stageUploadFile(from provider: NSItemProvider, type: String, in directory: URL, missingFileMessage: String,
                     filename: @escaping @Sendable (URL) -> String) async throws -> URL {
    let request = FileProviderRequest()
    let result: URL = try await withTaskCancellationHandler {
        try Task.checkCancellation()
        return try await withCheckedThrowingContinuation { continuation in
            guard request.install(continuation) else { return }
            let progress = provider.loadFileRepresentation(forTypeIdentifier: type) { source, error in
                guard request.beginCopy() else { return }
                request.finishCopy(Result {
                    guard let source else { throw error ?? Failure(missingFileMessage) }
                    let destination = directory.appendingPathComponent(filename(source))
                    try FileManager.default.copyItem(at: source, to: destination)
                    return destination
                })
            }
            request.attach(progress)
        }
    } onCancel: {
        request.cancel()
    }
    try Task.checkCancellation()
    return result
}
