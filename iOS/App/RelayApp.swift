import SwiftUI
import VisionKit
import Vision
import UniformTypeIdentifiers

@main struct RelayApp: App {
    var body: some Scene { WindowGroup { Home() } }
}

struct Home: View {
    @Environment(\.scenePhase) var phase
    @State private var host = (try? Peer.load().host) ?? ""
    @State private var addressDraft = ""
    @State private var scanning = false
    enum Picker: String, Identifiable {
        case files, photos
        var id: String { rawValue }
    }
    @State private var picker: Picker?
    @State private var busy = false
    @State private var message = ""
    @State private var files: [URL] = []
    var docs: URL { FileManager.default.urls(for:.documentDirectory,in:.userDomainMask)[0] }
    func refresh() {
        files = ((try? FileManager.default.contentsOfDirectory(at:docs,includingPropertiesForKeys:[.creationDateKey],options:.skipsHiddenFiles)) ?? [])
            .sorted { a,b in
                ((try? a.resourceValues(forKeys:[.creationDateKey]).creationDate) ?? .distantPast) >
                ((try? b.resourceValues(forKeys:[.creationDateKey]).creationDate) ?? .distantPast)
            }
    }
    func run(_ action: @escaping () async throws -> String) {
        guard !busy else { return }
        busy = true; message = "Connecting…"
        Task { @MainActor in
            defer { busy = false; refresh() }
            do { message = try await action() } catch { message = error.localizedDescription }
        }
    }
    func progress(_ value: String) { Task { @MainActor in message = value } }
    func sendFiles(_ urls: [URL]) {
        picker = nil
        guard !urls.isEmpty else { return }
        run {
            let client = try Transfer(Peer.load())
            for (index, url) in urls.enumerated() {
                message = "Preparing file \(index + 1) of \(urls.count)…"
                guard try url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile == true else {
                    throw Failure("Select a file. For folders, use Compress in Files first.")
                }
                try await client.send(url, progress: progress)
            }
            return "Sent \(urls.count) to PC"
        }
    }
    func sendMedia(_ providers: [NSItemProvider]) {
        picker = nil
        guard !providers.isEmpty else { return }
        run {
            let client = try Transfer(Peer.load())
            for (index, provider) in providers.enumerated() {
                message = "Importing \(index + 1) of \(providers.count) from Photos…"
                let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
                defer { try? FileManager.default.removeItem(at: dir) }
                let file = try await stageMedia(provider, in: dir)
                try await client.send(file, progress: progress)
            }
            return "Sent \(providers.count) to PC"
        }
    }
    func collect() {
        guard picker == nil && !scanning && !busy else { return }
        refresh()
        guard !host.isEmpty else { return }
        run {
            let n = try await Transfer(Peer.load()).collect(progress:progress)
            if Peer.localOnly && n > 0 { return "Saved \(n) in Relay. Tap a received file to export it." }
            return n == 0 ? "Up to date" : "Saved \(n) to Files → On My iPhone → Relay"
        }
    }
    var body: some View {
        NavigationStack {
            List {
                Section {
                    if host.isEmpty {
                        if Peer.localOnly {
                            Text("Allow LiveContainer under Settings → Privacy & Security → Local Network.").font(.footnote)
                        }
                        Text("Open Pair iPhone in the Windows tray, then scan the code on your PC.")
                        Button("Scan pairing code",systemImage:"qrcode.viewfinder") {
                            if DataScannerViewController.isSupported && DataScannerViewController.isAvailable { scanning = true }
                            else { message = "Camera scanning requires A12 or newer and camera access." }
                        }
                    } else {
                        Label(host,systemImage:"desktopcomputer")
                        Button("Send files",systemImage:"arrow.up.doc") { picker = .files }
                        Button("Send photos or videos",systemImage:"photo.on.rectangle") { picker = .photos }
                        Button("Check for deliveries",systemImage:"arrow.down.circle") { collect() }
                    }
                } footer: { HStack { if busy { ProgressView() }; Text(message) } }
                if !files.isEmpty {
                    Section("Received") {
                        ForEach(files,id:\.self) { file in
                            HStack {
                                ShareLink(item:file) { Text(file.lastPathComponent) }
                                Spacer()
                                if file.pathExtension.lowercased()=="txt" {
                                    Button("Copy") {
                                        do { UIPasteboard.general.string = try String(contentsOf:file,encoding:.utf8); message = "Copied" }
                                        catch { message = error.localizedDescription }
                                    }.buttonStyle(.borderless)
                                }
                            }
                        }
                    }
                }
                if !host.isEmpty {
                    Section("Connection") {
                        TextField("PC IPv4 address",text:$addressDraft).keyboardType(.decimalPad)
                        Button("Save address") {
                            do {
                                var peer = try Peer.load()
                                peer.host = addressDraft.trimmingCharacters(in: .whitespacesAndNewlines)
                                _ = try Transfer(peer)
                                try peer.save()
                                host = peer.host
                                addressDraft = peer.host
                                collect()
                            } catch { message = error.localizedDescription }
                        }
                        .disabled(addressDraft == host)
                        Button("Remove PC from this phone",role:.destructive) {
                            do {
                                try FileManager.default.removeItem(at:Peer.storage())
                                host = ""
                                addressDraft = ""
                                message = "Choose Forget iPhone on Windows before pairing again."
                            } catch { message = error.localizedDescription }
                        }
                    }
                }
            }
            .navigationTitle(Peer.localOnly ? "Relay · Local" : "Relay")
            .disabled(busy)
            .onAppear {
                addressDraft = host
                collect()
            }
            .onChange(of:phase) { _,state in if state == .active { collect() } }
            .sheet(isPresented:$scanning) {
                Scanner { json in
                    scanning = false
                    run {
                        try await Transfer.pair(json)
                        host = try Peer.load().host
                        addressDraft = host
                        return "Paired"
                    }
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
