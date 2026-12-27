import SwiftUI
import UniformTypeIdentifiers
import PhotosUI

// Use import mode so the file provider hands us a temporary, readable copy.
struct FilePicker: UIViewControllerRepresentable {
    let finish: ([URL]) -> Void
    final class Coordinator: NSObject, UIDocumentPickerDelegate {
        let finish: ([URL]) -> Void
        init(_ finish: @escaping ([URL]) -> Void) { self.finish = finish }
        func documentPicker(_ controller: UIDocumentPickerViewController, didPickDocumentsAt urls: [URL]) {
            finish(urls)
        }
        func documentPickerWasCancelled(_ controller: UIDocumentPickerViewController) { finish([]) }
    }
    func makeCoordinator() -> Coordinator { Coordinator(finish) }
    func makeUIViewController(context: Context) -> UIDocumentPickerViewController {
        let picker = UIDocumentPickerViewController(forOpeningContentTypes: [.data], asCopy: true)
        picker.allowsMultipleSelection = true
        picker.delegate = context.coordinator
        return picker
    }
    func updateUIViewController(_ controller: UIDocumentPickerViewController, context: Context) {}
}

struct MediaPicker: UIViewControllerRepresentable {
    let finish: ([NSItemProvider]) -> Void
    final class Coordinator: NSObject, PHPickerViewControllerDelegate {
        let finish: ([NSItemProvider]) -> Void
        init(_ finish: @escaping ([NSItemProvider]) -> Void) { self.finish = finish }
        func picker(_ picker: PHPickerViewController, didFinishPicking results: [PHPickerResult]) {
            finish(results.map(\.itemProvider))
        }
    }
    func makeCoordinator() -> Coordinator { Coordinator(finish) }
    func makeUIViewController(context: Context) -> PHPickerViewController {
        var config = PHPickerConfiguration()
        config.filter = .any(of: [.images, .videos])
        config.selectionLimit = 0
        config.preferredAssetRepresentationMode = .current
        let picker = PHPickerViewController(configuration: config)
        picker.delegate = context.coordinator
        return picker
    }
    func updateUIViewController(_ controller: PHPickerViewController, context: Context) {}
}

// A provider's URL expires as soon as its callback returns. Keep just one file
// at a time, and never load an entire movie into memory.
func stageMedia(_ provider: NSItemProvider, in folder: URL) async throws -> URL {
    guard let type = provider.registeredContentTypes.first(where: {
        $0.conforms(to: .image) || $0.conforms(to: .movie)
    }) else { throw Failure("This photo or video format isn't available. Try Send files.") }
    return try await withCheckedThrowingContinuation { continuation in
        provider.loadFileRepresentation(forTypeIdentifier: type.identifier) { source, error in
            do {
                guard let source else { throw error ?? Failure("Photos couldn’t supply the selected item.") }
                var name = source.lastPathComponent
                if let suggestion = provider.suggestedName, !suggestion.isEmpty,
                   !suggestion.contains("/"), !suggestion.contains(":"), ![".", ".."].contains(suggestion) {
                    let ext = source.pathExtension
                    name = ext.isEmpty || suggestion.lowercased().hasSuffix("." + ext.lowercased()) ? suggestion : suggestion + "." + ext
                }
                let safeName = RelayFilename.sanitizeForWindows(name, fallback: "Media." + (source.pathExtension.isEmpty ? "dat" : source.pathExtension))
                let dest = folder.appendingPathComponent(safeName)
                try FileManager.default.copyItem(at: source, to: dest)
                continuation.resume(returning: dest)
            } catch { continuation.resume(throwing: error) }
        }
    }
}
