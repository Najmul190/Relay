import SwiftUI
import QuickLook
import Photos
import ImageIO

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

enum MessageStore {
    private static let fileDateFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        return formatter
    }()

    private static func fileURL() throws -> URL {
        let dir = try FileManager.default.url(for: .applicationSupportDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
        RelayFilename.excludeFromBackup(dir)
        return dir.appendingPathComponent("messages.json")
    }

    static func load() -> [ReceivedMessage] {
        guard let url = try? fileURL(),
              let data = try? Data(contentsOf: url),
              let list = try? JSONDecoder().decode([ReceivedMessage].self, from: data) else {
            return []
        }
        return list
    }

    static func save(_ messages: [ReceivedMessage]) {
        guard let url = try? fileURL(),
              let data = try? JSONEncoder().encode(Array(messages.prefix(30))) else { return }
        try? data.write(to: url, options: [.atomic])
        RelayFilename.excludeFromBackup(url)
    }

    static func saveAsTextFile(_ message: ReceivedMessage) throws -> URL {
        let docs = try FileManager.default.url(for: .documentDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
        let baseName = "Message-\(fileDateFormatter.string(from: message.receivedAt)).txt"
        var dest = docs.appendingPathComponent(baseName)
        if FileManager.default.fileExists(atPath: dest.path) {
            dest = docs.appendingPathComponent(String(message.id.prefix(8)) + "-" + baseName)
        }
        try message.text.write(to: dest, atomically: true, encoding: .utf8)
        return dest
    }

    static func extractLink(from text: String) -> URL? {
        RelayFilename.extractLink(from: text)
    }
}

// Fast ImageIO downsampled thumbnail view so large photos never decode full-res bitmaps in lists.
struct ThumbnailView: View {
    let url: URL
    @State private var image: UIImage? = nil

    var body: some View {
        Group {
            if let image {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFill()
            } else {
                Image(systemName: "photo")
                    .font(.system(size: 16))
                    .foregroundStyle(RelayTheme.secondaryText)
            }
        }
        .frame(width: 40, height: 40)
        .background(RelayTheme.canvas)
        .overlay(
            RoundedRectangle(cornerRadius: 7)
                .stroke(RelayTheme.hairline, lineWidth: 1)
        )
        .clipShape(RoundedRectangle(cornerRadius: 7))
        .task(id: url) {
            image = await Task.detached(priority: .utility) {
                let opts: [CFString: Any] = [
                    kCGImageSourceCreateThumbnailFromImageAlways: true,
                    kCGImageSourceShouldCacheImmediately: true,
                    kCGImageSourceCreateThumbnailWithTransform: true,
                    kCGImageSourceThumbnailMaxPixelSize: 120
                ]
                guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
                      let cgImage = CGImageSourceCreateThumbnailAtIndex(source, 0, opts as CFDictionary) else {
                    return nil
                }
                return UIImage(cgImage: cgImage)
            }.value
        }
    }
}

struct MessageSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openURL) private var openURL
    let message: ReceivedMessage
    let onSavedAsFile: (ReceivedMessage, String) -> Void

    @State private var copied = false
    @State private var savedName: String? = nil
    @State private var errorMessage: String? = nil

    var linkURL: URL? { MessageStore.extractLink(from: message.text) }

    var body: some View {
        ZStack {
            RelayTheme.canvas.ignoresSafeArea()
            VStack(spacing: 18) {
                Spacer(minLength: 12)

                VStack(spacing: 4) {
                    Text("PC")
                        .font(.system(size: 24, weight: .semibold))
                        .foregroundStyle(RelayTheme.primaryText)
                    Text("sent you a message · \(message.receivedAt.formatted(date: .omitted, time: .shortened))")
                        .font(.subheadline)
                        .foregroundStyle(RelayTheme.secondaryText)
                }

                ScrollView {
                    Text(message.text)
                        .font(.body)
                        .foregroundStyle(RelayTheme.primaryText)
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(maxHeight: 280)
                .padding(16)
                .background(RelayTheme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: 14)
                        .stroke(RelayTheme.hairline, lineWidth: 1)
                )
                .clipShape(RoundedRectangle(cornerRadius: 14))

                if let savedName {
                    Text("Saved to Files as \(savedName).")
                        .font(.footnote)
                        .foregroundStyle(RelayTheme.accentSignal)
                } else if let errorMessage {
                    Text(errorMessage)
                        .font(.footnote)
                        .foregroundStyle(RelayTheme.destructive)
                }

                VStack(spacing: 10) {
                    HStack(spacing: 10) {
                        Button {
                            UIPasteboard.general.string = message.text
                            copied = true
                        } label: {
                            HStack(spacing: 6) {
                                Image(systemName: copied ? "checkmark" : "doc.on.doc")
                                Text(copied ? "Copied" : "Copy")
                            }
                            .font(.body.weight(.semibold))
                            .foregroundStyle(.white)
                            .frame(maxWidth: .infinity, minHeight: 48)
                            .background(RelayTheme.accent)
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                        }

                        if let link = linkURL {
                            Button {
                                openURL(link)
                            } label: {
                                HStack(spacing: 6) {
                                    Image(systemName: "arrow.up.right")
                                    Text("Open link")
                                }
                                .font(.subheadline.weight(.medium))
                                .foregroundStyle(RelayTheme.primaryText)
                                .frame(maxWidth: .infinity, minHeight: 48)
                                .background(RelayTheme.elevated)
                                .overlay(
                                    RoundedRectangle(cornerRadius: 10)
                                        .stroke(RelayTheme.controlBorder, lineWidth: 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 10))
                            }
                        }
                    }

                    if savedName == nil {
                        Button {
                            do {
                                let url = try MessageStore.saveAsTextFile(message)
                                savedName = url.lastPathComponent
                                onSavedAsFile(message, url.lastPathComponent)
                            } catch {
                                errorMessage = error.localizedDescription
                            }
                        } label: {
                            Text("Save as .txt")
                                .font(.subheadline.weight(.medium))
                                .foregroundStyle(RelayTheme.primaryText)
                                .frame(maxWidth: .infinity, minHeight: 46)
                                .background(RelayTheme.surface)
                                .overlay(
                                    RoundedRectangle(cornerRadius: 10)
                                        .stroke(RelayTheme.hairline, lineWidth: 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 10))
                        }
                    }
                }

                Spacer(minLength: 8)

                Button {
                    dismiss()
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "xmark")
                        Text("Close")
                    }
                    .font(.subheadline.weight(.medium))
                    .foregroundStyle(RelayTheme.secondaryText)
                    .frame(minHeight: 44)
                }
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 20)
        }
        .onAppear {
            savedName = message.savedFileName
        }
    }
}

struct TextViewerSheet: View {
    private static let maxPreviewBytes = 512 * 1024
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openURL) private var openURL
    let file: ReceivedFile
    @State private var content: String = ""
    @State private var truncated = false
    @State private var loading = true
    @State private var copied = false

    var body: some View {
        NavigationStack {
            ZStack {
                RelayTheme.canvas.ignoresSafeArea()
                VStack(spacing: 0) {
                    if truncated {
                        Text("Showing the first 512 KB. Use Share to open the full file.")
                            .font(.caption)
                            .foregroundStyle(RelayTheme.secondaryText)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .padding(.horizontal, 18)
                            .padding(.vertical, 8)
                            .background(RelayTheme.surface)
                    }

                    ScrollView {
                        if loading {
                            ProgressView()
                                .tint(RelayTheme.accentSignal)
                                .frame(maxWidth: .infinity, minHeight: 160)
                        } else {
                            Text(content.isEmpty ? "Empty file." : content)
                                .font(.body)
                                .foregroundStyle(content.isEmpty ? RelayTheme.mutedText : RelayTheme.primaryText)
                                .textSelection(.enabled)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(18)
                        }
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
                                Text(copied ? "Copied" : truncated ? "Copy preview" : "Copy all")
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
                        .disabled(loading)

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
            .task(id: file.url) {
                let url = file.url
                let size = file.size
                let result = await Task.detached(priority: .userInitiated) { () -> (String, Bool) in
                    let isTrunc = size > Int64(Self.maxPreviewBytes)
                    guard let handle = try? FileHandle(forReadingFrom: url) else {
                        return ("Could not open file.", false)
                    }
                    defer { try? handle.close() }
                    let data = (try? handle.read(upToCount: Self.maxPreviewBytes)) ?? Data()
                    let text = String(decoding: data, as: UTF8.self)
                    return (text, isTrunc)
                }.value
                content = result.0
                truncated = result.1
                loading = false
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
