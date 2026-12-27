import Foundation

struct ReceivedWebLink: Identifiable {
    private static let maximumBytes = 4096
    let file: URL
    let address: URL
    let host: String
    var id: URL { file }

    init?(file: URL) {
        guard file.pathExtension.lowercased() == "txt",
              let values = try? file.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
              values.isRegularFile == true,
              let size = values.fileSize, size <= Self.maximumBytes,
              let handle = try? FileHandle(forReadingFrom: file) else { return nil }
        defer { try? handle.close() }
        guard let bytes = try? handle.read(upToCount: Self.maximumBytes + 1),
              bytes.count <= Self.maximumBytes,
              let text = String(data: bytes, encoding: .utf8) else { return nil }

        let candidate = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard candidate.rangeOfCharacter(from: .whitespacesAndNewlines.union(.controlCharacters)) == nil,
              !candidate.contains("\\"),
              let address = URL(string: candidate, encodingInvalidCharacters: false),
              let scheme = address.scheme?.lowercased(), scheme == "https" || scheme == "http",
              let host = address.host(percentEncoded: true), !host.isEmpty, !host.contains("%"),
              address.user() == nil, address.password() == nil else { return nil }

        self.file = file
        self.address = address
        self.host = host
    }
}
