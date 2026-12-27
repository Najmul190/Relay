import Darwin
import Foundation

@MainActor
final class LocalDiscovery: NSObject, @preconcurrency NetServiceBrowserDelegate, @preconcurrency NetServiceDelegate {
    private let browser = NetServiceBrowser()
    private var services: [NetService] = []
    private var addresses: [String] = []
    private var completion: CheckedContinuation<[String], Never>?
    private var deadline: Task<Void, Never>?

    static let serviceType = "_relaydrop._tcp."
    static let port = 48731
    nonisolated static let maxCandidates = 8

    static func addressesOnNetwork() async -> [String] {
        let search = LocalDiscovery()
        return await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                guard !Task.isCancelled else { continuation.resume(returning: []); return }
                search.start(continuation)
            }
        } onCancel: {
            Task { @MainActor in search.finish() }
        }
    }

    private func start(_ continuation: CheckedContinuation<[String], Never>) {
        completion = continuation
        browser.delegate = self
        browser.searchForServices(ofType: Self.serviceType, inDomain: "local.")
        deadline = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(3)) }
            catch { return }
            self?.finish()
        }
    }

    private func finish() {
        guard let completion else { return }
        self.completion = nil
        deadline?.cancel()
        browser.delegate = nil
        browser.stop()
        for service in services {
            service.delegate = nil
            service.stop()
        }
        completion.resume(returning: addresses)
    }

    func netServiceBrowser(_ browser: NetServiceBrowser, didNotSearch errorDict: [String: NSNumber]) {
        finish()
    }

    func netServiceBrowser(_ browser: NetServiceBrowser, didFind service: NetService, moreComing: Bool) {
        guard completion != nil, services.count < Self.maxCandidates else { return }
        services.append(service)
        service.delegate = self
        service.resolve(withTimeout: 2)
    }

    func netServiceDidResolveAddress(_ sender: NetService) {
        guard completion != nil, sender.port == Self.port else { return }
        for data in sender.addresses ?? [] {
            guard addresses.count < Self.maxCandidates else { break }
            guard data.count >= MemoryLayout<sockaddr_in>.size else { continue }
            let socket = data.withUnsafeBytes { $0.loadUnaligned(as: sockaddr_in.self) }
            guard socket.sin_family == AF_INET else { continue }
            var address = socket.sin_addr
            var buffer = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            guard inet_ntop(AF_INET, &address, &buffer, socklen_t(buffer.count)) != nil else { continue }
            let host = String(cString: buffer)
            if Self.isLocalCandidate(host), !addresses.contains(host) { addresses.append(host) }
        }
        if addresses.count == Self.maxCandidates { finish() }
    }

    nonisolated static func isLocalCandidate(_ host: String) -> Bool {
        var address = in_addr()
        guard inet_pton(AF_INET, host, &address) == 1 else { return false }
        let value = UInt32(bigEndian: address.s_addr)
        let a = value >> 24
        let b = (value >> 16) & 0xff
        return a == 10 || (a == 172 && (16...31).contains(b)) ||
            (a == 192 && b == 168) || (a == 169 && b == 254)
    }
}
