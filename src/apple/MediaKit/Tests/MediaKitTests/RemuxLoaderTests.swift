import AVFoundation
import Foundation
import Testing

@testable import MediaKit

@Suite("Loader delivery lifecycle", .serialized)
struct RemuxLoaderTests {
    @Test("Only a local MP4 with a fixed, range-addressable representation qualifies")
    func localRangeSource() {
        let local = URL(string: "http://192.168.0.2/movie.mp4")!
        let remote = URL(string: "https://media.example.org/movie.mp4")!
        let headers = ["Content-Length": "123", "Accept-Ranges": "bytes",
                       "Content-Type": "video/mp4", "ETag": "\"v1\""]
        func eligible(_ url: URL, fields: [String: String], redirect: URL? = nil) -> Bool {
            let head = HTTPURLResponse(url: redirect ?? url, statusCode: 200, httpVersion: nil, headerFields: fields)!
            return RemuxLoader.supportsOnDemand(origin: url, response: head)
        }
        #expect(eligible(local, fields: headers))
        #expect(!eligible(remote, fields: headers))
        #expect(!eligible(local, fields: headers, redirect: remote))
        for key in headers.keys {
            var incomplete = headers
            incomplete.removeValue(forKey: key)
            #expect(!eligible(local, fields: incomplete))
        }
        for (field, value) in ["Content-Length": "0", "Accept-Ranges": "none", "Content-Type": "text/html"] {
            var changed = headers
            changed[field] = value
            #expect(!eligible(local, fields: changed))
        }
    }

    @Test("Synthetic full coverage does not starve an on-demand open read", arguments: [true, false])
    func coverageAndDelivery(local: Bool) async throws {
        let fixture = Fixture(total: 256, local: local)
        defer { fixture.loader.stop() }
        let request = Request(offset: 0, length: 0, toEnd: true)
        await fixture.onQueue { _ = fixture.loader.accept(request) }
        let fill = try await fixture.network.range(start: 0)
        fixture.loader.playerHolds(seconds: 7_724, duration: 7_768)
        let advertised = await fixture.onQueue { request.onDemand }
        #expect(advertised == local)
        #expect(fixture.loader.makeSnapshot().onDemand == local)
        #expect(fixture.loader.makeSnapshot().deliveryPaused == !local)
        fill.answer(total: 256, start: 0, count: 64)
        try await fixture.until { fixture.loader.makeSnapshot().windowBytes == 64 || request.currentOffset == 64 }
        if !local {
            #expect(await fixture.onQueue { request.bytes.isEmpty })
            fixture.loader.playerHolds(seconds: 1)
        }
        try await fixture.until { request.currentOffset == 64 }
        #expect(await fixture.onQueue { request.bytes } == payload(start: 0, count: 64))
    }

    @MainActor
    @Test("The diagnostic chart switches units only for the on-demand cache")
    func cacheChart() async throws {
        let size = 1 << 20
        let fixture = Fixture(total: size, budget: size, local: true)
        let diagnostics = PlaybackDiagnostics()
        defer { diagnostics.stop(); fixture.loader.stop() }
        let request = Request(offset: 0, length: 1)
        await fixture.onQueue { _ = fixture.loader.accept(request) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: size, start: 0, count: size, piece: size)
        try await fixture.until { fixture.loader.makeSnapshot().windowBytes == size }
        let item = AVPlayerItem(url: URL(string: "https://example.invalid/movie.mp4")!)
        diagnostics.loader = fixture.loader
        diagnostics.start(observing: item)
        #expect(diagnostics.samples.last?.cacheAheadMiB == 1)
        diagnostics.loader = nil
        diagnostics.start(observing: item)
        #expect(diagnostics.samples.last?.cacheAheadMiB == nil)
    }

    @Test("An open-ended reader continues beyond the first full window with exact bytes")
    func openEndedRefills() async throws {
        let fixture = Fixture(total: 256)
        defer { fixture.loader.stop() }
        let request = Request(offset: 0, length: 0, toEnd: true)
        await fixture.onQueue { _ = fixture.loader.accept(request) }

        for start in stride(from: 0, to: 256, by: 64) {
            let connection = try await fixture.network.range(start: start)
            connection.answer(total: 256, start: start, count: 64)
            try await fixture.until { request.currentOffset >= Int64(start + 64) }
            fixture.loader.playerHolds(seconds: 0)
        }
        try await fixture.until { request.finished }
        let bytes = await fixture.onQueue { request.bytes }
        #expect(bytes == payload(start: 0, count: 256))
        #expect(fixture.loader.makeSnapshot().serverRequests == 4)
        #expect(fixture.loader.makeSnapshot().asides == 0)
    }

    @Test("A late aside response cannot duplicate bytes already served by a moved window")
    func asideOwnsDelivery() async throws {
        let fixture = Fixture(total: 1_024, quiet: 0.1)
        defer { fixture.loader.stop() }
        let initial = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(initial) }
        let first = try await fixture.network.range(start: 0)
        first.answer(total: 1_024, start: 0, count: 64)
        try await fixture.until { initial.finished }

        // A large speculative reader gets its own HTTP response, which we delay.
        let speculative = Request(offset: 200, length: 2_000_000)
        await fixture.onQueue { _ = fixture.loader.accept(speculative) }
        let aside = try await fixture.network.range(start: 200)
        #expect(fixture.loader.makeSnapshot().restarts == 0)

        // The viewer seeks to the same area, and the reader at the start falls quiet: two reads look
        // like a probe and are fetched on their own, the third shows a reader there, and the window
        // restarts for it. It arrives before the aside does.
        try await Task.sleep(for: .milliseconds(200))
        for (offset, occurrence) in [(200, 1), (208, 0)] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset, occurrence: occurrence)
            alone.answer(total: 1_024, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        let settled = Request(offset: 216, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(settled) }
        let fill = try await fixture.network.range(start: 216)
        fill.answer(total: 1_024, start: 216, count: 64)
        try await fixture.until { settled.finished }
        let before = await fixture.onQueue { speculative.bytes.count }
        #expect(before == 0)

        aside.answer(total: 1_024, start: 200, count: 824)
        try await fixture.until { speculative.finished }
        let bytes = await fixture.onQueue { speculative.bytes }
        #expect(bytes == payload(start: 200, count: 824))
        let details = fixture.loader.makeSnapshot()
        #expect(details.asideBehind == 0)
        #expect(details.asideAhead == 3)
        #expect(details.asideSmall == 3)
        #expect(details.asideRequestedBytes == 840)
        #expect(details.lastRestart?.windowStart == 0)
        #expect(details.lastRestart?.windowEnd == 64)
        #expect(details.lastRestart?.offset == 216)
        #expect(details.lastRestart?.requestedLength == 8)
        #expect(details.lastRestart?.toEnd == false)
    }

    @Test("A parallel small read and cancellation can interleave with a large cache hit")
    func parallelReadsDuringDelivery() async throws {
        let size = 2 << 20
        let fixture = Fixture(total: size, budget: size)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 1)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: size, start: 0, count: size, piece: 64 << 10)
        try await fixture.until { fixture.loader.makeSnapshot().windowBytes == size }

        let video = Request(offset: 0, length: size)
        let audio = Request(offset: 512 << 10, length: 64 << 10)
        let partial = await fixture.onQueue {
            _ = fixture.loader.accept(video)
            _ = fixture.loader.accept(audio)
            fixture.loader.cancel(video)
            return video.bytes.count
        }
        let result = await fixture.onQueue { (video.bytes.count, video.finished, audio.bytes, audio.finished) }
        // Registering another reader must not advance the old one before its continuation.
        #expect(partial == 64 << 10)
        #expect(result.0 == partial && !result.1)
        #expect(result.3)
        #expect(result.2 == payload(start: 512 << 10, count: 64 << 10))
        #expect(fixture.loader.makeSnapshot().outstanding == 0)
        #expect(fixture.loader.makeSnapshot().asides == 0)
    }

    @Test("A full player invalidates outstanding grants, and an underfilled player resumes between samples")
    func pacedDelivery() async throws {
        let size = 5 << 20
        let fixture = Fixture(total: size, budget: size)
        defer { fixture.loader.stop() }
        fixture.loader.playerHolds(seconds: 20)
        let stream = Request(offset: 0, length: 0, toEnd: true)
        await fixture.onQueue { _ = fixture.loader.accept(stream) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: size, start: 0, count: size, piece: 1 << 20)
        try await fixture.until { fixture.loader.makeSnapshot().windowBytes == size }

        fixture.loader.playerHolds(seconds: 5)
        try await fixture.until { stream.currentOffset >= 2 << 20 }
        fixture.loader.playerHolds(seconds: 20)
        let paused = await fixture.onQueue { stream.currentOffset }
        try await Task.sleep(for: .milliseconds(200))
        let after = await fixture.onQueue { stream.currentOffset }
        #expect(paused == 2 << 20)
        #expect(after == paused)

        // The next sample grants 2 MiB now and another slice without a new player reading.
        fixture.loader.playerHolds(seconds: 5)
        try await fixture.until { stream.finished }
        let bytes = await fixture.onQueue { stream.bytes }
        #expect(bytes == payload(start: 0, count: size))
        #expect(fixture.loader.makeSnapshot().asides == 0)
    }

    @Test("Concurrent open requests share each grant while bounded cache reads continue",
          arguments: [(5.0, 2, 1), (2.9, 16, 2)])
    func sharedGrant(_ seconds: Double, _ expectedMiB: Int, _ expectedFetches: Int) async throws {
        let total = 64 << 20
        let fixture = Fixture(total: total)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 1)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: total, start: 0, count: 64)
        try await fixture.until { first.finished }

        let left = Request(offset: 16 << 20, length: 0, toEnd: true)
        let right = Request(offset: 32 << 20, length: 0, toEnd: true)
        let cached = Request(offset: 8, length: 8)
        fixture.loader.playerHolds(seconds: 20)
        await fixture.onQueue {
            _ = fixture.loader.accept(left)
            _ = fixture.loader.accept(right)
            // Queue both readings together so only one grant can run.
            fixture.loader.playerHolds(seconds: seconds)
            fixture.loader.playerHolds(seconds: 20)
        }
        let bytes = await fixture.onQueue {
            _ = fixture.loader.accept(cached)
            return cached.bytes
        }
        let snapshot = fixture.loader.makeSnapshot()
        #expect(snapshot.deliveryPaused)
        #expect(snapshot.asideRequestedBytes == Int64(expectedMiB << 20))
        #expect(snapshot.asides == expectedFetches)
        #expect(bytes == payload(start: 8, count: 8))
        #expect(snapshot.outstanding == 2)
        await fixture.onQueue {
            fixture.loader.cancel(left)
            fixture.loader.cancel(right)
        }
    }

    @Test("Midpoint probes cannot evict an active open-ended read")
    func openReaderAndMidpoint() async throws {
        let fixture = Fixture(total: 2_048)
        defer { fixture.loader.stop() }
        let stream = Request(offset: 0, length: 0, toEnd: true)
        fixture.loader.playerHolds(seconds: 20)
        await fixture.onQueue { _ = fixture.loader.accept(stream) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 2_048, start: 0, count: 64)
        try await fixture.until { fixture.loader.makeSnapshot().windowBytes == 64 }

        // tvOS 27 made three consecutive 64 KiB reads halfway through the film at startup.
        for offset in [1_024, 1_032, 1_040] {
            let probe = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(probe) }
            let snapshot = fixture.loader.makeSnapshot()
            try #require(snapshot.restarts == 0)
            try #require(snapshot.windowBytes == 64)
            let aside = try await fixture.network.range(start: offset)
            aside.answer(total: 2_048, start: offset, count: 8)
            try await fixture.until { probe.finished }
        }
        fixture.loader.playerHolds(seconds: 0)
        try await fixture.until { stream.currentOffset >= 64 }
        let received = await fixture.onQueue { stream.bytes }
        #expect(received == payload(start: 0, count: 64))
        #expect(fixture.loader.makeSnapshot().asideBehind == 0)
    }

    @Test("A speculative reader inside the window cannot evict the next small play-head read")
    func speculativeDoesNotEvict() async throws {
        let fixture = Fixture(total: 1_024, budget: 256)
        defer { fixture.loader.stop() }
        let initial = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(initial) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 1_024, start: 0, count: 256)
        try await fixture.until { initial.finished }
        let speculative = Request(offset: 128, length: 2_000_000)
        await fixture.onQueue { _ = fixture.loader.accept(speculative) }
        try await fixture.until { speculative.currentOffset >= 256 }
        let next = Request(offset: 8, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(next) }
        try await fixture.until { next.finished }
        let bytes = await fixture.onQueue { next.bytes }
        #expect(bytes == payload(start: 8, count: 8))
        #expect(fixture.loader.makeSnapshot().restarts == 0)
    }

    @Test("A reader a little behind the window is carried aside; one farther back restarts it a tail earlier")
    func stepsBackward() async throws {
        // The window keeps sixteen bytes behind the lowest reader. A reader's third read at 216, out
        // of the initial window's reach, restarts it a tail before: [200, 264).
        let fixture = Fixture(total: 1_024, budget: 64, tail: 16, quiet: 0.1)
        defer { fixture.loader.stop() }
        for offset in [200, 208] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset)
            alone.answer(total: 1_024, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        let settling = Request(offset: 216, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(settling) }
        let fill = try await fixture.network.range(start: 200, occurrence: 1)
        fill.answer(total: 1_024, start: 200, count: 64)
        try await fixture.until { settling.finished }
        #expect(fixture.loader.makeSnapshot().restarts == 1)

        // A step back of eight bytes — within the tail — is fetched on its own, and the window stays.
        let step = Request(offset: 192, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(step) }
        let aside = try await fixture.network.range(start: 192)
        aside.answer(total: 1_024, start: 192, count: 8)
        try await fixture.until { step.finished }
        let stepped = await fixture.onQueue { step.bytes }
        #expect(stepped == payload(start: 192, count: 8))
        #expect(fixture.loader.makeSnapshot().restarts == 1)

        try await Task.sleep(for: .milliseconds(200))
        // A step back past the tail is a seek: its first reads are fetched on their own, the third
        // shows a reader there — the lowest still reading — and the window restarts a tail before it.
        for offset in [100, 108] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset)
            alone.answer(total: 1_024, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        #expect(fixture.loader.makeSnapshot().restarts == 1)
        let settled = Request(offset: 116, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(settled) }
        let refill = try await fixture.network.range(start: 100, occurrence: 1)
        refill.answer(total: 1_024, start: 100, count: 64)
        try await fixture.until { settled.finished }
        let sought = await fixture.onQueue { settled.bytes }
        #expect(sought == payload(start: 116, count: 8))
        #expect(fixture.loader.makeSnapshot().restarts == 2)
        #expect(fixture.loader.makeSnapshot().lastRestart?.offset == 116)
    }

    @Test("Repeated backward reads cannot take the window from an active reader", arguments: [false, true])
    func probeBehind(_ atStart: Bool) async throws {
        let fixture = Fixture(total: 2_048, budget: 64, tail: 16, quiet: atStart ? 0.1 : 0.4)
        defer { fixture.loader.stop() }
        for offset in [1_000, 1_008] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset)
            alone.answer(total: 2_048, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        let settling = Request(offset: 1_016, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(settling) }
        let fill = try await fixture.network.range(start: 1_000, occurrence: 1)
        fill.answer(total: 2_048, start: 1_000, count: 64)
        try await fixture.until { settling.finished }
        #expect(fixture.loader.makeSnapshot().restarts == 1)

        // A third read used to evict the current window even while it was active.
        // The beginning of the file is probed even between bursts of play-head reads.
        if atStart { try await Task.sleep(for: .milliseconds(200)) }
        for offset in (atStart ? [8, 16, 24, 32] : [100, 108, 116, 124]) {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset)
            alone.answer(total: 2_048, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        let next = Request(offset: 1_024, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(next) }
        try await fixture.until { next.finished }
        let bytes = await fixture.onQueue { next.bytes }
        #expect(bytes == payload(start: 1_024, count: 8))
        let details = fixture.loader.makeSnapshot()
        #expect(details.restarts == 1)
        #expect(details.asideBehind == 4)
        // The probe does not stop the trim either: the window still stands behind the play head.
        #expect(details.aheadBytes == 40)
    }

    @Test("A settled reader far ahead does not move the window while the play head still reads")
    func probeFarAhead() async throws {
        let fixture = Fixture(total: 2_048, budget: 64)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 2_048, start: 0, count: 64)
        try await fixture.until { first.finished }
        let second = Request(offset: 8, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(second) }
        try await fixture.until { second.finished }

        // Two reads far ahead, as AVFoundation makes at the middle of a film: each is fetched on its
        // own, and neither moves the window away from the reader at the play head.
        let probe = Request(offset: 1_000, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(probe) }
        let alone = try await fixture.network.range(start: 1_000)
        alone.answer(total: 2_048, start: 1_000, count: 8)
        try await fixture.until { probe.finished }
        let again = Request(offset: 1_008, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(again) }
        let aside = try await fixture.network.range(start: 1_008)
        aside.answer(total: 2_048, start: 1_008, count: 8)
        try await fixture.until { again.finished }
        #expect(fixture.loader.makeSnapshot().restarts == 0)

        let third = Request(offset: 16, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(third) }
        try await fixture.until { third.finished }
        let bytes = await fixture.onQueue { third.bytes }
        #expect(bytes == payload(start: 16, count: 8))
        let details = fixture.loader.makeSnapshot()
        #expect(details.restarts == 0)
        // The probe never settled: the play head is the only reader.
        #expect(details.readers == 1)
        #expect(details.readerSpread == 0)
    }

    @Test("A reader the window serves keeps it there before it has settled, whoever settles first")
    func youngReaderKeepsTheWindow() async throws {
        let fixture = Fixture(total: 2_048, budget: 64)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 2_048, start: 0, count: 64)
        try await fixture.until { first.finished }

        // The speculative reader settles far ahead while the play head has read only once.
        for offset in [1_000, 1_008, 1_016] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset)
            alone.answer(total: 2_048, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        #expect(fixture.loader.makeSnapshot().restarts == 0)
        #expect(fixture.loader.makeSnapshot().windowBytes == 64)

        // The play head's second read is still answered from the window, which was neither moved
        // nor trimmed past it: no separate fetch behind, none more ahead.
        let second = Request(offset: 8, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(second) }
        try await fixture.until { second.finished }
        let bytes = await fixture.onQueue { second.bytes }
        #expect(bytes == payload(start: 8, count: 8))
        let details = fixture.loader.makeSnapshot()
        #expect(details.restarts == 0)
        #expect(details.asideBehind == 0)
        #expect(details.asideAhead == 3)
    }

    @Test("A forward seek restarts the window once the reader it left behind falls quiet")
    func forwardSeek() async throws {
        let fixture = Fixture(total: 2_048, budget: 64, quiet: 1)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 2_048, start: 0, count: 64)
        try await fixture.until { first.finished }
        for offset in [8, 16] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            try await fixture.until { read.finished }
        }

        // The seek's reads are fetched on their own while the reader it left behind is still fresh,
        // even once they are more than a probe's worth.
        for offset in [1_000, 1_008, 1_016] {
            let read = Request(offset: Int64(offset), length: 8)
            await fixture.onQueue { _ = fixture.loader.accept(read) }
            let alone = try await fixture.network.range(start: offset)
            alone.answer(total: 2_048, start: offset, count: 8)
            try await fixture.until { read.finished }
        }
        #expect(fixture.loader.makeSnapshot().restarts == 0)
        #expect(fixture.loader.makeSnapshot().readers == 2)

        // Once the reader left behind has been quiet, the reader at the seek is the lowest still
        // reading, and its next read restarts the window there.
        try await Task.sleep(for: .milliseconds(1_500))
        let next = Request(offset: 1_024, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(next) }
        let refill = try await fixture.network.range(start: 1_024)
        refill.answer(total: 2_048, start: 1_024, count: 64)
        try await fixture.until { next.finished }
        let bytes = await fixture.onQueue { next.bytes }
        #expect(bytes == payload(start: 1_024, count: 8))
        let details = fixture.loader.makeSnapshot()
        #expect(details.restarts == 1)
        #expect(details.lastRestart?.offset == 1_024)
        #expect(details.readers == 1)
    }

    @Test("Cancelling an aside cancels its HTTP task and prevents delivery")
    func cancellation() async throws {
        let fixture = Fixture(total: 1_024)
        defer { fixture.loader.stop() }
        let initial = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(initial) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 1_024, start: 0, count: 64)
        try await fixture.until { initial.finished }
        let request = Request(offset: 200, length: 2_000_000)
        await fixture.onQueue { _ = fixture.loader.accept(request) }
        let aside = try await fixture.network.range(start: 200)
        await fixture.onQueue { fixture.loader.cancel(request) }
        try await waitUntil { aside.wasStopped }
        let bytes = await fixture.onQueue { request.bytes }
        #expect(bytes.isEmpty)
        #expect(fixture.loader.makeSnapshot().outstanding == 0)
    }

    @Test("A speculative request just past a full window is fetched instead of waiting forever")
    func fullWindowAhead() async throws {
        let fixture = Fixture(total: 1_024)
        defer { fixture.loader.stop() }
        let initial = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(initial) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 1_024, start: 0, count: 64)
        try await fixture.until { initial.finished }
        let request = Request(offset: 80, length: 2_000_000)
        await fixture.onQueue { _ = fixture.loader.accept(request) }
        let aside = try await fixture.network.range(start: 80)
        aside.answer(total: 1_024, start: 80, count: 944)
        try await fixture.until { request.finished }
        let bytes = await fixture.onQueue { request.bytes }
        #expect(bytes == payload(start: 80, count: 944))
        #expect(fixture.loader.makeSnapshot().restarts == 0)
    }

    @Test("A fill whose connection dropped is resumed from the window's end, a moment later")
    func refillAfterDrop() async throws {
        // Kilobytes rather than bytes: the session hands a protocol's data on in batches, and a fill of
        // a few dozen bytes reaches the loader only once the load ends — which a dropped one never does.
        let budget = 256 << 10
        let half = budget / 2
        let fixture = Fixture(total: 1 << 20, budget: budget)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }

        // The fill promises the whole window, delivers half of it, and then the connection goes.
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 1 << 20, start: 0, count: budget, delivering: half, piece: 4 << 10)
        try await fixture.until { first.finished }
        try await waitUntil { fixture.loader.makeSnapshot().windowBytes == half }
        let dropped = ContinuousClock.now
        fill.drop()

        // Not at once — a server that just dropped a connection is not helped by another one
        // immediately — and nothing else prompts it: no request arrives in the meantime. The retry
        // begins where the window ends and asks for exactly the room.
        let refill = try await fixture.network.range(start: half)
        #expect(ContinuousClock.now - dropped >= .milliseconds(950))
        #expect(refill.request.value(forHTTPHeaderField: "Range") == "bytes=\(half)-\(budget - 1)")

        // What arrived is kept, and the window still answers from it while the refill is out ...
        let kept = Request(offset: 8, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(kept) }
        try await fixture.until { kept.finished }
        let keptBytes = await fixture.onQueue { kept.bytes }
        #expect(keptBytes == payload(start: 8, count: 8))
        #expect(fixture.loader.makeSnapshot().serverRequests == 2)
        #expect(fixture.loader.makeSnapshot().asides == 0)

        // ... and goes on from the refill once it lands, with no fetch of its own for either read.
        refill.answer(total: 1 << 20, start: half, count: half, piece: 4 << 10)
        let resumed = Request(offset: Int64(half), length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(resumed) }
        try await fixture.until { resumed.finished }
        let resumedBytes = await fixture.onQueue { resumed.bytes }
        #expect(resumedBytes == payload(start: half, count: 8))
        let details = fixture.loader.makeSnapshot()
        #expect(details.serverRequests == 2)
        #expect(details.asides == 0)
        #expect(details.restarts == 0)
        #expect(details.outstanding == 0)
    }
    @Test("Disk cache serves a short backward seek without another server request")
    func diskSeek() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let fixture = Fixture(total: 256, budget: 128, tail: 32, diskRoot: root)
        defer { fixture.loader.stop() }
        let first = Request(offset: 48, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 256, start: 0, count: 128)
        try await fixture.until { first.finished }
        let backward = Request(offset: 32, length: 16)
        await fixture.onQueue { _ = fixture.loader.accept(backward) }
        try await fixture.until { backward.finished }
        #expect(await fixture.onQueue { backward.bytes } == payload(start: 32, count: 16))
        let snapshot = fixture.loader.makeSnapshot()
        #expect(snapshot.diskCache)
        #expect(snapshot.serverRequests == 1)
        #expect(snapshot.restarts == 0)
        #expect(snapshot.cacheReadBytes == 24)
    }

    @Test("A disk read failure resumes at the owed offset through bounded RAM")
    func diskReadFallback() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let fixture = Fixture(total: 256, diskRoot: root)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 256, start: 0, count: 64)
        try await fixture.until { first.finished }
        let session = try #require(FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil).first)
        let handle = try FileHandle(forWritingTo: session.appendingPathComponent("0.bytes"))
        try handle.truncate(atOffset: 0)
        try handle.close()
        let next = Request(offset: 8, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(next) }
        let retry = try await fixture.network.range(start: 8)
        retry.answer(total: 256, start: 8, count: 64)
        try await fixture.until { next.finished }
        #expect(await fixture.onQueue { next.bytes } == payload(start: 8, count: 8))
        let snapshot = fixture.loader.makeSnapshot()
        #expect(!snapshot.diskCache)
        #expect(snapshot.cacheFailures == 1)
        #expect(!FileManager.default.fileExists(atPath: session.path))
    }

    @Test("An unwritable cache root falls back before playback starts")
    func diskCreationFallback() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try Data([0]).write(to: root)
        defer { try? FileManager.default.removeItem(at: root) }
        let fixture = Fixture(total: 256, diskRoot: root)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 256, start: 0, count: 64)
        try await fixture.until { first.finished }
        #expect(await fixture.onQueue { first.bytes } == payload(start: 0, count: 8))
        #expect(!fixture.loader.makeSnapshot().diskCache)
        #expect(fixture.loader.makeSnapshot().cacheFailures == 1)
    }

    @Test("A cached multi-megabyte request drains in bounded reads without a timer tick")
    func boundedDiskReads() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let size = 3 << 20
        let fixture = Fixture(total: size, budget: size, diskRoot: root)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: size, start: 0, count: size, piece: 64 << 10)
        try await waitUntil { fixture.loader.makeSnapshot().networkBytes == size }
        let large = Request(offset: 0, length: size)
        await fixture.onQueue { _ = fixture.loader.accept(large) }
        try await fixture.until { large.finished }
        #expect(await fixture.onQueue { large.bytes } == payload(start: 0, count: size))
        #expect(await fixture.onQueue { large.maximumDelivery } <= 64 << 10)
    }

    @Test("Duration grows disk prefetch independently of player delivery, within capacity",
          arguments: [(100_000, 36_000, 30_000), (10_000, 10_000, 8_334)])
    func diskDurationBudget(_ values: (Int, Int, Int)) async throws {
        let (capacity, expectedBudget, expectedEnd) = values
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let fixture = Fixture(total: 720_000, diskRoot: root, diskBudget: capacity)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let initial = try await fixture.network.range(start: 0)
        initial.answer(total: 720_000, start: 0, count: 64)
        try await fixture.until { first.finished }
        fixture.loader.playerHolds(seconds: 20, duration: 7_200)
        let fill = try await fixture.network.range(start: 64)
        #expect(fill.request.value(forHTTPHeaderField: "Range") == "bytes=64-\(expectedEnd - 1)")
        fill.answer(total: 720_000, start: 64, count: expectedEnd - 64, piece: 4_096)
        try await waitUntil { fixture.loader.makeSnapshot().networkBytes == expectedEnd }
        let snapshot = fixture.loader.makeSnapshot()
        #expect(snapshot.cacheBudget == expectedBudget)
        #expect(snapshot.estimatedAheadSeconds == Double(expectedEnd) / 100)
        #expect(snapshot.deliveryPaused)
    }

    @Test("A disk write failure cancels the fill and retries without losing the waiting request")
    func diskWriteFallback() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let fixture = Fixture(total: 256, diskRoot: root)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        let session = try #require(FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil).first)
        try FileManager.default.createDirectory(at: session.appendingPathComponent("0.bytes"), withIntermediateDirectories: false)
        fill.answer(total: 256, start: 0, count: 64)
        let retry = try await fixture.network.range(start: 0, occurrence: 1)
        retry.answer(total: 256, start: 0, count: 64)
        try await fixture.until { first.finished }
        #expect(await fixture.onQueue { first.bytes } == payload(start: 0, count: 8))
        #expect(fixture.loader.makeSnapshot().cacheFailures == 1)
        #expect(!fixture.loader.makeSnapshot().diskCache)
    }

    @Test("An unexpected representation or range is refused before entering the cache",
          arguments: [true, false])
    func invalidRepresentation(_ changedTag: Bool) async throws {
        let fixture = Fixture(total: 256)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        #expect(fill.request.value(forHTTPHeaderField: "If-Range") == "\"fixture-v1\"")
        let headers = ["Content-Length": "64", "Content-Range": changedTag ? "bytes 0-63/256" : "bytes 8-71/256",
                       "ETag": changedTag ? "\"fixture-v2\"" : "\"fixture-v1\""]
        fill.client!.urlProtocol(fill, didReceive: HTTPURLResponse(url: fill.request.url!, statusCode: 206,
            httpVersion: nil, headerFields: headers)!, cacheStoragePolicy: .notAllowed)
        fill.client!.urlProtocolDidFinishLoading(fill)
        try await fixture.until { first.finished }
        #expect(await fixture.onQueue { first.error != nil && first.bytes.isEmpty })
        #expect(fixture.loader.makeSnapshot().windowBytes == 0)
    }

    @Test("Explicit memory mode never opens disk storage or grows its budget from duration")
    func selectedMemoryCache() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        // Disk initialization would fail on this path; selected memory mode must never try it.
        try Data([0]).write(to: root)
        defer { try? FileManager.default.removeItem(at: root) }
        let fixture = Fixture(total: 256, diskRoot: root, cacheStorage: .memory)
        defer { fixture.loader.stop() }
        let first = Request(offset: 0, length: 8)
        await fixture.onQueue { _ = fixture.loader.accept(first) }
        let fill = try await fixture.network.range(start: 0)
        fill.answer(total: 256, start: 0, count: 64)
        try await fixture.until { first.finished }
        fixture.loader.playerHolds(seconds: 20, duration: 1)
        let snapshot = await fixture.onQueue { fixture.loader.makeSnapshot() }
        #expect(!snapshot.diskCache)
        #expect(snapshot.cacheFailures == 0)
        #expect(snapshot.cacheBudget == 64)
        #expect(snapshot.estimatedAheadSeconds == nil)
        #expect(await fixture.onQueue { first.bytes } == payload(start: 0, count: 8))
    }

}

private func payload(start: Int, count: Int) -> Data {
    Data((start ..< start + count).map { UInt8($0 % 251) })
}

private enum Timeout: Error { case expired }

private func waitUntil(_ condition: () async -> Bool) async throws {
    let deadline = ContinuousClock.now + .seconds(5)
    while !(await condition()) {
        if ContinuousClock.now >= deadline { throw Timeout.expired }
        try await Task.sleep(for: .milliseconds(5))
    }
}

private final class Request: LoadingRequest, LoadingDataRequest, @unchecked Sendable {
    let requestedOffset: Int64
    let requestedLength: Int
    let requestsAllDataToEndOfResource: Bool
    var bytes = Data()
    var maximumDelivery = 0
    var finished = false
    var error: (any Error)?
    var currentOffset: Int64 { requestedOffset + Int64(bytes.count) }
    var loadingData: (any LoadingDataRequest)? { self }

    init(offset: Int64, length: Int, toEnd: Bool = false) {
        requestedOffset = offset
        requestedLength = length
        requestsAllDataToEndOfResource = toEnd
    }
    var onDemand: Bool?
    func describe(length: Int64, onDemand: Bool) { self.onDemand = onDemand }
    func respond(with data: Data) { maximumDelivery = max(maximumDelivery, data.count); bytes.append(data) }
    func finishLoading() { finished = true }
    func finishLoading(with error: (any Error)?) { self.error = error; finished = true }
}

private final class Fixture: @unchecked Sendable {
    let loader: RemuxLoader
    let network: Network
    private let host: String
    /// Byte-scale slack for the ledger, as its own tests use: with the loader's megabytes every read
    /// here would be one reader. Behind, enough for a step back of a few reads to stay the reader.
    init(total: Int, budget: Int = 64, tail: Int64 = 0, quiet: TimeInterval = 0.4, diskRoot: URL? = nil, diskBudget: Int? = nil,
         cacheStorage: PlaybackCacheStorage? = nil, local: Bool = false) {
        network = Network(total: total)
        host = UUID().uuidString.lowercased() + (local ? ".local" : "")
        Stub.register(network, host: host)
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [Stub.self]
        loader = RemuxLoader(origin: URL(string: "https://\(host)/film")!, budget: budget,
                             tail: tail, lag: 32, target: 20, configuration: configuration,
                             readers: ReaderLedger(slackBehind: 64, slackAhead: 8, patience: 5),
                             quiet: quiet, cacheStorage: cacheStorage ?? (diskRoot != nil ? .disk : .memory),
                             diskRoot: diskRoot, diskBudget: diskBudget ?? budget)
    }
    deinit { Stub.unregister(host: host) }
    func onQueue<T: Sendable>(_ body: @escaping @Sendable () -> T) async -> T {
        await withCheckedContinuation { continuation in
            loader.queue.async { continuation.resume(returning: body()) }
        }
    }
    func until(_ condition: @escaping @Sendable () -> Bool) async throws {
        try await waitUntil { await self.onQueue(condition) }
    }
}

private final class Network: @unchecked Sendable {
    let total: Int
    private let lock = NSLock()
    private var connections: [Stub] = []
    init(total: Int) { self.total = total }
    func receive(_ connection: Stub) {
        if connection.request.httpMethod == "HEAD" {
            connection.answerHead(total: total)
        } else {
            lock.withLock { connections.append(connection) }
        }
    }
    func range(start: Int, occurrence: Int = 0) async throws -> Stub {
        func found() -> Stub? {
            lock.withLock {
                let matches = connections.filter {
                    $0.request.value(forHTTPHeaderField: "Range")?.hasPrefix("bytes=\(start)-") == true
                }
                return matches.indices.contains(occurrence) ? matches[occurrence] : nil
            }
        }
        try await waitUntil { found() != nil }
        return found()!
    }
}

private final class Stub: URLProtocol, @unchecked Sendable {
    private static let lock = NSLock()
    nonisolated(unsafe) private static var networks: [String: Network] = [:]
    private let state = NSLock()
    private var stopped = false
    var wasStopped: Bool { state.withLock { stopped } }
    static func register(_ network: Network, host: String) {
        lock.withLock { networks[host] = network }
    }
    static func unregister(host: String) {
        _ = lock.withLock { networks.removeValue(forKey: host) }
    }
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func startLoading() {
        let network = Self.lock.withLock { Self.networks[request.url!.host!] }
        guard let network else { return }
        network.receive(self)
    }
    override func stopLoading() { state.withLock { stopped = true } }
    func answerHead(total: Int) {
        client!.urlProtocol(self, didReceive: HTTPURLResponse(url: request.url!, statusCode: 200,
            httpVersion: nil, headerFields: ["Content-Length": "\(total)", "ETag": "\"fixture-v1\"",
                "Accept-Ranges": "bytes", "Content-Type": "video/mp4"])!, cacheStoragePolicy: .notAllowed)
        client!.urlProtocolDidFinishLoading(self)
    }
    /// The bytes arrive in pieces of `piece`: eight, as the byte-scale cases read, unless a
    /// kilobyte-scale case says otherwise — a hundred kilobytes eight bytes at a time is sixteen
    /// thousand callbacks for nothing the loader can tell apart.
    func answer(total: Int, start: Int, count: Int, piece: Int = 8) {
        answer(total: total, start: start, count: count, delivering: count, piece: piece)
        client!.urlProtocolDidFinishLoading(self)
    }

    /// The response and the first `delivered` of its `count` bytes, with the connection left open —
    /// for the test to drop once the loader has taken what came.
    func answer(total: Int, start: Int, count: Int, delivering delivered: Int, piece: Int = 8) {
        client!.urlProtocol(self, didReceive: HTTPURLResponse(url: request.url!, statusCode: 206,
            httpVersion: nil, headerFields: ["Content-Length": "\(count)", "ETag": "\"fixture-v1\"",
                "Content-Range": "bytes \(start)-\(start + count - 1)/\(total)"])!, cacheStoragePolicy: .notAllowed)
        for offset in stride(from: start, to: start + delivered, by: piece) {
            client!.urlProtocol(self, didLoad: payload(start: offset, count: min(piece, start + delivered - offset)))
        }
    }

    /// A server that went away in the middle of a fill. Only once the bytes it sent have reached the
    /// loader: the session hands a failure on ahead of data it has not delivered yet, so a stub that
    /// fails at once loses what it promised.
    func drop() {
        client!.urlProtocol(self, didFailWithError: URLError(.networkConnectionLost))
    }
}
