import Foundation
import zlib

/// One public snapshot for all viewers. Series and episode identifiers never leave the device.
public actor IntroDB {
    public static let shared = IntroDB(
        cache: URL.cachesDirectory.appending(path: "introdb-segments.csv.gz"),
        download: downloadSnapshot
    )

    private static let maximumDownload = 8 << 20
    private static let maximumCSV = 48 << 20
    private static let day: TimeInterval = 86_400
    private static let header = "imdb_id,is_movie,season,episode,segment,start_ms,end_ms,confidence,submission_count,updated_at"

    private let cache: URL
    private let download: @Sendable () async throws -> Data
    private var csv: Data?
    private var refreshAfter = Date.distantPast
    private var refresh: Task<Void, Never>?

    init(cache: URL, download: @escaping @Sendable () async throws -> Data) {
        self.cache = cache
        self.download = download
    }

    public func markers(imdbID: String, season: Int, episode: Int, duration: Double) async -> EpisodeMarkers {
        guard !Task.isCancelled, duration.isFinite, duration > 0, season >= 0, episode > 0,
              imdbID.hasPrefix("tt"), (3...16).contains(imdbID.utf8.count),
              imdbID.utf8.dropFirst(2).allSatisfy({ (48...57).contains($0) }) else { return .init() }
        if Date() >= refreshAfter, refresh == nil { load() }
        // A slow daily refresh can outlast the opening. Wait only when the cached edition has no usable markers.
        let cached = csv.map { Self.lookup(in: $0, imdbID: imdbID, season: season, episode: episode, duration: duration) }
            ?? EpisodeMarkers()
        guard cached == EpisodeMarkers(), let refresh else { return cached }
        await refresh.value
        guard let csv, !Task.isCancelled else { return .init() }
        return Self.lookup(in: csv, imdbID: imdbID, season: season, episode: episode, duration: duration)
    }

    private func load() {
        let now = Date()
        if csv == nil,
           let info = try? FileManager.default.attributesOfItem(atPath: cache.path),
           let size = info[.size] as? Int, size <= Self.maximumDownload,
           let modified = info[.modificationDate] as? Date, modified <= now,
           let data = try? Data(contentsOf: cache), let decoded = Self.decode(data) {
            csv = decoded
            refreshAfter = modified.addingTimeInterval(Self.day)
            if now < refreshAfter { return }
        }
        refresh = Task { await update() }
    }

    private func update() async {
        defer { refresh = nil }
        guard let data = try? await download(), let decoded = Self.decode(data) else {
            // A failed refresh keeps the last good snapshot and backs off across episode changes.
            refreshAfter = Date().addingTimeInterval(15 * 60)
            return
        }
        csv = decoded
        refreshAfter = Date().addingTimeInterval(Self.day)
        try? data.write(to: cache, options: .atomic)
    }

    private static func downloadSnapshot() async throws -> Data {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForResource = 15
        let session = URLSession(configuration: configuration)
        defer { session.invalidateAndCancel() }
        let url = URL(string: "https://data.introdb.app/latest/segments.csv.gz")!
        let (bytes, response) = try await session.bytes(from: url)
        guard (response as? HTTPURLResponse)?.statusCode == 200,
              response.expectedContentLength <= maximumDownload else { throw URLError(.badServerResponse) }
        var data = Data()
        data.reserveCapacity(Int(max(0, response.expectedContentLength)))
        for try await byte in bytes {
            guard data.count < maximumDownload else { throw URLError(.dataLengthExceedsMaximum) }
            data.append(byte)
        }
        return data
    }

    /// The gzip trailer gives the output size modulo 2^32. Cap the allocation and have zlib
    /// verify both the checksum and a single complete member that exactly fits the buffer.
    private static func decode(_ data: Data) -> Data? {
        guard (18...maximumDownload).contains(data.count) else { return nil }
        let size = data.suffix(4).withUnsafeBytes { Int(UInt32(littleEndian: $0.loadUnaligned(as: UInt32.self))) }
        guard (1...maximumCSV).contains(size) else { return nil }
        var stream = z_stream()
        guard inflateInit2_(&stream, 15 + 16, ZLIB_VERSION, Int32(MemoryLayout<z_stream>.size)) == Z_OK else { return nil }
        defer { inflateEnd(&stream) }
        var csv = Data(count: size)
        let valid = data.withUnsafeBytes { source in
            csv.withUnsafeMutableBytes { destination in
                stream.next_in = UnsafeMutablePointer(mutating: source.bindMemory(to: Bytef.self).baseAddress)
                stream.avail_in = uInt(source.count)
                stream.next_out = destination.bindMemory(to: Bytef.self).baseAddress
                stream.avail_out = uInt(destination.count)
                return inflate(&stream, Z_FINISH) == Z_STREAM_END && stream.avail_in == 0 && stream.avail_out == 0
            }
        }
        guard valid, csv.count > header.utf8.count + 2,
              csv.starts(with: (header + "\n").utf8) || csv.starts(with: (header + "\r\n").utf8) else { return nil }
        return csv
    }

    /// Search for the complete row key in bytes. Only the matching rows become strings, so
    /// loading the snapshot does not build a second in-memory catalog of every show.
    static func lookup(in csv: Data, imdbID: String, season: Int, episode: Int, duration: Double) -> EpisodeMarkers {
        let key = Data("\n\(imdbID),f,\(season),\(episode),".utf8)
        var offset = csv.startIndex
        var segments: [String: Range<Double>] = [:]
        while let match = csv.range(of: key, in: offset..<csv.endIndex) {
            offset = match.upperBound
            let row = csv[offset...].prefix(256).prefix { $0 != 10 }
            let fields = String(decoding: row, as: UTF8.self).split(separator: ",", omittingEmptySubsequences: false)
            guard let kind = fields.first, ["intro", "outro", "post-credits"].contains(kind) else { continue }
            guard row.count < 256, fields.count == 6, segments[String(kind)] == nil,
                  let start = Int(fields[1]), let end = Int(fields[2]), 0 <= start, start < end,
                  let confidence = Double(fields[3]), confidence > 0.5, confidence <= 1 else { return .init() }
            let lower = Double(start) / 1000, upper = Double(end) / 1000
            guard lower < duration, upper <= duration + 5 else { return .init() }
            segments[String(kind)] = lower..<upper
        }
        let intro = segments["intro"], outro = segments["outro"], scene = segments["post-credits"]
        // A later scene can legitimately move the file end beyond the end of the credits.
        // A mismatch otherwise suggests a different cut, so neither action is safe.
        if let last = scene ?? outro, abs(last.upperBound - duration) > 5 { return .init() }
        if let intro, intro.upperBound >= duration { return .init() }
        if let intro, let next = outro ?? scene, intro.upperBound > next.lowerBound { return .init() }
        if let outro {
            guard outro.lowerBound > 0 else { return .init() }
            if let scene, outro.upperBound > scene.lowerBound { return .init() }
            return .init(intro: intro, outro: outro.lowerBound..<min(duration, outro.upperBound))
        }
        return .init(intro: intro)
    }
}
