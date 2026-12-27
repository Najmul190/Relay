import Foundation

struct ReceivedFile: Identifiable {
    let url: URL
    let createdAt: Date?
    let size: Int?
    var id: URL { url }
    var name: String { url.lastPathComponent }

    var details: String {
        let bytes = size.map { ByteCountFormatter.string(fromByteCount: Int64($0), countStyle: .file) }
        let date = createdAt.map { $0.formatted(.dateTime.year().month(.abbreviated).day().hour().minute()) }
        return [bytes, date].compactMap { $0 }.joined(separator: " · ")
    }

    private static let keys: Set<URLResourceKey> = [.creationDateKey, .fileSizeKey, .isRegularFileKey]

    static func read(_ url: URL) -> Self {
        let info = try? url.resourceValues(forKeys: keys)
        return Self(url: url, createdAt: info?.creationDate, size: info?.isRegularFile == true ? info?.fileSize : nil)
    }

    func isNewer(than other: Self) -> Bool {
        (createdAt ?? .distantPast) > (other.createdAt ?? .distantPast)
    }

    static func list(in directory: URL) -> [Self] {
        let urls = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: Array(keys),
                                                                 options: .skipsHiddenFiles)) ?? []
        return urls.map(read).sorted { $0.isNewer(than: $1) }
    }

    static func matching(_ files: [Self], query: String) -> [Self] {
        let name = query.trimmingCharacters(in: .whitespacesAndNewlines)
        return name.isEmpty ? files : files.filter { $0.name.localizedStandardContains(name) }
    }
}
