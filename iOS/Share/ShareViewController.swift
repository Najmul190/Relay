import UIKit
import UniformTypeIdentifiers

final class ShareViewController: UIViewController {
    private let status = UILabel()
    private let close = UIButton(type: .system)
    private var started = false
    private var transferTask: Task<Void, Never>?
    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground
        status.text = "Preparing transfer…"
        status.textAlignment = .center
        status.numberOfLines = 0
        close.setTitle("Cancel transfer",for:.normal)
        close.addTarget(self,action:#selector(closePressed),for:.touchUpInside)
        let stack = UIStackView(arrangedSubviews:[status,close])
        stack.axis = .vertical; stack.spacing = 24
        stack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(stack)
        NSLayoutConstraint.activate([stack.centerYAnchor.constraint(equalTo:view.centerYAnchor),
            stack.centerXAnchor.constraint(equalTo:view.centerXAnchor),stack.widthAnchor.constraint(equalTo:view.widthAnchor,multiplier:0.85)])
    }
    @objc private func closePressed() {
        if let transferTask {
            transferTask.cancel()
            close.isEnabled = false
            status.text = "Stopping…"
        } else {
            extensionContext?.completeRequest(returningItems: nil)
        }
    }
    override func viewDidAppear(_ animated:Bool) {
        super.viewDidAppear(animated)
        guard !started else { return }
        started = true
        transferTask = Task {
            defer {
                transferTask = nil
                close.isEnabled = true
                close.setTitle("Close", for: .normal)
            }
            do {
                let providers = (extensionContext?.inputItems as? [NSExtensionItem] ?? []).flatMap { $0.attachments ?? [] }
                guard !providers.isEmpty else { throw Failure("Nothing to send.") }
                let saved = try Peer.load()
                let client = try await Transfer.connect(saved, preferredAddress: saved.rememberedAddress())
                defer { try? saved.rememberVerifiedAddress(client.peer.host) }
                try await sendBatch(providers, name: { $0.suggestedName }) { provider, position in
                    self.status.text = "Preparing item \(position) of \(providers.count)…"
                    let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                    try FileManager.default.createDirectory(at:dir,withIntermediateDirectories:true)
                    defer { try? FileManager.default.removeItem(at:dir) }
                    let url = try await stage(provider,in:dir)
                    try Task.checkCancellation()
                    try await client.send(url, onReconnect: {
                        self.status.text = "Reconnecting to your PC…"
                    }, onPreparationProgress: { progress in
                        let percent = progress.total == 0 ? 100 : Int(100 * Double(progress.completed) / Double(progress.total))
                        self.status.text = "Checking \(progress.name) · \(percent)%"
                    }) { progress in
                        let percent = progress.total == 0 ? 100 : Int(100 * Double(progress.completed) / Double(progress.total))
                        self.status.text = "\(progress.name) · \(percent)%"
                    }
                }
                status.text = providers.count == 1 ? "Saved on PC" : "Saved \(providers.count) items on PC"
                close.isEnabled = false
                try await Task.sleep(for: .milliseconds(600))
                extensionContext?.completeRequest(returningItems: nil)
            } catch is CancellationError {
                status.text = "Transfer stopped."
            } catch { status.text = error.localizedDescription }
        }
    }
    func stage(_ provider:NSItemProvider,in dir:URL) async throws -> URL {
        if provider.hasItemConformingToTypeIdentifier(UTType.url.identifier) &&
            !provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
            let value = try await provider.loadItem(forTypeIdentifier:UTType.url.identifier,options:nil)
            if let link = value as? URL, !link.isFileURL {
                let out = dir.appendingPathComponent("Link.txt")
                try link.absoluteString.write(to:out,atomically:true,encoding:.utf8)
                return out
            }
        }
        if provider.hasItemConformingToTypeIdentifier(UTType.plainText.identifier) && provider.suggestedName == nil {
            let value = try await provider.loadItem(forTypeIdentifier:UTType.plainText.identifier,options:nil)
            if let text = value as? String {
                let out = dir.appendingPathComponent("Clipboard.txt")
                try text.write(to:out,atomically:true,encoding:.utf8)
                return out
            }
        }
        guard let type = provider.registeredTypeIdentifiers.first(where:{ $0 != UTType.fileURL.identifier }) ?? provider.registeredTypeIdentifiers.first else {
            throw Failure("Unsupported file type.")
        }
        return try await withCheckedThrowingContinuation { continuation in
            provider.loadFileRepresentation(forTypeIdentifier:type) { url,error in
                do {
                    guard let url else { throw error ?? Failure("Cannot read shared file.") }
                    let dest = dir.appendingPathComponent(url.lastPathComponent)
                    try FileManager.default.copyItem(at:url,to:dest)
                    continuation.resume(returning:dest)
                } catch { continuation.resume(throwing:error) }
            }
        }
    }
}
