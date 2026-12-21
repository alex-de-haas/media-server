import Foundation
import Testing
@testable import MediaKit

@Suite("IntroDB episode timings")
struct IntroDBTests {
    private func lookup(_ rows: String, duration: Double = 60) -> EpisodeMarkers {
        IntroDB.lookup(in: Data(("header\n" + rows).utf8), imdbID: "tt1234567", season: 1, episode: 2, duration: duration)
    }

    @Test("The full episode key and segment type select the exact millisecond ranges")
    func matching() {
        let rows = """
            tt1234567,t,1,2,outro,1000,60000,1,1,date
            tt1234567,f,1,20,intro,0,5000,1,1,date
            tt1234567,f,2,2,intro,0,5000,1,1,date
            tt12345678,f,1,2,intro,0,5000,1,1,date
            tt1234567,f,1,2,recap,0,2500,1,1,date
            tt1234567,f,1,2,intro,2512,10672,1,1,date
            tt1234567,f,1,2,outro,53231,60000,1,1,date
            """
        #expect(lookup(rows) == EpisodeMarkers(intro: 2.512..<10.672, outro: 53.231..<60))
        #expect(lookup(rows, duration: 66) == EpisodeMarkers())
        #expect(lookup(rows, duration: 55).outro == 53.231..<55)
    }

    @Test("An intro can stand alone and a post-credits scene can establish the edition length")
    func partial() {
        let intro = "tt1234567,f,1,2,intro,0,12000,1,1,date"
        let credits = "tt1234567,f,1,2,outro,41000,53000,1,1,date"
        let scene = "tt1234567,f,1,2,post-credits,53000,60000,1,1,date"
        #expect(lookup(intro) == EpisodeMarkers(intro: 0..<12))
        #expect(lookup(credits) == EpisodeMarkers())
        #expect(lookup(credits + "\r\n" + scene) == EpisodeMarkers(outro: 41..<53))
        #expect(lookup(scene) == EpisodeMarkers())
    }

    @Test("Ambiguous, overlapping, malformed and out-of-bounds markers never offer an action", arguments: [
        "intro,1000,1000,1,1,date", "intro,-1,1000,1,1,date", "intro,0,60000,1,1,date",
        "intro,NaN,5000,1,1,date", "intro,0,5000,0.5,2,date", "outro,0,60000,1,1,date",
        "outro,60001,62000,1,1,date", "outro,55000,66000,1,1,date",
        "intro,0,10000,1,1,date\ntt1234567,f,1,2,intro,0,5000,1,1,date",
        "intro,0,10000,1,1,date\ntt1234567,f,1,2,outro,9000,60000,1,1,date",
    ])
    func invalid(_ row: String) {
        #expect(lookup("tt1234567,f,1,2," + row) == EpisodeMarkers())
    }

    // A gzipped CSV with the public header and two synthetic rows for tt1234567 S01E01.
    private static let gzip = Data(base64Encoded:
        "H4sIAAAAAAAA/4WLsQ6DMAxE936LqexQQOU7OnWJAgmVh8QIO/3+kq4dqpPudNJ7nOPiOQKrz/LmBJqCSoG0s0ps95VTMVALh/mskEpss0rZOKaynkhdMquyFL9KPdm6x2Ap+mAXM3L9bRgn2IDOcLFDAGFARKDrt8GhGzucOtc/6D4TzQM+f0ypzaSpKQ7/6h/6UEwF2AAAAA==")!

    private actor Source {
        private(set) var requests = 0

        func download() throws -> Data {
            requests += 1
            if requests > 1 { throw URLError(.notConnectedToInternet) }
            return IntroDBTests.gzip
        }
    }

    @Test("Concurrent requests share a refresh, a fresh disk hit needs no network and an offline refresh keeps good data")
    func cache() async throws {
        let file = URL.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        let source = Source()
        let download: @Sendable () async throws -> Data = { try await source.download() }
        let db = IntroDB(cache: file, download: download)
        let expected = EpisodeMarkers(intro: 0..<5, outro: 17..<20)
        #expect(await db.markers(imdbID: "wrong", season: 1, episode: 1, duration: 20) == EpisodeMarkers())
        #expect(await db.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: .nan) == EpisodeMarkers())
        #expect(await source.requests == 0)
        async let first = db.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20)
        async let second = db.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20)
        let results = await [first, second]
        #expect(results == [expected, expected])
        let fresh = IntroDB(cache: file, download: download)
        #expect(await fresh.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20) == expected)
        #expect(await source.requests == 1)
        try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -90_000)], ofItemAtPath: file.path)
        let stale = IntroDB(cache: file, download: download)
        #expect(await stale.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20) == expected)
        #expect(await stale.markers(imdbID: "tt1234567", season: 1, episode: 2, duration: 20) == EpisodeMarkers())
        #expect(await stale.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20) == expected)
        #expect(await source.requests == 2)
    }

    @Test("Stale disk and memory hits return during one slow refresh, and a miss gets the new snapshot")
    func slowRefresh() async throws {
        let file = URL.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        // The stale snapshot has only S01E02. The refresh adds S01E01.
        let old = Data(base64Encoded:
            "H4sIAAAAAAAA/x2Kuw6DMAwAd77FVE54qXxHpy5RwKbyEAdh0+8vdLnTSSeFliQEYqnUrzAYZ6sKvItVuvNTWB3M8+GpGLDSrbXqJsS6Xsu5FDGTqmmt5/WeO2VnStkb9xC7fhgn2CBABFE/KiD0iAjh8SdEjGOLUxu7V3jOIcwDvpsffl1jTJkAAAA=")!
        try old.write(to: file)
        try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -90_000)], ofItemAtPath: file.path)
        let source = Source()
        let started = AsyncStream<Void>.makeStream()
        let release = AsyncStream<Void>.makeStream()
        let watchdog = Task {
            try await Task.sleep(for: .seconds(5))
            Issue.record("A cached hit blocked on the refresh or failed to start it")
            started.continuation.finish()
            release.continuation.finish()
        }
        defer { watchdog.cancel() }
        let db = IntroDB(cache: file) {
            let data = try await source.download()
            started.continuation.finish()
            for await _ in release.stream {}
            return data
        }
        #expect(await db.markers(imdbID: "tt1234567", season: 1, episode: 2, duration: 20).intro == 0..<4)
        for await _ in started.stream {}
        #expect(await db.markers(imdbID: "tt1234567", season: 1, episode: 2, duration: 20).intro == 0..<4)
        release.continuation.finish()
        #expect(await db.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20).intro == 0..<5)
        #expect(await source.requests == 1)
    }

    @Test("Damaged or oversized gzip data cannot replace a cached snapshot")
    func damaged() async throws {
        let file = URL.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        try Self.gzip.write(to: file)
        try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -90_000)], ofItemAtPath: file.path)
        var damaged = Self.gzip
        damaged[damaged.count - 8] ^= 1
        let oversized = Self.gzip.dropLast(4) + Data(repeating: 255, count: 4)
        for invalid in [damaged, oversized, Data()] {
            let db = IntroDB(cache: file, download: { invalid })
            #expect(await db.markers(imdbID: "tt1234567", season: 1, episode: 2, duration: 20) == EpisodeMarkers())
            #expect(await db.markers(imdbID: "tt1234567", season: 1, episode: 1, duration: 20).outro == 17..<20)
            #expect(try Data(contentsOf: file) == Self.gzip)
        }
    }
}
