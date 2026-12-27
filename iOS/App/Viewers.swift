import SwiftUI
import QuickLook
import Photos

enum PhotosSaver {
    private static let imageExtensions: Set<String> = ["jpg", "jpeg", "png", "heic", "heif", "webp", "gif", "bmp", "tiff"]
    private static let videoExtensions: Set<String> = ["mp4", "mov", "m4v"]

    static func isImage(_ url: URL) -> Bool {
        imageExtensions.contains(url.pathExtension.lowercased())
    }

    static func isVideo(_ url: URL) -> Bool {
        videoExtensions.contains(url.pathExtension.lowercased())
    }

    static func isMedia(_ url: URL) -> Bool {
        isImage(url) || isVideo(url)
    }

    static func saveToPhotos(_ urls: [URL]) async -> (saved: Int, denied: Bool) {
        let media = urls.filter { isMedia($0) }
        guard !media.isEmpty else { return (0, false) }

        let status = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
        guard status == .authorized || status == .limited else {
            return (0, true)
        }

        var count = 0
        for url in media {
            do {
                try await PHPhotoLibrary.shared().performChanges {
                    if isImage(url) {
                        PHAssetChangeRequest.creationRequestForAssetFromImage(atFileURL: url)
                    } else if isVideo(url) {
                        PHAssetChangeRequest.creationRequestForAssetFromVideo(atFileURL: url)
                    }
                }
                count += 1
            } catch {
                // Skip unsupported image/video codecs without failing collection.
            }
        }
        return (count, false)
    }
}

struct TextViewerSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openURL) private var openURL
    let file: ReceivedFile
    @State private var content: String = ""
    @State private var copied = false

    var body: some View {
        NavigationStack {
            ZStack {
                RelayTheme.canvas.ignoresSafeArea()
                VStack(spacing: 0) {
                    ScrollView {
                        Text(content.isEmpty ? "Empty file." : content)
                            .font(.body)
                            .foregroundStyle(content.isEmpty ? RelayTheme.mutedText : RelayTheme.primaryText)
                            .textSelection(.enabled)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .padding(18)
                    }

                    Rectangle()
                        .fill(RelayTheme.hairline)
                        .frame(height: 1)

                    HStack(spacing: 10) {
                        if let link = file.linkURL {
                            Button {
                                openURL(link)
                            } label: {
                                HStack(spacing: 6) {
                                    Image(systemName: "arrow.up.right")
                                    Text("Open link")
                                }
                                .font(.subheadline.weight(.semibold))
                                .foregroundStyle(.white)
                                .frame(maxWidth: .infinity, minHeight: 46)
                                .background(RelayTheme.accent)
                                .clipShape(RoundedRectangle(cornerRadius: 10))
                            }
                        }

                        Button {
                            UIPasteboard.general.string = content
                            copied = true
                        } label: {
                            HStack(spacing: 6) {
                                Image(systemName: copied ? "checkmark" : "doc.on.doc")
                                Text(copied ? "Copied" : "Copy all")
                            }
                            .font(.subheadline.weight(.medium))
                            .foregroundStyle(RelayTheme.primaryText)
                            .frame(maxWidth: .infinity, minHeight: 46)
                            .background(RelayTheme.elevated)
                            .overlay(
                                RoundedRectangle(cornerRadius: 10)
                                    .stroke(RelayTheme.controlBorder, lineWidth: 1)
                            )
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                        }

                        ShareLink(item: file.url) {
                            Image(systemName: "square.and.arrow.up")
                                .font(.system(size: 16, weight: .medium))
                                .foregroundStyle(RelayTheme.primaryText)
                                .frame(width: 46, height: 46)
                                .background(RelayTheme.elevated)
                                .overlay(
                                    RoundedRectangle(cornerRadius: 10)
                                        .stroke(RelayTheme.controlBorder, lineWidth: 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 10))
                        }
                        .accessibilityLabel("Share \(file.name)")
                    }
                    .padding(16)
                    .background(RelayTheme.surface)
                }
            }
            .navigationTitle(file.name)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button("Done") { dismiss() }
                        .foregroundStyle(RelayTheme.primaryText)
                }
            }
            .onAppear {
                content = (try? String(contentsOf: file.url, encoding: .utf8)) ?? "Could not read file as UTF-8 text."
            }
        }
    }
}

struct QuickLookSheet: View {
    @Environment(\.dismiss) private var dismiss
    let file: ReceivedFile
    @State private var saveStatus: String? = nil

    var body: some View {
        NavigationStack {
            ZStack {
                RelayTheme.canvas.ignoresSafeArea()
                VStack(spacing: 0) {
                    QuickLookControllerView(url: file.url)
                        .ignoresSafeArea(edges: .bottom)

                    if let saveStatus {
                        Text(saveStatus)
                            .font(.footnote)
                            .foregroundStyle(RelayTheme.accentSignal)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 10)
                            .background(RelayTheme.surface)
                    }
                }
            }
            .navigationTitle(file.name)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                if PhotosSaver.isMedia(file.url) {
                    ToolbarItem(placement: .topBarLeading) {
                        Button("Save to Photos") {
                            Task {
                                let result = await PhotosSaver.saveToPhotos([file.url])
                                saveStatus = result.denied
                                    ? "Allow Photos access in iOS Settings to save."
                                    : result.saved > 0 ? "Saved to Photos." : "Could not save this format to Photos."
                            }
                        }
                        .foregroundStyle(RelayTheme.accentSignal)
                    }
                }
                ToolbarItem(placement: .topBarTrailing) {
                    Button("Done") { dismiss() }
                        .foregroundStyle(RelayTheme.primaryText)
                }
            }
        }
    }
}

struct QuickLookControllerView: UIViewControllerRepresentable {
    let url: URL

    final class Coordinator: NSObject, QLPreviewControllerDataSource {
        let url: URL
        init(url: URL) { self.url = url }
        func numberOfPreviewItems(in controller: QLPreviewController) -> Int { 1 }
        func previewController(_ controller: QLPreviewController, previewItemAt index: Int) -> QLPreviewItem {
            url as NSURL
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(url: url) }

    func makeUIViewController(context: Context) -> QLPreviewController {
        let controller = QLPreviewController()
        controller.overrideUserInterfaceStyle = .dark
        controller.dataSource = context.coordinator
        return controller
    }

    func updateUIViewController(_ uiViewController: QLPreviewController, context: Context) {}
}
