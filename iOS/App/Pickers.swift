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
    let suggestedName = provider.suggestedName
    return try await stageUploadFile(from: provider, type: type.identifier, in: folder,
                                     missingFileMessage: "Photos couldn’t supply the selected item.") { source in
        if let name = suggestedName, !name.isEmpty, !name.contains("/"), !name.contains(":"), ![".", ".."].contains(name) {
            let ext = source.pathExtension
            return ext.isEmpty || name.lowercased().hasSuffix("." + ext.lowercased()) ? name : name + "." + ext
        }
        return source.lastPathComponent
    }
}
