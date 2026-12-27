import UIKit
import UniformTypeIdentifiers

final class ShareViewController: UIViewController {
    private let titleLabel = UILabel()
    private let statusLabel = UILabel()
    private let progressBar = UIProgressView(progressViewStyle: .default)
    private let closeButton = UIButton(type: .system)
    private var started = false
    private var activeTask: Task<Void, Never>?
    private var activeClient: Transfer?

    override func viewDidLoad() {
        super.viewDidLoad()
        overrideUserInterfaceStyle = .dark
        view.backgroundColor = RelayTheme.uiCanvas

        let card = UIView()
        card.backgroundColor = RelayTheme.uiSurface
        card.layer.cornerRadius = 14
        card.layer.borderWidth = 1
        card.layer.borderColor = RelayTheme.uiHairline.cgColor
        card.translatesAutoresizingMaskIntoConstraints = false

        titleLabel.text = "Relay"
        titleLabel.font = .systemFont(ofSize: 20, weight: .semibold)
        titleLabel.textColor = RelayTheme.uiPrimaryText

        statusLabel.text = "Preparing transfer…"
        statusLabel.font = .monospacedDigitSystemFont(ofSize: 15, weight: .regular)
        statusLabel.textColor = RelayTheme.uiSecondaryText
        statusLabel.numberOfLines = 0

        progressBar.progressTintColor = RelayTheme.uiAccentSignal
        progressBar.trackTintColor = RelayTheme.uiHairline
        progressBar.progress = 0

        closeButton.setTitle("Cancel", for: .normal)
        closeButton.setTitleColor(RelayTheme.uiPrimaryText, for: .normal)
        closeButton.titleLabel?.font = .systemFont(ofSize: 15, weight: .medium)
        closeButton.backgroundColor = RelayTheme.uiElevated
        closeButton.layer.cornerRadius = 10
        closeButton.layer.borderWidth = 1
        closeButton.layer.borderColor = RelayTheme.uiControlBorder.cgColor
        closeButton.addTarget(self, action: #selector(finish), for: .touchUpInside)
        closeButton.translatesAutoresizingMaskIntoConstraints = false
        closeButton.heightAnchor.constraint(equalToConstant: 46).isActive = true

        let stack = UIStackView(arrangedSubviews: [titleLabel, statusLabel, progressBar, closeButton])
        stack.axis = .vertical
        stack.spacing = 16
        stack.setCustomSpacing(8, after: titleLabel)
        stack.setCustomSpacing(20, after: progressBar)
        stack.translatesAutoresizingMaskIntoConstraints = false

        card.addSubview(stack)
        view.addSubview(card)

        NSLayoutConstraint.activate([
            card.centerYAnchor.constraint(equalTo: view.centerYAnchor),
            card.leadingAnchor.constraint(equalTo: view.safeAreaLayoutGuide.leadingAnchor, constant: 20),
            card.trailingAnchor.constraint(equalTo: view.safeAreaLayoutGuide.trailingAnchor, constant: -20),
            stack.topAnchor.constraint(equalTo: card.topAnchor, constant: 20),
            stack.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: -20),
            stack.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            stack.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -18)
        ])
    }

    @objc private func finish() {
        activeTask?.cancel()
        activeTask = nil
        activeClient?.session.invalidateAndCancel()
        activeClient = nil
        extensionContext?.completeRequest(returningItems: nil)
    }

    override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        guard !started else { return }
        started = true
        activeTask = Task {
            do {
                let client = try await Transfer.connectWithDiscovery()
                self.activeClient = client
                let providers = (extensionContext?.inputItems as? [NSExtensionItem] ?? []).flatMap { $0.attachments ?? [] }
                guard !providers.isEmpty else { throw Failure("Nothing to send.") }
                for (index, provider) in providers.enumerated() {
                    try Task.checkCancellation()
                    let prefix = providers.count > 1 ? "(\(index + 1)/\(providers.count)) " : ""
                    await MainActor.run {
                        self.statusLabel.textColor = RelayTheme.uiSecondaryText
                        self.statusLabel.text = providers.count > 1
                            ? "Preparing item \(index + 1) of \(providers.count)…"
                            : "Preparing file…"
                    }
                    let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
                    defer { try? FileManager.default.removeItem(at: dir) }
                    let staged = try await stage(provider, in: dir)
                    try await client.send(staged.url, kind: staged.kind) { value, fraction in
                        Task { @MainActor in
                            self.statusLabel.text = prefix + value
                            if let fraction {
                                self.progressBar.setProgress(Float(fraction), animated: true)
                            }
                        }
                    }
                }
                await MainActor.run {
                    self.progressBar.setProgress(1.0, animated: true)
                    self.statusLabel.textColor = RelayTheme.uiAccentSignal
                    self.statusLabel.text = "Saved on PC"
                    self.closeButton.setTitle("Close", for: .normal)
                }
                try? await Task.sleep(nanoseconds: 600_000_000)
                await MainActor.run { self.finish() }
            } catch is CancellationError {
                // User dismissed Share Sheet.
            } catch {
                await MainActor.run {
                    self.statusLabel.textColor = RelayTheme.uiDestructive
                    self.statusLabel.text = error.localizedDescription
                    self.closeButton.setTitle("Close", for: .normal)
                }
            }
        }
    }

    func stage(_ provider: NSItemProvider, in dir: URL) async throws -> (url: URL, kind: String) {
        if provider.hasItemConformingToTypeIdentifier(UTType.url.identifier) &&
            !provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
            let value = try await provider.loadItem(forTypeIdentifier: UTType.url.identifier, options: nil)
            if let link = value as? URL, !link.isFileURL {
                let out = dir.appendingPathComponent("Link.txt")
                try link.absoluteString.write(to: out, atomically: true, encoding: .utf8)
                return (out, "text")
            }
        }
        if provider.hasItemConformingToTypeIdentifier(UTType.plainText.identifier) &&
            !provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
            let value = try await provider.loadItem(forTypeIdentifier: UTType.plainText.identifier, options: nil)
            if let text = value as? String {
                let out = dir.appendingPathComponent("Clipboard.txt")
                try text.write(to: out, atomically: true, encoding: .utf8)
                return (out, "text")
            }
        }
        guard let type = provider.registeredTypeIdentifiers.first(where: { $0 != UTType.fileURL.identifier }) ?? provider.registeredTypeIdentifiers.first else {
            throw Failure("Unsupported file type.")
        }
        return try await withCheckedThrowingContinuation { continuation in
            provider.loadFileRepresentation(forTypeIdentifier: type) { url, error in
                do {
                    guard let url else { throw error ?? Failure("Cannot read shared file.") }
                    let safeName = RelayFilename.sanitizeForWindows(url.lastPathComponent, fallback: "SharedFile")
                    let dest = dir.appendingPathComponent(safeName)
                    try FileManager.default.copyItem(at: url, to: dest)
                    continuation.resume(returning: (dest, "file"))
                } catch { continuation.resume(throwing: error) }
            }
        }
    }
}
