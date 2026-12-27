import SwiftUI
import VisionKit
import Vision
import UniformTypeIdentifiers

@main struct RelayApp: App {
    var body: some Scene {
        WindowGroup {
            Home()
                .preferredColorScheme(.dark)
        }
    }
}

struct ReceivedFile: Identifiable, Hashable {
    let url: URL
    let name: String
    let size: Int64
    let date: Date
    let linkURL: URL?
    let textPreview: String?
    var id: URL { url }
    var isText: Bool {
        ["txt", "md", "json", "log", "csv", "xml"].contains(url.pathExtension.lowercased())
    }
}

struct Home: View {
    @Environment(\.scenePhase) var phase
    @Environment(\.openURL) private var openURL
    @AppStorage("autoSavePhotos") private var autoSavePhotos = true
    @State private var host = (try? Peer.load().host) ?? ""
    @State private var scanning = false
    @State private var showingSettings = false
    @State private var confirmingClearAll = false
    @State private var viewingFile: ReceivedFile? = nil
    @State private var viewingMessage: ReceivedMessage? = nil
    @State private var messages: [ReceivedMessage] = MessageStore.load()
    @State private var searchQuery = ""
    @State private var draftNote = ""
    enum Picker: String, Identifiable {
        case files, photos
        var id: String { rawValue }
    }
    @State private var picker: Picker?
    @State private var busy = false
    @State private var progressFraction: Double? = nil
    @State private var statusText = ""
    @State private var isError = false
    @State private var files: [ReceivedFile] = []

    var docs: URL { FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0] }
    var isPaired: Bool { !host.isEmpty }

    var filteredFiles: [ReceivedFile] {
        let query = searchQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        if query.isEmpty { return files }
        return files.filter { $0.name.localizedCaseInsensitiveContains(query) }
    }

    static func inspectText(from url: URL, size: Int64) -> (link: URL?, preview: String?) {
        let ext = url.pathExtension.lowercased()
        guard ["txt", "md", "json", "log", "csv", "xml"].contains(ext), size > 0, size <= 256 * 1024 else {
            return (nil, nil)
        }
        guard let raw = try? String(contentsOf: url, encoding: .utf8) else { return (nil, nil) }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return (nil, nil) }

        var link: URL? = nil
        if trimmed.count <= 2048,
           trimmed.rangeOfCharacter(from: .whitespacesAndNewlines) == nil,
           let parsed = URL(string: trimmed),
           let scheme = parsed.scheme?.lowercased(),
           (scheme == "http" || scheme == "https"),
           parsed.host != nil {
            link = parsed
        }
        let firstLine = trimmed.split(whereSeparator: \.isNewline).first.map(String.init) ?? trimmed
        let snippet = firstLine.count > 90 ? String(firstLine.prefix(90)) + "…" : firstLine
        return (link, snippet)
    }

    func refresh() {
        let urls = (try? FileManager.default.contentsOfDirectory(
            at: docs,
            includingPropertiesForKeys: [.creationDateKey, .fileSizeKey],
            options: .skipsHiddenFiles
        )) ?? []
        files = urls.compactMap { url in
            let values = try? url.resourceValues(forKeys: [.creationDateKey, .fileSizeKey])
            let size = Int64(values?.fileSize ?? 0)
            let inspected = Self.inspectText(from: url, size: size)
            return ReceivedFile(
                url: url,
                name: url.lastPathComponent,
                size: size,
                date: values?.creationDate ?? .distantPast,
                linkURL: inspected.link,
                textPreview: inspected.preview
            )
        }.sorted { $0.date > $1.date }
    }

    func run(_ action: @escaping () async throws -> String) {
        guard !busy else { return }
        busy = true
        isError = false
        progressFraction = nil
        statusText = "Connecting…"
        Task { @MainActor in
            defer {
                busy = false
                progressFraction = nil
                refresh()
            }
            do {
                statusText = try await action()
                isError = false
            } catch {
                statusText = error.localizedDescription
                isError = true
            }
        }
    }

    func updateProgress(_ label: String, _ fraction: Double?) {
        Task { @MainActor in
            statusText = label
            progressFraction = fraction
        }
    }

    func sendFiles(_ urls: [URL]) {
        picker = nil
        guard !urls.isEmpty else { return }
        run {
            let client = try Transfer(Peer.load())
            for (index, url) in urls.enumerated() {
                updateProgress("Preparing file \(index + 1) of \(urls.count)…", nil)
                guard try url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile == true else {
                    throw Failure("Select a file. For folders, use Compress in Files first.")
                }
                try await client.send(url, progress: updateProgress)
            }
            return urls.count == 1 ? "Sent \(urls[0].lastPathComponent) to PC." : "Sent \(urls.count) files to PC."
        }
    }

    func sendMedia(_ providers: [NSItemProvider]) {
        picker = nil
        guard !providers.isEmpty else { return }
        run {
            let client = try Transfer(Peer.load())
            for (index, provider) in providers.enumerated() {
                updateProgress("Importing \(index + 1) of \(providers.count) from Photos…", nil)
                let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
                defer { try? FileManager.default.removeItem(at: dir) }
                let file = try await stageMedia(provider, in: dir)
                try await client.send(file, progress: updateProgress)
            }
            return providers.count == 1 ? "Sent 1 item to PC." : "Sent \(providers.count) items to PC."
        }
    }

    func sendTextContent(_ text: String, prefix: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            statusText = "Type text or copy something first."
            isError = true
            return
        }
        let formatter = DateFormatter()
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        let isUrl = trimmed.rangeOfCharacter(from: .whitespacesAndNewlines) == nil &&
            URL(string: trimmed).flatMap({ $0.scheme?.lowercased() }).map({ $0 == "http" || $0 == "https" }) == true
        let fileName = prefix == "Clipboard" ? "Clipboard.txt" : "\(isUrl ? "Link" : prefix)-\(formatter.string(from: Date())).txt"
        run {
            let client = try Transfer(Peer.load())
            let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            defer { try? FileManager.default.removeItem(at: dir) }
            let file = dir.appendingPathComponent(fileName)
            try trimmed.write(to: file, atomically: true, encoding: .utf8)
            try await client.send(file, kind: "text", progress: updateProgress)
            return "Sent message to PC."
        }
    }

    func sendNote() {
        let text = draftNote
        draftNote = ""
        sendTextContent(text, prefix: "Note")
    }

    func sendClipboard() {
        guard let text = UIPasteboard.general.string, !text.isEmpty else {
            statusText = "Copy text or a link first."
            isError = true
            return
        }
        sendTextContent(text, prefix: "Clipboard")
    }

    func collect(silentIfEmpty: Bool = false) {
        guard picker == nil && !scanning && !busy else { return }
        refresh()
        guard isPaired else { return }
        let shouldAutoSave = autoSavePhotos
        run {
            let result = try await Transfer(Peer.load()).collect(progress: updateProgress)
            let fileCount = result.files.count
            let msgCount = result.messages.count
            if fileCount == 0 && msgCount == 0 {
                return silentIfEmpty ? "" : "Up to date. No new items waiting on PC."
            }

            if !result.messages.isEmpty {
                await MainActor.run {
                    messages = result.messages.reversed() + messages
                    MessageStore.save(messages)
                    viewingMessage = result.messages.last
                }
            }

            var photoSuffix = ""
            if shouldAutoSave && !result.files.isEmpty {
                let photoResult = await PhotosSaver.saveToPhotos(result.files)
                if photoResult.saved > 0 {
                    photoSuffix = " (\(photoResult.saved) added to Photos)"
                } else if photoResult.denied {
                    photoSuffix = " (Photos access denied)"
                }
            }

            if fileCount == 0 {
                return msgCount == 1 ? "Received a message from PC." : "Received \(msgCount) messages from PC."
            }
            if msgCount > 0 {
                return "Saved \(fileCount) file\(fileCount == 1 ? "" : "s")\(photoSuffix) and \(msgCount) message\(msgCount == 1 ? "" : "s")."
            }
            if Peer.localOnly { return "Saved \(fileCount) in Relay\(photoSuffix). Tap a file to view it." }
            return "Saved \(fileCount) file\(fileCount == 1 ? "" : "s")\(photoSuffix)."
        }
    }

    func deleteFile(_ file: ReceivedFile) {
        do {
            try FileManager.default.removeItem(at: file.url)
            refresh()
        } catch {
            statusText = error.localizedDescription
            isError = true
        }
    }

    func clearAllReceived() {
        var removed = 0
        for file in files {
            if (try? FileManager.default.removeItem(at: file.url)) != nil {
                removed += 1
            }
        }
        searchQuery = ""
        refresh()
        if removed > 0 {
            statusText = "Removed \(removed) received files."
            isError = false
        }
    }

    var body: some View {
        ZStack {
            RelayTheme.canvas.ignoresSafeArea()
            ScrollView {
                VStack(alignment: .leading, spacing: 20) {
                    headerView

                    if busy || !statusText.isEmpty {
                        statusBanner
                    }

                    if !isPaired {
                        pairingCard
                    } else {
                        sendCard
                        if !messages.isEmpty {
                            messagesSection
                        }
                        receivedSection
                    }
                }
                .padding(.horizontal, 18)
                .padding(.top, 12)
                .padding(.bottom, 32)
            }
            .scrollDismissesKeyboard(.interactively)
            .refreshable {
                if isPaired && !busy {
                    collect()
                }
            }
        }
        .onAppear {
            refresh()
            if isPaired { collect(silentIfEmpty: true) }
        }
        .onChange(of: phase) { _, state in
            if state == .active {
                refresh()
                if isPaired { collect(silentIfEmpty: true) }
            }
        }
        .confirmationDialog(
            "Delete all \(files.count) received files from Relay?",
            isPresented: $confirmingClearAll,
            titleVisibility: .visible
        ) {
            Button("Delete all", role: .destructive) { clearAllReceived() }
            Button("Cancel", role: .cancel) {}
        }
        .sheet(item: $viewingMessage) { msg in
            MessageSheet(message: msg) { updated, fileName in
                if let idx = messages.firstIndex(where: { $0.id == updated.id }) {
                    messages[idx].savedFileName = fileName
                    MessageStore.save(messages)
                }
                refresh()
            }
            .preferredColorScheme(.dark)
        }
        .sheet(item: $viewingFile) { file in
            Group {
                if file.isText {
                    TextViewerSheet(file: file)
                } else {
                    QuickLookSheet(file: file)
                }
            }
            .preferredColorScheme(.dark)
        }
        .sheet(isPresented: $scanning) {
            ScannerSheet(
                onFound: { json in
                    scanning = false
                    run {
                        try await Transfer.pair(json)
                        host = try Peer.load().host
                        return "Paired with \(host)."
                    }
                },
                onCancel: { scanning = false }
            )
            .preferredColorScheme(.dark)
        }
        .sheet(isPresented: $showingSettings) {
            SettingsSheet(
                host: $host,
                autoSavePhotos: $autoSavePhotos,
                onSaved: {
                    showingSettings = false
                    collect()
                },
                onRemoved: {
                    showingSettings = false
                    statusText = "Choose Forget iPhone on Windows before pairing again."
                    isError = false
                }
            )
            .preferredColorScheme(.dark)
        }
        .sheet(item: $picker) { selection in
            switch selection {
            case .files: FilePicker(finish: sendFiles)
            case .photos: MediaPicker(finish: sendMedia)
            }
        }
    }

    private var headerView: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 6) {
                Text(Peer.localOnly ? "Relay · Local" : "Relay")
                    .font(.system(size: 26, weight: .semibold))
                    .foregroundStyle(RelayTheme.primaryText)

                HStack(spacing: 7) {
                    Circle()
                        .fill(isPaired ? RelayTheme.accentSignal : RelayTheme.controlBorder)
                        .frame(width: 7, height: 7)
                    Text(isPaired ? host : "Not paired")
                        .font(.footnote.monospacedDigit())
                        .foregroundStyle(RelayTheme.secondaryText)
                }
                .padding(.horizontal, 9)
                .padding(.vertical, 4)
                .background(RelayTheme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: 6)
                        .stroke(RelayTheme.hairline, lineWidth: 1)
                )
                .clipShape(RoundedRectangle(cornerRadius: 6))
            }

            Spacer()

            if isPaired {
                Button {
                    showingSettings = true
                } label: {
                    Image(systemName: "gearshape")
                        .font(.system(size: 18, weight: .medium))
                        .foregroundStyle(RelayTheme.secondaryText)
                        .frame(width: 44, height: 44)
                        .background(RelayTheme.surface)
                        .overlay(
                            RoundedRectangle(cornerRadius: 10)
                                .stroke(RelayTheme.hairline, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 10))
                }
                .accessibilityLabel("Connection settings")
                .disabled(busy)
            }
        }
    }

    private var statusBanner: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 10) {
                if busy {
                    ProgressView()
                        .tint(RelayTheme.accentSignal)
                        .scaleEffect(0.85)
                } else if isError {
                    Image(systemName: "exclamationmark.circle")
                        .foregroundStyle(RelayTheme.destructive)
                } else {
                    Image(systemName: "checkmark.circle")
                        .foregroundStyle(RelayTheme.accentSignal)
                }

                Text(statusText)
                    .font(.subheadline.monospacedDigit())
                    .foregroundStyle(isError ? RelayTheme.destructive : RelayTheme.primaryText)
                    .fixedSize(horizontal: false, vertical: true)

                Spacer(minLength: 4)

                if !busy {
                    Button {
                        statusText = ""
                        isError = false
                    } label: {
                        Image(systemName: "xmark")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(RelayTheme.secondaryText)
                            .frame(width: 32, height: 32)
                    }
                    .accessibilityLabel("Dismiss status")
                }
            }

            if busy, let fraction = progressFraction {
                ProgressView(value: fraction)
                    .tint(RelayTheme.accentSignal)
            }
        }
        .padding(14)
        .background(isError ? RelayTheme.destructiveBg : RelayTheme.surface)
        .overlay(
            RoundedRectangle(cornerRadius: 12)
                .stroke(isError ? RelayTheme.destructiveBorder : RelayTheme.hairline, lineWidth: 1)
        )
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private var pairingCard: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text("Pair with your PC")
                    .font(.headline)
                    .foregroundStyle(RelayTheme.primaryText)
                Text("Open Relay on Windows to display your pairing code, then scan it here.")
                    .font(.subheadline)
                    .foregroundStyle(RelayTheme.secondaryText)
                    .fixedSize(horizontal: false, vertical: true)
            }

            if Peer.localOnly {
                Text("Allow Local Network for LiveContainer under iOS Settings → Privacy & Security → Local Network.")
                    .font(.footnote)
                    .foregroundStyle(RelayTheme.mutedText)
                    .padding(12)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(RelayTheme.canvas)
                    .overlay(
                        RoundedRectangle(cornerRadius: 8)
                            .stroke(RelayTheme.hairline, lineWidth: 1)
                    )
                    .clipShape(RoundedRectangle(cornerRadius: 8))
            }

            Button {
                if DataScannerViewController.isSupported && DataScannerViewController.isAvailable {
                    scanning = true
                } else {
                    statusText = "Camera scanning requires an iPhone with A12 or newer and camera access."
                    isError = true
                }
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: "qrcode.viewfinder")
                    Text("Scan pairing code")
                }
                .font(.body.weight(.semibold))
                .foregroundStyle(.white)
                .frame(maxWidth: .infinity, minHeight: 50)
                .background(RelayTheme.accent)
                .clipShape(RoundedRectangle(cornerRadius: 10))
            }
            .disabled(busy)
        }
        .padding(18)
        .background(RelayTheme.surface)
        .overlay(
            RoundedRectangle(cornerRadius: 14)
                .stroke(RelayTheme.hairline, lineWidth: 1)
        )
        .clipShape(RoundedRectangle(cornerRadius: 14))
    }

    private var sendCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Send to PC")
                .font(.headline)
                .foregroundStyle(RelayTheme.primaryText)

            Button {
                picker = .files
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: "arrow.up.doc")
                    Text("Send files")
                }
                .font(.body.weight(.semibold))
                .foregroundStyle(.white)
                .frame(maxWidth: .infinity, minHeight: 50)
                .background(RelayTheme.accent)
                .clipShape(RoundedRectangle(cornerRadius: 10))
            }
            .disabled(busy)
            .opacity(busy ? 0.5 : 1)

            HStack(spacing: 10) {
                Button {
                    picker = .photos
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "photo.on.rectangle")
                        Text("Photos")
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
                .disabled(busy)
                .opacity(busy ? 0.5 : 1)

                Button {
                    sendClipboard()
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "doc.on.clipboard")
                        Text("Clipboard")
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
                .disabled(busy)
                .opacity(busy ? 0.5 : 1)
            }

            Rectangle()
                .fill(RelayTheme.hairline)
                .frame(height: 1)
                .padding(.vertical, 2)

            VStack(alignment: .leading, spacing: 8) {
                Text("Quick note or link")
                    .font(.caption.weight(.medium))
                    .foregroundStyle(RelayTheme.secondaryText)

                HStack(alignment: .bottom, spacing: 8) {
                    TextField("Type a note or paste a link…", text: $draftNote, axis: .vertical)
                        .lineLimit(1...5)
                        .font(.subheadline)
                        .foregroundStyle(RelayTheme.primaryText)
                        .padding(.horizontal, 12)
                        .padding(.vertical, 10)
                        .background(RelayTheme.canvas)
                        .overlay(
                            RoundedRectangle(cornerRadius: 10)
                                .stroke(RelayTheme.controlBorder, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 10))

                    Button {
                        sendNote()
                    } label: {
                        Text("Send")
                            .font(.subheadline.weight(.semibold))
                            .foregroundStyle(.white)
                            .padding(.horizontal, 14)
                            .frame(minHeight: 44)
                            .background(draftNote.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || busy ? RelayTheme.elevated : RelayTheme.accent)
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                    }
                    .disabled(busy || draftNote.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }
        }
        .padding(18)
        .background(RelayTheme.surface)
        .overlay(
            RoundedRectangle(cornerRadius: 14)
                .stroke(RelayTheme.hairline, lineWidth: 1)
        )
        .clipShape(RoundedRectangle(cornerRadius: 14))
    }

    private var messagesSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Messages (\(messages.count))")
                .font(.headline)
                .foregroundStyle(RelayTheme.primaryText)

            VStack(spacing: 0) {
                ForEach(Array(messages.enumerated()), id: \.element.id) { index, msg in
                    messageRow(msg)
                    if index < messages.count - 1 {
                        Rectangle()
                            .fill(RelayTheme.hairline)
                            .frame(height: 1)
                            .padding(.leading, 16)
                    }
                }
            }
            .background(RelayTheme.surface)
            .overlay(
                RoundedRectangle(cornerRadius: 14)
                    .stroke(RelayTheme.hairline, lineWidth: 1)
            )
            .clipShape(RoundedRectangle(cornerRadius: 14))
        }
    }

    private func messageRow(_ msg: ReceivedMessage) -> some View {
        let link = MessageStore.extractLink(from: msg.text)
        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 12) {
                Button {
                    viewingMessage = msg
                } label: {
                    HStack(spacing: 12) {
                        Image(systemName: link != nil ? "link" : "text.bubble")
                            .font(.system(size: 16))
                            .foregroundStyle(RelayTheme.accentSignal)
                            .frame(width: 24)
                        VStack(alignment: .leading, spacing: 3) {
                            Text(msg.text)
                                .font(.subheadline.weight(.medium))
                                .foregroundStyle(RelayTheme.primaryText)
                                .lineLimit(2)
                            Text(msg.savedFileName != nil
                                 ? "\(msg.receivedAt.formatted(date: .abbreviated, time: .shortened)) · Saved as .txt"
                                 : msg.receivedAt.formatted(date: .abbreviated, time: .shortened))
                                .font(.caption.monospacedDigit())
                                .foregroundStyle(RelayTheme.mutedText)
                        }
                        Spacer(minLength: 4)
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                Button {
                    messages.removeAll { $0.id == msg.id }
                    MessageStore.save(messages)
                } label: {
                    Image(systemName: "trash")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundStyle(RelayTheme.mutedText)
                        .frame(width: 38, height: 40)
                }
                .accessibilityLabel("Dismiss message")
            }

            HStack(spacing: 8) {
                Button {
                    UIPasteboard.general.string = msg.text
                    statusText = "Copied message to clipboard."
                    isError = false
                } label: {
                    Text("Copy")
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(RelayTheme.primaryText)
                        .padding(.horizontal, 12)
                        .frame(minHeight: 36)
                        .background(RelayTheme.elevated)
                        .overlay(
                            RoundedRectangle(cornerRadius: 8)
                                .stroke(RelayTheme.hairline, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 8))
                }

                if let link {
                    Button {
                        openURL(link)
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "arrow.up.right")
                                .font(.caption2.weight(.semibold))
                            Text("Open link")
                        }
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(RelayTheme.accentSignal)
                        .padding(.horizontal, 12)
                        .frame(minHeight: 36)
                        .background(RelayTheme.elevated)
                        .overlay(
                            RoundedRectangle(cornerRadius: 8)
                                .stroke(RelayTheme.accent, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 8))
                    }
                }

                if msg.savedFileName == nil {
                    Button {
                        do {
                            let url = try MessageStore.saveAsTextFile(msg)
                            if let idx = messages.firstIndex(where: { $0.id == msg.id }) {
                                messages[idx].savedFileName = url.lastPathComponent
                                MessageStore.save(messages)
                            }
                            refresh()
                            statusText = "Saved as \(url.lastPathComponent)."
                            isError = false
                        } catch {
                            statusText = error.localizedDescription
                            isError = true
                        }
                    } label: {
                        Text("Save as .txt")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(RelayTheme.primaryText)
                            .padding(.horizontal, 12)
                            .frame(minHeight: 36)
                            .background(RelayTheme.elevated)
                            .overlay(
                                RoundedRectangle(cornerRadius: 8)
                                    .stroke(RelayTheme.hairline, lineWidth: 1)
                            )
                            .clipShape(RoundedRectangle(cornerRadius: 8))
                    }
                }
            }
            .padding(.leading, 36)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }

    private var receivedSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 12) {
                Text(files.isEmpty ? "Received" : "Received (\(files.count))")
                    .font(.headline)
                    .foregroundStyle(RelayTheme.primaryText)
                Spacer()
                if files.count > 1 {
                    Button {
                        confirmingClearAll = true
                    } label: {
                        Text("Clear all")
                            .font(.subheadline.weight(.medium))
                            .foregroundStyle(RelayTheme.mutedText)
                            .frame(minHeight: 44)
                    }
                    .disabled(busy)
                }
                Button {
                    collect()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "arrow.down.circle")
                        Text("Check now")
                    }
                    .font(.subheadline.weight(.medium))
                    .foregroundStyle(RelayTheme.accentSignal)
                    .frame(minHeight: 44)
                }
                .disabled(busy)
            }

            if files.count > 1 {
                HStack(spacing: 8) {
                    Image(systemName: "magnifyingglass")
                        .font(.subheadline)
                        .foregroundStyle(RelayTheme.mutedText)
                    TextField("Filter received files", text: $searchQuery)
                        .font(.subheadline)
                        .foregroundStyle(RelayTheme.primaryText)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                    if !searchQuery.isEmpty {
                        Button {
                            searchQuery = ""
                        } label: {
                            Image(systemName: "xmark.circle.fill")
                                .foregroundStyle(RelayTheme.mutedText)
                                .frame(width: 32, height: 32)
                        }
                        .accessibilityLabel("Clear search")
                    }
                }
                .padding(.horizontal, 12)
                .frame(minHeight: 44)
                .background(RelayTheme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: 10)
                        .stroke(RelayTheme.hairline, lineWidth: 1)
                )
                .clipShape(RoundedRectangle(cornerRadius: 10))
            }

            if files.isEmpty {
                VStack(alignment: .leading, spacing: 6) {
                    Text("No files received yet")
                        .font(.subheadline.weight(.medium))
                        .foregroundStyle(RelayTheme.primaryText)
                    Text("Queue files or notes in Relay on your PC, then pull down or tap Check now.")
                        .font(.footnote)
                        .foregroundStyle(RelayTheme.mutedText)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(16)
                .background(RelayTheme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: 14)
                        .stroke(RelayTheme.hairline, lineWidth: 1)
                )
                .clipShape(RoundedRectangle(cornerRadius: 14))
            } else if filteredFiles.isEmpty {
                VStack(alignment: .leading, spacing: 6) {
                    Text("No files match \"\(searchQuery)\"")
                        .font(.subheadline.weight(.medium))
                        .foregroundStyle(RelayTheme.primaryText)
                    Text("Clear the filter to see all \(files.count) received files.")
                        .font(.footnote)
                        .foregroundStyle(RelayTheme.mutedText)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(16)
                .background(RelayTheme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: 14)
                        .stroke(RelayTheme.hairline, lineWidth: 1)
                )
                .clipShape(RoundedRectangle(cornerRadius: 14))
            } else {
                VStack(spacing: 0) {
                    ForEach(Array(filteredFiles.enumerated()), id: \.element.id) { index, file in
                        receivedRow(file)
                        if index < filteredFiles.count - 1 {
                            Rectangle()
                                .fill(RelayTheme.hairline)
                                .frame(height: 1)
                                .padding(.leading, 16)
                        }
                    }
                }
                .background(RelayTheme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: 14)
                        .stroke(RelayTheme.hairline, lineWidth: 1)
                )
                .clipShape(RoundedRectangle(cornerRadius: 14))
            }
        }
    }

    private func receivedRow(_ file: ReceivedFile) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 12) {
                Button {
                    viewingFile = file
                } label: {
                    HStack(spacing: 12) {
                        Image(systemName: file.linkURL != nil ? "link" : iconName(for: file.url))
                            .font(.system(size: 16))
                            .foregroundStyle(file.linkURL != nil ? RelayTheme.accentSignal : RelayTheme.secondaryText)
                            .frame(width: 24)

                        VStack(alignment: .leading, spacing: 3) {
                            Text(file.name)
                                .font(.subheadline.weight(.medium))
                                .foregroundStyle(RelayTheme.primaryText)
                                .lineLimit(1)
                            if let preview = file.textPreview, file.linkURL == nil {
                                Text(preview)
                                    .font(.caption)
                                    .foregroundStyle(RelayTheme.secondaryText)
                                    .lineLimit(1)
                            }
                            if let linkHost = file.linkURL?.host {
                                Text("\(formatBytes(file.size)) · \(linkHost)")
                                    .font(.caption.monospacedDigit())
                                    .foregroundStyle(RelayTheme.mutedText)
                                    .lineLimit(1)
                            } else {
                                Text("\(formatBytes(file.size)) · \(file.date.formatted(date: .abbreviated, time: .shortened))")
                                    .font(.caption.monospacedDigit())
                                    .foregroundStyle(RelayTheme.mutedText)
                            }
                        }
                        Spacer(minLength: 4)
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                ShareLink(item: file.url) {
                    Image(systemName: "square.and.arrow.up")
                        .font(.system(size: 15, weight: .medium))
                        .foregroundStyle(RelayTheme.secondaryText)
                        .frame(width: 40, height: 40)
                }
                .accessibilityLabel("Export \(file.name)")

                Button {
                    deleteFile(file)
                } label: {
                    Image(systemName: "trash")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundStyle(RelayTheme.mutedText)
                        .frame(width: 38, height: 40)
                }
                .accessibilityLabel("Delete \(file.name)")
            }

            if file.isText || file.linkURL != nil {
                HStack(spacing: 8) {
                    Button {
                        viewingFile = file
                    } label: {
                        Text("View")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(RelayTheme.primaryText)
                            .padding(.horizontal, 12)
                            .frame(minHeight: 36)
                            .background(RelayTheme.elevated)
                            .overlay(
                                RoundedRectangle(cornerRadius: 8)
                                    .stroke(RelayTheme.hairline, lineWidth: 1)
                            )
                            .clipShape(RoundedRectangle(cornerRadius: 8))
                    }

                    if let link = file.linkURL {
                        Button {
                            openURL(link)
                        } label: {
                            HStack(spacing: 5) {
                                Image(systemName: "arrow.up.right")
                                    .font(.caption2.weight(.semibold))
                                Text("Open link")
                            }
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(RelayTheme.accentSignal)
                            .padding(.horizontal, 12)
                            .frame(minHeight: 36)
                            .background(RelayTheme.elevated)
                            .overlay(
                                RoundedRectangle(cornerRadius: 8)
                                    .stroke(RelayTheme.accent, lineWidth: 1)
                            )
                            .clipShape(RoundedRectangle(cornerRadius: 8))
                        }
                    }

                    if file.isText {
                        Button {
                            do {
                                UIPasteboard.general.string = try String(contentsOf: file.url, encoding: .utf8)
                                statusText = "Copied \(file.name) to clipboard."
                                isError = false
                            } catch {
                                statusText = error.localizedDescription
                                isError = true
                            }
                        } label: {
                            Text("Copy")
                                .font(.caption.weight(.semibold))
                                .foregroundStyle(RelayTheme.primaryText)
                                .padding(.horizontal, 12)
                                .frame(minHeight: 36)
                                .background(RelayTheme.elevated)
                                .overlay(
                                    RoundedRectangle(cornerRadius: 8)
                                        .stroke(RelayTheme.hairline, lineWidth: 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 8))
                        }
                    }
                }
                .padding(.leading, 36)
            }
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }

    private func iconName(for url: URL) -> String {
        switch url.pathExtension.lowercased() {
        case "jpg", "jpeg", "png", "heic", "heif", "webp", "gif": return "photo"
        case "mp4", "mov", "m4v": return "film"
        case "txt", "md", "json", "log", "csv": return "doc.text"
        case "zip", "tar", "gz": return "archivebox"
        case "pdf": return "doc.richtext"
        default: return "doc"
        }
    }

    private func formatBytes(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }
}

struct SettingsSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Binding var host: String
    @Binding var autoSavePhotos: Bool
    let onSaved: () -> Void
    let onRemoved: () -> Void

    @State private var draftHost: String = ""
    @State private var statusMessage: String = ""
    @State private var statusIsError: Bool = false
    @State private var testing = false
    @State private var confirmingRemove = false

    func testConnection() {
        guard !testing else { return }
        testing = true
        statusMessage = ""
        statusIsError = false
        let candidate = draftHost.trimmingCharacters(in: .whitespacesAndNewlines)
        Task { @MainActor in
            defer { testing = false }
            do {
                var peer = try Peer.load()
                peer.host = candidate
                let client = try Transfer(peer)
                try await client.ping()
                statusMessage = "Connected to \(candidate):48731."
                statusIsError = false
            } catch {
                statusMessage = error.localizedDescription
                statusIsError = true
            }
        }
    }

    var body: some View {
        NavigationStack {
            ZStack {
                RelayTheme.canvas.ignoresSafeArea()
                ScrollView {
                    VStack(alignment: .leading, spacing: 18) {
                        if !statusMessage.isEmpty {
                            Text(statusMessage)
                                .font(.footnote)
                                .foregroundStyle(statusIsError ? RelayTheme.destructive : RelayTheme.accentSignal)
                                .padding(12)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .background(statusIsError ? RelayTheme.destructiveBg : RelayTheme.surface)
                                .overlay(
                                    RoundedRectangle(cornerRadius: 10)
                                        .stroke(statusIsError ? RelayTheme.destructiveBorder : RelayTheme.accent, lineWidth: 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 10))
                        }

                        VStack(alignment: .leading, spacing: 10) {
                            Toggle(isOn: $autoSavePhotos) {
                                VStack(alignment: .leading, spacing: 3) {
                                    Text("Auto-save images to Photos")
                                        .font(.subheadline.weight(.medium))
                                        .foregroundStyle(RelayTheme.primaryText)
                                    Text("Automatically add received photos and videos to your iPhone Photos gallery.")
                                        .font(.footnote)
                                        .foregroundStyle(RelayTheme.mutedText)
                                }
                            }
                            .tint(RelayTheme.accentSignal)
                        }
                        .padding(16)
                        .background(RelayTheme.surface)
                        .overlay(
                            RoundedRectangle(cornerRadius: 14)
                                .stroke(RelayTheme.hairline, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 14))

                        VStack(alignment: .leading, spacing: 12) {
                            Text("PC IPv4 address")
                                .font(.subheadline.weight(.medium))
                                .foregroundStyle(RelayTheme.primaryText)

                            TextField("192.168.1.10", text: $draftHost)
                                .keyboardType(.decimalPad)
                                .font(.body.monospaced())
                                .foregroundStyle(RelayTheme.primaryText)
                                .padding(12)
                                .background(RelayTheme.canvas)
                                .overlay(
                                    RoundedRectangle(cornerRadius: 8)
                                        .stroke(RelayTheme.controlBorder, lineWidth: 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 8))

                            Text("Update this if your PC gets a new local IP address. Its saved certificate must still match.")
                                .font(.footnote)
                                .foregroundStyle(RelayTheme.mutedText)

                            Button {
                                do {
                                    var peer = try Peer.load()
                                    peer.host = draftHost.trimmingCharacters(in: .whitespacesAndNewlines)
                                    _ = try Transfer(peer)
                                    try peer.save()
                                    host = peer.host
                                    onSaved()
                                } catch {
                                    statusMessage = error.localizedDescription
                                    statusIsError = true
                                }
                            } label: {
                                Text("Save and check connection")
                                    .font(.body.weight(.semibold))
                                    .foregroundStyle(.white)
                                    .frame(maxWidth: .infinity, minHeight: 48)
                                    .background(RelayTheme.accent)
                                    .clipShape(RoundedRectangle(cornerRadius: 10))
                            }
                            .disabled(testing)

                            Button {
                                testConnection()
                            } label: {
                                HStack(spacing: 8) {
                                    if testing {
                                        ProgressView()
                                            .tint(RelayTheme.accentSignal)
                                            .scaleEffect(0.85)
                                    }
                                    Text(testing ? "Testing…" : "Test connection")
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
                            .disabled(testing)
                        }
                        .padding(16)
                        .background(RelayTheme.surface)
                        .overlay(
                            RoundedRectangle(cornerRadius: 14)
                                .stroke(RelayTheme.hairline, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 14))

                        VStack(alignment: .leading, spacing: 12) {
                            Text("Paired PC")
                                .font(.subheadline.weight(.medium))
                                .foregroundStyle(RelayTheme.primaryText)
                            Text("Removing this PC clears its saved key from your iPhone. Also choose Forget iPhone on Windows before pairing again.")
                                .font(.footnote)
                                .foregroundStyle(RelayTheme.mutedText)
                            Button {
                                confirmingRemove = true
                            } label: {
                                Text("Remove PC from this phone")
                                    .font(.subheadline.weight(.semibold))
                                    .foregroundStyle(RelayTheme.destructive)
                                    .frame(maxWidth: .infinity, minHeight: 46)
                                    .background(RelayTheme.destructiveBg)
                                    .overlay(
                                        RoundedRectangle(cornerRadius: 10)
                                            .stroke(RelayTheme.destructiveBorder, lineWidth: 1)
                                    )
                                    .clipShape(RoundedRectangle(cornerRadius: 10))
                            }
                        }
                        .padding(16)
                        .background(RelayTheme.surface)
                        .overlay(
                            RoundedRectangle(cornerRadius: 14)
                                .stroke(RelayTheme.hairline, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 14))
                    }
                    .padding(18)
                }
            }
            .navigationTitle("Settings")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button("Done") { dismiss() }
                        .foregroundStyle(RelayTheme.primaryText)
                }
            }
            .onAppear { draftHost = host }
            .confirmationDialog(
                "Remove this PC from Relay?",
                isPresented: $confirmingRemove,
                titleVisibility: .visible
            ) {
                Button("Remove PC", role: .destructive) {
                    do {
                        try FileManager.default.removeItem(at: Peer.storage())
                        host = ""
                        onRemoved()
                    } catch {
                        statusMessage = error.localizedDescription
                        statusIsError = true
                    }
                }
                Button("Cancel", role: .cancel) {}
            }
        }
    }
}

struct ScannerSheet: View {
    let onFound: (String) -> Void
    let onCancel: () -> Void

    var body: some View {
        ZStack {
            Scanner(found: onFound)
                .ignoresSafeArea()

            VStack {
                HStack {
                    Text("Scan pairing code")
                        .font(.headline)
                        .foregroundStyle(RelayTheme.primaryText)
                    Spacer()
                    Button("Cancel", action: onCancel)
                        .font(.subheadline.weight(.semibold))
                        .foregroundStyle(RelayTheme.primaryText)
                        .padding(.horizontal, 14)
                        .frame(minHeight: 40)
                        .background(RelayTheme.surface.opacity(0.92))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8)
                                .stroke(RelayTheme.hairline, lineWidth: 1)
                        )
                        .clipShape(RoundedRectangle(cornerRadius: 8))
                }
                .padding(.horizontal, 18)
                .padding(.top, 16)

                Spacer()

                RoundedRectangle(cornerRadius: 16)
                    .stroke(RelayTheme.accentSignal, lineWidth: 2)
                    .frame(width: 240, height: 240)

                Spacer()

                Text("Point your camera at the QR code in Relay on Windows.")
                    .font(.footnote)
                    .foregroundStyle(RelayTheme.primaryText)
                    .padding(.horizontal, 16)
                    .padding(.vertical, 10)
                    .background(RelayTheme.surface.opacity(0.92))
                    .clipShape(RoundedRectangle(cornerRadius: 10))
                    .padding(.bottom, 32)
            }
        }
    }
}

struct Scanner: UIViewControllerRepresentable {
    let found: (String) -> Void
    final class Coordinator: NSObject, DataScannerViewControllerDelegate {
        let found: (String) -> Void
        var finished = false
        init(_ callback: @escaping (String) -> Void) { found = callback }
        func dataScanner(_ scanner: DataScannerViewController, didAdd items: [RecognizedItem], allItems: [RecognizedItem]) {
            for case .barcode(let code) in items {
                if !finished, let value = code.payloadStringValue, value.contains("\"ticket\"") {
                    finished = true
                    scanner.stopScanning()
                    found(value)
                }
            }
        }
    }
    func makeCoordinator() -> Coordinator { Coordinator(found) }
    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes: [.barcode(symbologies: [.qr])], isHighlightingEnabled: true)
        scanner.delegate = context.coordinator
        Task { @MainActor in try? scanner.startScanning() }
        return scanner
    }
    func updateUIViewController(_ controller: DataScannerViewController, context: Context) {}
}
