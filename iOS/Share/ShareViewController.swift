import UIKit
import UniformTypeIdentifiers

final class ShareViewController: UIViewController {
    private let transferView = ShareTransferView(frame: .zero)
    private var close: UIButton { transferView.action }
    private var started = false
    private var transferTask: Task<Void, Never>?
    override func loadView() { view = transferView }

    override func viewDidLoad() {
        super.viewDidLoad()
        close.addTarget(self, action: #selector(closePressed), for: .touchUpInside)
    }
    @objc private func closePressed() {
        if let transferTask {
            transferTask.cancel()
            close.isEnabled = false
            transferView.showMessage("Stopping…")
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
                close.configuration?.title = "Close"
            }
            do {
                let providers = (extensionContext?.inputItems as? [NSExtensionItem] ?? []).flatMap { $0.attachments ?? [] }
                guard !providers.isEmpty else { throw Failure("Nothing to send.") }
                let saved = try Peer.load()
                let client = try await Transfer.connect(saved, preferredAddress: saved.rememberedAddress())
                defer { try? saved.rememberVerifiedAddress(client.peer.host) }
                try await sendBatch(providers, name: { $0.suggestedName }) { provider, position in
                    self.transferView.showMessage("Preparing item \(position) of \(providers.count)…")
                    try await withUploadStaging { folder in
                        let url = try await self.stage(provider, in: folder)
                        try await client.send(url, onReconnect: {
                            self.transferView.showMessage("Reconnecting to your PC…")
                        }, onPreparationProgress: { progress in
                            self.transferView.showProgress(name: progress.name, completed: progress.completed,
                                                           total: progress.total, checking: true)
                        }) { progress in
                            self.transferView.showProgress(name: progress.name, completed: progress.completed,
                                                           total: progress.total, checking: false)
                        }
                    }
                }
                transferView.showMessage(providers.count == 1 ? "Saved on PC" : "Saved \(providers.count) items on PC")
                close.isEnabled = false
                try await Task.sleep(for: .milliseconds(600))
                extensionContext?.completeRequest(returningItems: nil)
            } catch is CancellationError {
                transferView.showMessage("Transfer stopped.")
            } catch { transferView.showMessage(error.localizedDescription) }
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
