import SwiftUI
import VisionKit
import Vision
import UniformTypeIdentifiers
import QuickLook

@main struct RelayApp: App {
    var body: some Scene { WindowGroup { Home() } }
}

struct Home: View {
    @Environment(\.scenePhase) var phase
    @Environment(\.openURL) private var openURL
    @State private var host = (try? Peer.load().host) ?? ""
    @State private var lastPCContact: Date?
    @State private var addressDraft = ""
    @State private var scanning = false
    enum Picker: String, Identifiable {
        case files, photos
        var id: String { rawValue }
    }
    @State private var picker: Picker?
    @State private var task: Task<Void, Never>?
    @State private var checkingDeliveries = false
    @State private var foregroundPickup = ForegroundPickup()
    @State private var canCancel = true
    @State private var latestProgress: TransferProgress?
    @State private var checkingFile = false
    @State private var failed = false
    @State private var hasPendingPairing = (try? Peer.pendingPairing()) != nil
    @State private var preview: URL?
    @State private var receivedLink: ReceivedWebLink?
    @State private var settings = false
    @State private var confirmRemoval = false
    private var busy: Bool { task != nil }
    private var canCheckDeliveries: Bool { phase == .active && picker == nil && !scanning && !settings && !busy }
    private let accent = Color.teal
    @State private var message = ""
    @State private var files: [ReceivedFile] = []
    @State private var receivedSearch = ""
    var docs: URL { FileManager.default.urls(for:.documentDirectory,in:.userDomainMask)[0] }
    func refresh() {
        files = ReceivedFile.list(in: docs)
    }
    func run(cancellable: Bool = true, collecting: Bool = false, _ action: @escaping () async throws -> String) {
        guard !busy else { return }
        canCancel = cancellable
        checkingDeliveries = collecting
        failed = false
        latestProgress = nil
        message = "Connecting…"
        task = Task { @MainActor in
            defer {
                task = nil
                checkingDeliveries = false
                latestProgress = nil
                hasPendingPairing = (try? Peer.pendingPairing()) != nil
                refresh()
            }
            do {
                message = try await action()
            } catch let interruption as BatchSendInterruption {
                failed = !interruption.wasCancelled
                message = interruption.localizedDescription
            } catch is CancellationError {
                message = "Stopped. Choose the same file or check for deliveries to resume."
            } catch {
                failed = true
                message = error.localizedDescription
            }
        }
    }
    @MainActor func progress(_ value: TransferProgress) {
        checkingFile = false
        latestProgress = value
    }

    @MainActor private func preparationProgress(_ value: TransferProgress) {
        checkingFile = true
        latestProgress = value
    }

    @MainActor private func connectedPC() async throws -> Transfer {
        let saved = try Peer.load()
        let client = try await Transfer.connect(saved, preferredAddress: saved.rememberedAddress())
        lastPCContact = Date()
        try rememberAddress(client.peer)
        return client
    }

    @MainActor private func rememberAddress(_ peer: Peer) throws {
        if let current = try? Peer.load(),
           current.host == host, current.host != peer.host,
           current.pin == peer.pin, current.key == peer.key {
            try peer.save()
            host = peer.host
        }
    }

    @MainActor private func showReconnecting() {
        latestProgress = nil
        message = "Reconnecting to your PC…"
    }

    @MainActor private func sendToPC(_ file: URL, using client: Transfer) async throws {
        try await client.send(file, onReconnect: showReconnecting, onPreparationProgress: preparationProgress,
                              progress: progress)
        lastPCContact = Date()
    }

    func sendClipboard() {
        guard let text = UIPasteboard.general.string, !text.isEmpty else {
            message = "Copy text or a link first."
            failed = true
            return
        }
        guard text.utf8.count <= 1_048_576 else {
            message = "This clipboard item exceeds 1 MB. Save it as a file to send it."
            failed = true
            return
        }
        run {
            try await withUploadStaging { folder in
                let file = folder.appendingPathComponent("Clipboard.txt")
                try text.write(to: file, atomically: true, encoding: .utf8)
                let client = try await connectedPC()
                defer { try? rememberAddress(client.peer) }
                try await sendToPC(file, using: client)
            }
            return "Clipboard text sent to PC"
        }
    }
    func sendFiles(_ urls: [URL]) {
        picker = nil
        guard !urls.isEmpty else { return }
        run {
            let client = try await connectedPC()
            defer { try? rememberAddress(client.peer) }
            try await sendBatch(urls, name: { $0.lastPathComponent }) { url, position in
                latestProgress = nil
                message = "Preparing file \(position) of \(urls.count)…"
                guard try url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile == true else {
                    throw Failure("Select a file. For folders, use Compress in Files first.")
                }
                try await sendToPC(url, using: client)
            }
            return "Sent \(urls.count) to PC"
        }
    }
    func sendMedia(_ providers: [NSItemProvider]) {
        picker = nil
        guard !providers.isEmpty else { return }
        run {
            let client = try await connectedPC()
            defer { try? rememberAddress(client.peer) }
            try await sendBatch(providers, name: { $0.suggestedName }) { provider, position in
                latestProgress = nil
                message = "Importing \(position) of \(providers.count) from Photos…"
                try await withUploadStaging { folder in
                    let file = try await stageMedia(provider, in: folder)
                    try await sendToPC(file, using: client)
                }
            }
            return "Sent \(providers.count) to PC"
        }
    }
    private func updateForegroundPickup(_ phase: ScenePhase) {
        if phase == .background {
            foregroundPickup.enteredBackground()
        } else if phase == .active,
                  let action = foregroundPickup.becameActive(hasPairing: !host.isEmpty, alreadyChecking: checkingDeliveries,
                                                             ready: canCheckDeliveries) {
            collect(preserveEmptyResult: action == .checkKeepingStatus)
        }
    }

    func collect() { collect(preserveEmptyResult: false) }

    private func collect(preserveEmptyResult: Bool) {
        guard canCheckDeliveries else { return }
        foregroundPickup.clearDeferredCheck()
        refresh()
        guard !host.isEmpty else { return }
        let previousMessage = message
        let previousFailure = failed
        run(collecting: true) {
            let client = try await connectedPC()
            let result = try await collectDeliveries(using: client, emptyMessage: preserveEmptyResult ? "" : "Up to date")
            if result.isEmpty {
                failed = previousFailure
                return previousMessage
            }
            return result
        }
    }

    @MainActor private func collectDeliveries(using client: Transfer, emptyMessage: String = "Up to date") async throws -> String {
        defer { try? rememberAddress(client.peer) }
        var saved = 0
        var unavailable = 0
        var unverified: [String] = []
        do {
            _ = try await client.collect(onReconnect: showReconnecting, onSaved: { file in
                saved += 1
                guard !file.lastPathComponent.hasPrefix(".") else { return }
                let entry = ReceivedFile.read(file)
                files.removeAll { $0.id == entry.id }
                files.insert(entry, at: files.firstIndex { entry.isNewer(than: $0) } ?? files.endIndex)
            }, onIssue: { issue in
                switch issue {
                case .unavailable(let count): unavailable += count
                case .verificationFailed(let name): unverified.append(name)
                }
            }, progress: progress)
            lastPCContact = Date()
        } catch TransferPermission.receivingDisabled where saved == 0 {
            return "This iPhone can send to the PC. Receiving is disabled on Windows."
        } catch {
            let status = saved == 1 ? "Saved 1 file." : "Saved \(saved) files."
            if error is CancellationError {
                return (saved > 0 ? "\(status) " : "") + "Stopped. Check for deliveries to continue."
            }
            guard saved > 0 else { throw downloadFailure(error) }
            throw Failure("\(status) \(downloadFailure(error).localizedDescription)")
        }
        if unavailable > 0 || !unverified.isEmpty {
            var summary: [String] = []
            if saved > 0 { summary.append(saved == 1 ? "Saved 1 file." : "Saved \(saved) files.") }
            if unavailable > 0 {
                summary.append(unavailable == 1 ? "One file is unavailable on the PC." : "\(unavailable) files are unavailable on the PC.")
            }
            if let first = unverified.first {
                summary.append(unverified.count == 1 ? "Couldn’t verify “\(first)”." : "Couldn’t verify \(unverified.count) files.")
            }
            summary.append("Check for deliveries again to retry.")
            return summary.joined(separator: " ")
        }
        guard saved > 0 else { return emptyMessage }
        if Peer.localOnly { return "Saved \(saved) in Relay. Tap a received file to export it." }
        return "Saved \(saved) to Files → On My iPhone → Relay"
    }

    var body: some View {
        NavigationStack {
            List {
                Section {
                    connectionCard
                        .listRowInsets(EdgeInsets())
                        .listRowBackground(Color.clear)
                }
                if !message.isEmpty || busy {
                    Section { transferStatus }
                }
                if !host.isEmpty {
                    Section("Send to PC") {
                        Button { picker = .files } label: {
                            actionLabel("Files", detail: "Choose from Files", icon: "doc")
                        }
                        Button { picker = .photos } label: {
                            actionLabel("Photos and videos", detail: "Choose from your library", icon: "photo.on.rectangle")
                        }
                        Button(action: sendClipboard) {
                            actionLabel("Clipboard", detail: "Send copied text or a link", icon: "clipboard")
                        }
                    }
                    .disabled(busy)
                }
                Section("Received") {
                    if files.isEmpty && receivedSearch.isEmpty {
                        Label("Your received files will appear here.", systemImage: "tray")
                            .foregroundStyle(.secondary)
                    } else {
                        receivedSearchRow
                        let matches = ReceivedFile.matching(files, query: receivedSearch)
                        if matches.isEmpty {
                            Text("No received files match your search.")
                                .foregroundStyle(.secondary)
                        }
                        ForEach(matches, content: receivedFileRow)
                    }
                }
            }
            .scrollDismissesKeyboard(.interactively)
            .navigationTitle(Peer.localOnly ? "Relay · Local" : "Relay")
            .tint(accent)
            .toolbar {
                if !host.isEmpty {
                    ToolbarItem(placement: .topBarTrailing) {
                        Button("Connection settings", systemImage: "gearshape") {
                            addressDraft = host
                            settings = true
                        }
                        .labelStyle(.iconOnly)
                        .disabled(busy)
                    }
                }
            }
            .refreshable {
                collect()
                await task?.value
            }
            .onAppear { refresh() }
            .onChange(of: phase, initial: true) { _, state in updateForegroundPickup(state) }
            .onChange(of: canCheckDeliveries) { _, ready in
                if ready && foregroundPickup.takeDeferredCheck() { collect(preserveEmptyResult: true) }
            }
            .quickLookPreview($preview)
            .sheet(item: $receivedLink, content: webLinkSheet)
            .sheet(isPresented: $settings) { connectionSettings }
            .sheet(isPresented: $scanning) {
                Scanner { json in
                    scanning = false
                    pairAndCollect { try await Transfer.pair(json) }
                }
                .ignoresSafeArea()
                .overlay(alignment: .topTrailing) {
                    Button("Close", systemImage: "xmark") { scanning = false }
                        .labelStyle(.iconOnly)
                        .padding(14)
                        .background(.regularMaterial, in: Circle())
                        .padding()
                }
            }
            .sheet(item: $picker) { selection in
                switch selection {
                case .files: FilePicker(finish: sendFiles)
                case .photos: MediaPicker(finish: sendMedia)
                }
            }
        }
    }

    private var receivedSearchRow: some View {
        HStack {
            Image(systemName: "magnifyingglass")
                .foregroundStyle(.secondary)
                .accessibilityHidden(true)
            TextField("Search filenames", text: $receivedSearch)
                .accessibilityLabel("Search received files")
                .textInputAutocapitalization(.never)
                .autocorrectionDisabled()
                .submitLabel(.search)
            if !receivedSearch.isEmpty {
                Button { receivedSearch = "" } label: {
                    Image(systemName: "xmark.circle.fill")
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.borderless)
                .accessibilityLabel("Clear filename search")
            }
        }
    }

    private func receivedFileRow(_ entry: ReceivedFile) -> some View {
        let file = entry.url
        let details = entry.details
        return Button {
            if let link = ReceivedWebLink(file: file) { receivedLink = link }
            else { preview = file }
        } label: {
            Label {
                VStack(alignment: .leading, spacing: 3) {
                    Text(verbatim: entry.name)
                        .foregroundStyle(.primary)
                        .lineLimit(2)
                    if !details.isEmpty {
                        Text(verbatim: details)
                            .font(.subheadline)
                            .foregroundStyle(.secondary)
                    }
                }
            } icon: {
                Image(systemName: "doc")
                    .accessibilityHidden(true)
            }
        }
        .contextMenu {
            ShareLink(item: file)
            if file.pathExtension.lowercased() == "txt" {
                Button("Preview file", systemImage: "doc.text.magnifyingglass") { preview = file }
                Button("Copy text", systemImage: "doc.on.doc") { copyText(file) }
            }
        }
    }

    private var connectionCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Image(systemName: host.isEmpty ? "qrcode.viewfinder" : "desktopcomputer")
                .font(.title)
                .foregroundStyle(accent)
                .accessibilityHidden(true)
            Text(host.isEmpty ? "Pair with your PC" : "Your Windows PC")
                .font(.title2.bold())
            Text(host.isEmpty ? "Open Pair iPhone from the Relay tray icon, then scan its QR code."
                 : "Paired · \(host)")
                .font(.subheadline)
                .foregroundStyle(.secondary)
            if host.isEmpty {
                if Peer.localOnly {
                    Text("Allow Local Network access for LiveContainer in Settings.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }
                Button("Scan QR code", systemImage: "camera") {
                    if DataScannerViewController.isSupported && DataScannerViewController.isAvailable {
                        scanning = true
                    } else {
                        message = "QR scanning needs camera access on an iPhone with A12 or newer."
                        failed = true
                    }
                }
                .buttonStyle(.borderedProminent)
                if hasPendingPairing {
                    Button("Check previous pairing", systemImage: "arrow.clockwise") {
                        pairAndCollect { try await Transfer.recoverPairing() }
                    }
                    .buttonStyle(.bordered)
                }
            } else {
                if let lastPCContact {
                    Text("Last reached \(lastPCContact.formatted(.dateTime.month(.abbreviated).day().hour().minute()))")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }
                Button("Check for deliveries", systemImage: "arrow.down.circle", action: collect)
                    .buttonStyle(.bordered)
            }
        }
        .disabled(busy)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(20)
        .background(accent.opacity(0.10), in: RoundedRectangle(cornerRadius: 22))
    }

    private func actionLabel(_ title: String, detail: String, icon: String) -> some View {
        Label {
            VStack(alignment: .leading, spacing: 3) {
                Text(title).foregroundStyle(.primary)
                Text(detail).font(.subheadline).foregroundStyle(.secondary)
            }
            .padding(.vertical, 3)
        } icon: {
            Image(systemName: icon).foregroundStyle(accent)
        }
    }

    private func webLinkSheet(_ link: ReceivedWebLink) -> some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    Text(verbatim: link.host)
                        .font(.title2.bold())
                    Text(verbatim: link.address.absoluteString)
                        .font(.footnote.monospaced())
                        .foregroundStyle(.secondary)
                        .textSelection(.enabled)
                    Button("Open link", systemImage: "arrow.up.right.square") {
                        openURL(link.address) { accepted in
                            receivedLink = nil
                            if !accepted {
                                failed = true
                                message = "Couldn’t open this link."
                            }
                        }
                    }
                    .buttonStyle(.borderedProminent)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding()
            }
            .navigationTitle("Received link")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Close") { receivedLink = nil }
                }
            }
        }
    }

    private var transferStatus: some View {
        VStack(alignment: .leading, spacing: 8) {
            if let value = latestProgress {
                ProgressView(value: Double(value.completed), total: Double(max(1, value.total))) {
                    Text(checkingFile ? "Checking \(value.name)" : value.name).lineLimit(2)
                } currentValueLabel: {
                    let completed = ByteCountFormatter.string(fromByteCount: value.completed, countStyle: .file)
                    let total = ByteCountFormatter.string(fromByteCount: value.total, countStyle: .file)
                    let speed = ByteCountFormatter.string(fromByteCount: Int64(value.bytesPerSecond), countStyle: .file)
                    let remaining = Double(value.total - value.completed) / max(value.bytesPerSecond, 1)
                    let eta = value.bytesPerSecond > 0 && remaining > 1 && remaining < 36_000
                        ? " · about \(Duration.seconds(remaining).formatted(.units(allowed: [.hours, .minutes, .seconds], width: .abbreviated, maximumUnitCount: 1))) left"
                        : ""
                    let throughput = value.bytesPerSecond > 0 ? " · \(speed)/s\(eta)" : ""
                    Text("\(completed) of \(total)\(throughput)")
                        .font(.caption.monospacedDigit())
                }
            } else if busy {
                ProgressView(message).font(.subheadline)
            } else {
                Label(message, systemImage: failed ? "exclamationmark.circle" : "info.circle")
                    .font(.subheadline)
                    .foregroundStyle(failed ? Color.orange : Color.secondary)
            }
            if busy && canCancel {
                Button("Cancel transfer") {
                    task?.cancel()
                    latestProgress = nil
                    message = "Stopping…"
                }
                .font(.subheadline)
                .disabled(task?.isCancelled == true)
            }
        }
        .accessibilityElement(children: .contain)
    }

    private var connectionSettings: some View {
        NavigationStack {
            Form {
                Section("Windows PC") {
                    TextField("PC IPv4 address", text: $addressDraft)
                        .keyboardType(.decimalPad)
                        .accessibilityLabel("PC IPv4 address")
                    Button("Save address") {
                        do {
                            var peer = try Peer.load()
                            peer.host = addressDraft.trimmingCharacters(in: .whitespacesAndNewlines)
                            _ = try Transfer(peer)
                            try peer.save()
                            host = peer.host
                            lastPCContact = nil
                            settings = false
                            collect()
                        } catch {
                            settings = false
                            failed = true
                            message = error.localizedDescription
                        }
                    }
                    .disabled(addressDraft == host)
                }
                Button("Remove PC", role: .destructive) { confirmRemoval = true }
                    .confirmationDialog("Remove this PC?", isPresented: $confirmRemoval, titleVisibility: .visible) {
                        Button("Remove PC", role: .destructive, action: removePC)
                    } message: {
                        Text("Your received files stay on this phone. Remove this iPhone under Paired iPhones on Windows to revoke its access.")
                    }
                if let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String,
                   let build = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String {
                    Section {
                        LabeledContent("Relay version", value: "\(version) (\(build))")
                    }
                }
            }
            .navigationTitle("Connection")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { ToolbarItem(placement: .cancellationAction) { Button("Done") { settings = false } } }
        }
    }

    private func removePC() {
        do {
            try FileManager.default.removeItem(at: Peer.storage())
            if let pending = try? Peer.pendingPairingURL() {
                try? FileManager.default.removeItem(at: pending)
            }
            host = ""
            lastPCContact = nil
            foregroundPickup.clearDeferredCheck()
            addressDraft = ""
            failed = false
            message = "PC removed"
        } catch {
            failed = true
            message = error.localizedDescription
        }
        settings = false
    }

    private func pairAndCollect(_ pair: @escaping () async throws -> Transfer) {
        run(cancellable: false, collecting: true) {
            let client = try await pair()
            host = client.peer.host
            lastPCContact = Date()
            addressDraft = host
            canCancel = true
            message = "Paired. Checking for deliveries…"
            do {
                return try await collectDeliveries(using: client, emptyMessage: "Paired with your PC")
            } catch {
                failed = true
                return "Paired with your PC. \(error.localizedDescription)"
            }
        }
    }

    private func copyText(_ file: URL) {
        do {
            let size = try file.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
            guard size <= 1_048_576 else { throw Failure("Use Files to open text larger than 1 MB.") }
            UIPasteboard.general.string = try String(contentsOf: file, encoding: .utf8)
            failed = false
            message = "Copied"
        } catch {
            failed = true
            message = error.localizedDescription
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
                    finished = true; scanner.stopScanning(); found(value)
                }
            }
        }
    }
    func makeCoordinator() -> Coordinator { Coordinator(found) }
    func makeUIViewController(context:Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes:[.barcode(symbologies:[.qr])],isHighlightingEnabled:true)
        scanner.delegate = context.coordinator
        Task { @MainActor in try? scanner.startScanning() }
        return scanner
    }
    func updateUIViewController(_ controller:DataScannerViewController,context:Context) {}
}
