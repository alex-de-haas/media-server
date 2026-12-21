import Foundation
import HTTPTypes
import MediaServerAPI
import OpenAPIRuntime
import Testing

@testable import MediaKit

/// A server made of canned answers per path, which records what it was asked.
private final class SurfaceStub: ClientTransport, @unchecked Sendable {
    typealias Answer = (status: Int, body: String)

    private let lock = NSLock()
    private var answers: [String: [Answer]]
    private(set) var requests: [(path: String, authorization: String?, fullPath: String?)] = []

    init(_ answers: [String: [Answer]]) {
        self.answers = answers
    }

    func send(
        _ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String
    ) async throws -> (HTTPResponse, HTTPBody?) {
        let path = request.path?.split(separator: "?").first.map(String.init) ?? ""
        let answer: Answer = lock.withLock {
            requests.append((path, request.headerFields[.authorization], request.path))
            guard var queued = answers[path], !queued.isEmpty else { return (404, "") }
            // The last answer repeats, so "401 then 200 for ever" needs only two entries.
            let next = queued.count == 1 ? queued[0] : queued.removeFirst()
            answers[path] = queued
            return next
        }

        var response = HTTPResponse(status: .init(code: answer.status))
        response.headerFields[.contentType] = "application/json"
        return (response, HTTPBody(answer.body))
    }

    var tokensSeen: [String] {
        lock.withLock { requests.compactMap(\.authorization) }
    }
}

/// Holds the first response until the test has attempted a concurrent refresh.
private actor GatedCollectionTransport: ClientTransport {
    private let firstStatus: Int
    private var responseGate: CheckedContinuation<Void, Never>?
    private var requestGate: CheckedContinuation<Void, Never>?
    private(set) var calls = 0

    init(firstStatus: Int) { self.firstStatus = firstStatus }

    func waitForRequest() async {
        if calls > 0 { return }
        await withCheckedContinuation { requestGate = $0 }
    }

    func release() { responseGate?.resume(); responseGate = nil }

    func send(
        _ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String
    ) async throws -> (HTTPResponse, HTTPBody?) {
        calls += 1
        let status = calls == 1 ? firstStatus : 200
        if calls == 1 {
            await withCheckedContinuation { continuation in
                responseGate = continuation
                requestGate?.resume()
                requestGate = nil
            }
        }
        var response = HTTPResponse(status: .init(code: status))
        response.headerFields[.contentType] = "application/json"
        return (response, HTTPBody("[]"))
    }
}

private func pairing(token: String = "old-token") -> PairedServer {
    PairedServer(
        server: URL(string: "https://media.example")!,
        serverName: "Home",
        appId: "com.haas.media-server",
        coreOrigin: URL(string: "https://core.example")!,
        coreToken: "core-token",
        identity: AppIdentity(accessToken: token, expiresAt: .distantFuture))
}

private let freshIdentity = """
{"accessToken":"fresh-token","tokenType":"Bearer","expiresAt":"2030-01-01T00:00:00.000Z",\
"expiresInSeconds":604800}
"""

private func page(_ items: String, cursor: String, hasMore: Bool) -> String {
    """
    {"items":[\(items)],"removedIds":[],"changedPreferenceScopes":[],\
    "cursor":"\(cursor)","hasMore":\(hasMore),"resetRequired":false}
    """
}

/// One title in full, as `items/{id}` answers: only what the detail needs to decode.
private func item(_ id: String, _ name: String, played: Bool = false, ticks: Int = 0) -> String {
    """
    {"detail":{"id":"\(id)","catalogId":"cat","catalogName":"Films","catalogRoot":"/films",\
    "kind":"Movie","title":"\(name)","genres":[],"mediaSources":[],"cast":[],"directors":[],"creators":[],\
    "studios":[],"keywords":[],\
    "userData":{"key":"k","playbackPositionTicks":\(ticks),"playCount":0,"isFavorite":false,"played":\(played)}},\
    "sources":[],"images":{}}
    """
}

private func title(_ id: String, _ kind: String, _ name: String, played: Bool = false, ticks: Int = 0) -> String {
    """
    {"id":"\(id)","publicId":"p\(id)","catalogId":"cat","kind":"\(kind)","title":"\(name)",\
    "year":2001,"posterUrl":"https://tmdb/x.jpg",\
    "userData":{"key":"k","playbackPositionTicks":\(ticks),"playCount":0,"isFavorite":false,"played":\(played)}}
    """
}

@Suite("The credential that keeps itself alive")
@MainActor
struct ServerSessionTests {
    /// Core's half of the exchange, which the refresh runs when the surface says 401.
    private func core() -> StubTransportForCore {
        StubTransportForCore()
    }

    final class StubTransportForCore: HTTPTransport, @unchecked Sendable {
        private let lock = NSLock()
        private let beforeToken: @Sendable () async -> Void
        private(set) var calls = 0

        init(beforeToken: @escaping @Sendable () async -> Void = {}) {
            self.beforeToken = beforeToken
        }

        func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
            let path = request.url?.path ?? ""
            if path == "/api/auth/apps/protocol" {
                return (Data(), HTTPURLResponse(url: request.url!, statusCode: 404, httpVersion: nil, headerFields: nil)!)
            }
            if path == "/api/core/status" {
                let body = #"{"component":"hosty-core","status":"running","version":"0.119.0"}"#
                return (Data(body.utf8), HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: nil)!)
            }
            if path.contains("apps/token") {
                lock.withLock { calls += 1 }
                await beforeToken()
            }

            let body = path.contains("apps/authorize")
                ? #"{"code":"c","redirectUri":"x","expiresAt":"2030-01-01T00:00:00Z"}"#
                : freshIdentity

            return (
                Data(body.utf8),
                HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: nil)!
            )
        }
    }

    @Test("A 401 re-mints the grant and retries, and the caller never learns it happened")
    func retriesOnce() async throws {
        // The grant lapses after seven days idle while its stated expiry is thirty days out, so a clock
        // cannot tell it has gone. Only a request can.
        let surface = SurfaceStub(["/native/v1/sync": [(401, ""), (200, page("", cursor: "c", hasMore: false))]])
        let session = ServerSession(
            paired: pairing(), store: InMemoryCredentialStore(),
            pairing: PairingClient(transport: core(), surface: surface), transport: surface)

        _ = try await session.api().getNativeV1Sync(query: .init(cursor: nil)).ok

        #expect(surface.tokensSeen == ["Bearer old-token", "Bearer fresh-token"])
    }

    @Test("The re-minted credential is stored, so the next launch does not repeat the exchange")
    func storesTheRefresh() async throws {
        let store = InMemoryCredentialStore(pairing())
        let surface = SurfaceStub(["/native/v1/sync": [(401, ""), (200, page("", cursor: "c", hasMore: false))]])
        let session = ServerSession(
            paired: pairing(), store: store,
            pairing: PairingClient(transport: core(), surface: surface), transport: surface)

        _ = try await session.api().getNativeV1Sync(query: .init(cursor: nil)).ok

        #expect(store.load()?.identity.accessToken == "fresh-token")
    }

    @Test("Signing out prevents an in-flight refresh from restoring the credential")
    func signOutDuringRefresh() async throws {
        let (started, markStarted) = AsyncStream<Void>.makeStream()
        let (finishRefresh, allowRefreshToFinish) = AsyncStream<Void>.makeStream()
        let core = StubTransportForCore {
            markStarted.yield(())
            for await _ in finishRefresh { break }
        }
        let store = InMemoryCredentialStore(pairing())
        let surface = SurfaceStub(["/native/v1/sync": [(401, "")]])
        let session = ServerSession(
            paired: pairing(), store: store,
            pairing: PairingClient(transport: core, surface: surface), transport: surface)
        let request = Task {
            try await session.api().getNativeV1Sync(query: .init(cursor: nil))
        }
        for await _ in started { break }

        session.signOut()
        allowRefreshToFinish.finish()
        _ = try await request.value

        #expect(session.credentialLost)
        #expect(store.load() == nil)
        #expect(surface.tokensSeen == ["Bearer old-token"])
    }

    @Test("Several requests failing together produce one exchange, not one each")
    func refreshesOnce() async throws {
        let surface = SurfaceStub(["/native/v1/sync": [(401, ""), (200, page("", cursor: "c", hasMore: false))]])
        let coreStub = core()
        let session = ServerSession(
            paired: pairing(), store: InMemoryCredentialStore(),
            pairing: PairingClient(transport: coreStub, surface: surface), transport: surface)
        let client = session.api()

        // The first answer is consumed by whichever arrives first; the rest see the repeating 200. What
        // matters is that a burst of failures does not become a burst of exchanges.
        async let first = client.getNativeV1Sync(query: .init(cursor: nil))
        async let second = client.getNativeV1Sync(query: .init(cursor: nil))
        _ = try await (first, second)

        #expect(coreStub.calls <= 1)
    }

    @Test("A refusal Core will not fix forgets the pairing rather than failing again tomorrow")
    func terminalRefusalUnpairs() async throws {
        // The stored grant's absolute expiry can still be weeks away, so a device that swallowed this
        // would restore itself as paired on the next launch and fail in exactly the same way.
        struct RevokedCore: HTTPTransport {
            func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
                (
                    Data(#"{"error":"user_not_assigned","message":"No."}"#.utf8),
                    HTTPURLResponse(url: request.url!, statusCode: 403, httpVersion: nil, headerFields: nil)!
                )
            }
        }

        let store = InMemoryCredentialStore(pairing())
        let surface = SurfaceStub(["/native/v1/sync": [(401, "")]])
        let session = ServerSession(
            paired: pairing(), store: store,
            pairing: PairingClient(transport: RevokedCore(), surface: surface), transport: surface)

        _ = try? await session.api().getNativeV1Sync(query: .init(cursor: nil))

        #expect(session.credentialLost)
        #expect(store.load() == nil)
    }

    @Test("A server having a bad day keeps the pairing")
    func transientRefusalKeepsPairing() async throws {
        struct SickCore: HTTPTransport {
            func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
                (Data(), HTTPURLResponse(url: request.url!, statusCode: 503, httpVersion: nil, headerFields: nil)!)
            }
        }

        let store = InMemoryCredentialStore(pairing())
        let surface = SurfaceStub(["/native/v1/sync": [(401, "")]])
        let session = ServerSession(
            paired: pairing(), store: store,
            pairing: PairingClient(transport: SickCore(), surface: surface), transport: surface)

        _ = try? await session.api().getNativeV1Sync(query: .init(cursor: nil))

        #expect(!session.credentialLost)
        #expect(store.load() != nil)
    }

    @Test("A refusal Core will not fix is passed through rather than retried for ever")
    func givesUp() async throws {
        struct DeadCore: HTTPTransport {
            func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
                (
                    Data(#"{"error":"session_invalid","message":"Gone."}"#.utf8),
                    HTTPURLResponse(url: request.url!, statusCode: 401, httpVersion: nil, headerFields: nil)!
                )
            }
        }

        let surface = SurfaceStub(["/native/v1/sync": [(401, "")]])
        let session = ServerSession(
            paired: pairing(), store: InMemoryCredentialStore(),
            pairing: PairingClient(transport: DeadCore(), surface: surface), transport: surface)

        // Two attempts at most: the original, and nothing after the exchange failed.
        _ = try? await session.api().getNativeV1Sync(query: .init(cursor: nil))

        #expect(surface.requests.filter { $0.path == "/native/v1/sync" }.count == 1)
    }
}

@Suite("Which stream is the film")
struct TitleVideoTests {
    private func version(_ codecs: [String]) -> TitleVersion {
        TitleVersion(
            id: "s", versionName: nil, container: "mkv", sizeBytes: 1, durationSeconds: 1,
            videos: codecs.enumerated().map { index, codec in
                TitleTrack(
                    id: "v\(index)", language: nil, codec: codec, title: nil, channels: nil, resolutionLabel: nil, hdrFormat: nil,
                    dolbyVision: nil, isExternal: false)
            },
            audio: [], subtitles: [])
    }

    @Test("A cover listed after the picture is not the picture")
    func coverSecond() {
        #expect(version(["hevc", "mjpeg"]).video?.codec == "hevc")
    }

    @Test("A cover listed before the picture is not the picture either")
    func coverFirst() {
        // The case that matters: taking the first would disagree with what the server judges, and the
        // two disagreeing about what the film is was the whole defect.
        #expect(version(["mjpeg", "hevc"]).video?.codec == "hevc")
    }

    @Test("A file whose only video is a still says so rather than claiming none")
    func onlyAStill() {
        #expect(version(["png"]).video?.codec == "png")
    }

    @Test("A source with no video has no film")
    func noVideo() {
        #expect(version([]).video == nil)
    }
}

@Suite("Reading the library")
@MainActor
struct LibraryStoreTests {
    private func store(_ surface: SurfaceStub) -> LibraryStore {
        LibraryStore(session: ServerSession(
            paired: pairing(), store: InMemoryCredentialStore(), transport: surface))
    }

    @Test("The whole feed is drained, because there is no route that lists a library")
    func drainsEveryPage() async {
        let surface = SurfaceStub(["/native/v1/sync": [
            (200, page(title("1", "Movie", "Alpha"), cursor: "c1", hasMore: true)),
            (200, page(title("2", "Movie", "Beta"), cursor: "c2", hasMore: true)),
            (200, page(title("3", "Series", "Gamma"), cursor: "c3", hasMore: false)),
        ]])

        let subject = store(surface)
        await subject.load()

        #expect(subject.state == .loaded)
        #expect(subject.items.count == 3)
        #expect(subject.movies.map(\.title) == ["Alpha", "Beta"])
        #expect(subject.series.map(\.title) == ["Gamma"])
    }

    @Test("A feed that claims more without moving stops, and does not add the repeat")
    func stopsOnAStuckCursor() async {
        // Always the same cursor and always hasMore. A client that trusted it would never return — and
        // one that stopped after taking the page would show the last title twice.
        let surface = SurfaceStub(["/native/v1/sync": [
            (200, page(title("1", "Movie", "Alpha"), cursor: "same", hasMore: true)),
        ]])

        let subject = store(surface)
        await subject.load()

        #expect(subject.state == .loaded)
        #expect(subject.items.count == 1)
    }

    @Test("Kinds this client does not list are dropped rather than shown as neither")
    func ignoresOtherKinds() async {
        let items = [
            title("1", "Movie", "Alpha"),
            title("2", "Episode", "Some episode"),
            title("3", "Season", "Season 1"),
            title("4", "Series", "Gamma"),
        ].joined(separator: ",")

        let subject = store(SurfaceStub(["/native/v1/sync": [(200, page(items, cursor: "c", hasMore: false))]]))
        await subject.load()

        #expect(subject.items.count == 2)
    }

    @Test("Resume and watched come across, which is what the generator used to drop")
    func carriesUserData() async {
        // `userData` is described as a union with null, which the generator skipped entirely until the
        // server started emitting a plain reference. It vanished silently, so this asserts it is there.
        let items = [
            title("1", "Movie", "Started", ticks: 45_000_000_000),
            title("2", "Movie", "Finished", played: true),
        ].joined(separator: ",")

        let subject = store(SurfaceStub(["/native/v1/sync": [(200, page(items, cursor: "c", hasMore: false))]]))
        await subject.load()

        let started = subject.items.first { $0.title == "Started" }
        #expect(started?.resumeSeconds == 4500)          // ticks are hundred-nanosecond units
        #expect(started?.played == false)
        #expect(subject.items.first { $0.title == "Finished" }?.played == true)
    }

    @Test("Titles are sorted the way a viewer reads them, not the way the feed sent them")
    func sorts() async {
        let items = [title("1", "Movie", "Zulu"), title("2", "Movie", "alpha")].joined(separator: ",")

        let subject = store(SurfaceStub(["/native/v1/sync": [(200, page(items, cursor: "c", hasMore: false))]]))
        await subject.load()

        #expect(subject.movies.map(\.title) == ["alpha", "Zulu"])
    }

    @Test("Artwork is asked of this server, never of the metadata provider")
    func artworkComesFromUs() async {
        // The DTO carries the provider's URL, which is what the web UI uses. A television is pointed at
        // our copy so it keeps working with no internet and does not tell TMDb what is being browsed.
        let subject = store(SurfaceStub(["/native/v1/sync": [
            (200, page(title("abc", "Movie", "Alpha"), cursor: "c", hasMore: false)),
        ]]))
        await subject.load()

        let url = subject.items[0].artworkURL(on: subject.server)
        #expect(url?.absoluteString == "https://media.example/native/v1/items/abc/images/primary")
    }

    @Test("Opening a title brings its card up to date, which the feed read at launch cannot")
    func detailRefreshesTheCard() async throws {
        // The feed said never started. By the time the title's screen is fetched again — after a
        // viewing was reported — the server says half an hour in, then watched.
        let surface = SurfaceStub([
            "/native/v1/sync": [(200, page(title("1", "Movie", "Alpha"), cursor: "c", hasMore: false))],
            "/native/v1/items/1": [
                (200, item("1", "Alpha", ticks: 18_000_000_000)),
                (200, item("1", "Alpha", played: true)),
            ],
        ])

        let subject = store(surface)
        await subject.load()
        #expect(subject.items[0].resumeSeconds == 0)

        let started = try await subject.detail(for: "1")
        #expect(started.resumeSeconds == 1800)
        #expect(subject.items[0].resumeSeconds == 1800)
        #expect(subject.items[0].played == false)

        let finished = try await subject.detail(for: "1")
        #expect(finished.played)
        #expect(subject.items[0].played)
        #expect(subject.items[0].resumeSeconds == 0)
    }

    @Test("A failure is a state a screen can show, not a crash")
    func failure() async {
        let subject = store(SurfaceStub(["/native/v1/sync": [(500, "")]]))
        await subject.load()

        if case .failed = subject.state {} else {
            Issue.record("Expected a failure, got \(subject.state)")
        }
    }
}

@Suite("Dates as this server writes them")
struct DateTranscoderTests {
    private let subject = LenientDateTranscoder()

    @Test("Seven fractional digits, which is what .NET's DateTimeOffset emits")
    func dotNetPrecision() throws {
        // The whole sync feed failed to decode on this, with a `dataCorrupted` that named no field.
        let date = try subject.decode("2026-08-14T14:38:22.1234567+00:00")

        #expect(abs(date.timeIntervalSince1970 - 1_786_718_302.123) < 0.001)
    }

    @Test("Three digits and none, which everything else sends")
    func ordinaryPrecision() throws {
        let millis = try subject.decode("2026-08-14T14:38:22.123Z")
        let whole = try subject.decode("2026-08-14T14:38:22Z")

        #expect(abs(millis.timeIntervalSince(whole) - 0.123) < 0.001)
    }

    @Test("An offset that is not UTC keeps its meaning")
    func offset() throws {
        let plusTwo = try subject.decode("2026-08-14T16:38:22.5000000+02:00")
        let utc = try subject.decode("2026-08-14T14:38:22.5Z")

        #expect(abs(plusTwo.timeIntervalSince(utc)) < 0.001)
    }

    @Test("Something that is not a date is refused rather than guessed at")
    func refuses() {
        #expect(throws: (any Error).self) { try subject.decode("not a date") }
        #expect(throws: (any Error).self) { try subject.decode("") }
    }

    @Test("What it writes, it can read")
    func roundTrip() throws {
        let now = Date(timeIntervalSince1970: 1_786_718_302.25)

        #expect(abs(try subject.decode(try subject.encode(now)).timeIntervalSince(now)) < 0.001)
    }
}

@Suite("What the server says about playing something")
struct PlaybackPlanTests {
    private let server = URL(string: "https://media.example")!

    private func resolution(
        decision: String, url: String? = "/native/v1/media/abc/remux?token=t",
        transport: String? = "ByteRange", reason: String? = nil, signalling: String? = "dvh1",
        audioStreamId: String? = nil, subtitleStreamId: String? = nil
    ) -> String {
        func field(_ name: String, _ value: String?) -> String {
            guard let value else { return "\"\(name)\":null" }
            return "\"\(name)\":\"\(value)\""
        }

        var parts: [String] = []
        parts.append(field("mediaSourceId", "abc"))
        parts.append(field("versionName", nil))
        parts.append(field("decision", decision))
        parts.append(field("transport", transport))
        parts.append(field("url", url))
        parts.append(field("signalling", signalling))
        parts.append(field("sourceDynamicRange", "Dolby Vision"))
        parts.append(field("reason", reason))
        parts.append(field("audioStreamId", audioStreamId))
        parts.append(field("subtitleStreamId", subtitleStreamId))
        return "{" + parts.joined(separator: ",") + "}"
    }

    private func plan(_ body: String) throws -> PlaybackPlan {
        let json = "{\"itemId\":\"i\",\"sources\":[" + body + "]}"
        let dto = try JSONDecoder().decode(
            Components.Schemas.NativePlaybackResolutionResponse.self, from: Data(json.utf8))
        return PlaybackPlan.all(dto, server: server)[0]
    }

    @Test("A remux is a stream, with the signalling the server chose")
    func remux() throws {
        guard case .play(let stream) = try plan(resolution(decision: "Remux")) else {
            Issue.record("expected a stream")
            return
        }

        #expect(stream.decision == .remux)
        #expect(stream.signalling == "dvh1")
        #expect(stream.url.absoluteString.hasPrefix("https://media.example/native/v1/media/"))
    }

    @Test("Every refusal keeps its own name rather than becoming \"cannot play\"")
    func refusals() throws {
        let cases: [(String, PlaybackRefusal)] = [
            ("packaging_pending", .packagingPending),
            ("packaging_unsupported_audio", .packagingUnsupportedAudio),
            ("packaging_unsupported_video", .packagingUnsupportedVideo),
            ("unsupported_dynamic_range", .unsupportedDynamicRange),
            ("no_audio_track", .noAudioTrack),
            ("no_file", .noFile),
        ]

        for (wire, expected) in cases {
            #expect(try plan(resolution(decision: "Unsupported", url: nil, reason: wire))
                == .refused(expected, source: "abc"))
        }
    }

    @Test("A reason this build has never heard of is carried, not flattened")
    func unknownReason() throws {
        // An older client meeting a newer server must not turn a specific answer into "cannot play".
        #expect(try plan(resolution(decision: "Unsupported", url: nil, reason: "something_new"))
            == .refused(.unknown("something_new"), source: "abc"))
    }

    @Test("Only pending means waiting is the remedy")
    func pending() {
        #expect(PlaybackRefusal.packagingPending.isPending)
        #expect(!PlaybackRefusal.packagingUnsupportedAudio.isPending)
        #expect(!PlaybackRefusal.noFile.isPending)
    }

    @Test("A decision to play with nowhere to play from is refused rather than handed to AVFoundation")
    func playableWithoutUrl() throws {
        // A server contradicting itself. Passing this on would fail inside AVFoundation, where the
        // reason is lost.
        guard case .refused = try plan(resolution(decision: "Remux", url: nil)) else {
            Issue.record("expected a refusal")
            return
        }
    }

    @Test("HLS is refused, because this build has no idea what to do with it")
    func hls() throws {
        // Deliberately unbuilt on the server, so meeting it means meeting a newer server.
        #expect(try plan(resolution(decision: "Remux", transport: "Hls"))
            == .refused(.unknown("transport_hls"), source: "abc"))
    }

    @Test("A refusal says which copy it is about, so a viewer can be told why their pick will not play")
    func refusalNamesItsCopy() throws {
        let refused = try plan(resolution(decision: "Unsupported", url: nil, reason: "no_file"))

        #expect(refused.mediaSourceId == "abc")
        #expect(!refused.isPlayable)
    }

    @Test("The first copy that plays is the one taken, not the first copy")
    func picksAPlayableCopy() throws {
        // A title can hold a 4K copy this device cannot open beside a 1080p one it can, and collapsing
        // that to one verdict would hide the copy that works.
        let refused = resolution(decision: "Unsupported", url: nil, reason: "no_audio_track")
        let playable = resolution(decision: "DirectPlay", url: "/native/v1/media/def?token=t")
        let body = "{\"itemId\":\"i\",\"sources\":[" + refused + "," + playable + "]}"
        let dto = try JSONDecoder().decode(
            Components.Schemas.NativePlaybackResolutionResponse.self, from: Data(body.utf8))
        let plans = PlaybackPlan.all(dto, server: server)

        #expect(plans.count == 2)
        guard case .play = plans[1] else {
            Issue.record("expected the second copy to play")
            return
        }
    }

    @Test("The tracks the server chose come back with the stream")
    func chosenTracks() throws {
        // A picker ticks these rather than its own last request: a stored preference answers when
        // nothing was picked, so the first menu already has a tick against a row nobody selected here.
        guard case .play(let stream) = try plan(resolution(
            decision: "Remux",
            audioStreamId: "3f2b1c4d-0000-4000-8000-000000000001",
            subtitleStreamId: "3f2b1c4d-0000-4000-8000-000000000002")) else {
            Issue.record("expected a stream")
            return
        }

        #expect(stream.audioStreamId == "3f2b1c4d-0000-4000-8000-000000000001")
        #expect(stream.subtitleStreamId == "3f2b1c4d-0000-4000-8000-000000000002")
    }

    @Test("Direct play names no tracks, because the choice was never the server's")
    func directPlayNamesNoTracks() throws {
        guard case .play(let stream) = try plan(resolution(
            decision: "DirectPlay", url: "/native/v1/media/abc?token=t", signalling: nil)) else {
            Issue.record("expected a stream")
            return
        }

        #expect(stream.audioStreamId == nil)
        #expect(stream.subtitleStreamId == nil)
    }
}

@Suite("Collection browsing")
@MainActor
struct CollectionTests {
    private func store(_ answers: [String: [SurfaceStub.Answer]]) -> (CollectionStore, SurfaceStub) {
        let transport = SurfaceStub(answers)
        return (CollectionStore(session: ServerSession(paired: pairing(), transport: transport)), transport)
    }

    @Test func distinguishesEmptyUnsupportedAndFailure() async {
        let (empty, _) = store(["/native/v1/collections": [(200, "[]")]])
        await empty.load()
        #expect(empty.state == .loaded)
        #expect(empty.items.isEmpty)
        let (old, _) = store(["/native/v1/collections": [(404, "")]])
        await old.load()
        #expect(old.state == .unsupported)
        let (failed, _) = store(["/native/v1/collections": [(503, "")]])
        await failed.load()
        guard case .failed = failed.state else { Issue.record("A server error is not an empty list"); return }
    }

    @Test(arguments: [200, 404, 503])
    func ignoresOverlappingLoadsAndAllowsLaterRefresh(firstStatus: Int) async {
        let transport = GatedCollectionTransport(firstStatus: firstStatus)
        let collections = CollectionStore(session: ServerSession(paired: pairing(), transport: transport))
        let firstLoad = Task { await collections.load() }
        await transport.waitForRequest()
        await collections.load()
        #expect(await transport.calls == 1)
        #expect(collections.state == .loading)
        await transport.release()
        await firstLoad.value
        if firstStatus == 200 { #expect(collections.state == .loaded) }
        if firstStatus == 404 { #expect(collections.state == .unsupported) }
        if firstStatus == 503 { #expect(collections.state == .failed("The server returned HTTP 503.")) }
        await collections.load()
        #expect(await transport.calls == 2)
        #expect(collections.state == .loaded)
    }

    @Test func screenReappearanceRecoversAfterServerUpgrade() async {
        let (collections, transport) = store([
            "/native/v1/collections": [
                (404, ""),
                (200, #"[{"id":"saga","name":"Saga","itemCount":2}]"#)
            ]
        ])
        await collections.screenAppeared()
        #expect(collections.state == .unsupported)
        await collections.screenAppeared()
        #expect(collections.state == .loaded)
        #expect(collections.items.map(\.id) == ["saga"])
        #expect(transport.tokensSeen.count == 2)
    }

    @Test func decodesCollectionAndUsesBearer() async throws {
        let (collections, transport) = store([
            "/native/v1/collections": [(200, #"[{"id":"saga","name":"Saga","posterUrl":"/native/v1/collections/saga/images/primary","itemCount":2}]"#)],
            "/native/v1/collections/saga": [(200, """
            {"id":"saga","name":"Saga","items":[\(title("one", "Movie", "First")),\(title("two", "Movie", "Second"))]}
            """)]
        ])
        await collections.load()
        #expect(collections.items.first?.itemCount == 2)
        #expect(collections.items.first?.posterPath?.hasPrefix("/native/v1/") == true)
        let detail = try await collections.detail(id: "saga")
        #expect(detail.items.map(\.id) == ["one", "two"])
        #expect(transport.tokensSeen == ["Bearer old-token", "Bearer old-token"])
    }

    @Test func removedDetailDoesNotMarkServerUnsupported() async {
        let (collections, _) = store(["/native/v1/collections/gone": [(404, "")]])
        do {
            _ = try await collections.detail(id: "gone")
            Issue.record("Missing collection must throw")
        } catch CollectionError.missing {} catch { Issue.record("Wrong error: \(error)") }
        #expect(collections.state != .unsupported)
    }

    @Test func continueWatchingRefreshesAfterCompletion() async throws {
        let transport = SurfaceStub([
            "/native/v1/sync": [(200, page([
                title("one", "Movie", "Started", ticks: 42_000_000),
                title("two", "Movie", "Watched", played: true, ticks: 42_000_000),
                title("three", "Series", "Series", ticks: 42_000_000),
                title("four", "Movie", "New")
            ].joined(separator: ","), cursor: "c", hasMore: false))],
            "/native/v1/items/one": [(200, item("one", "Started", played: true))]
        ])
        let library = LibraryStore(session: ServerSession(paired: pairing(), transport: transport))
        await library.load()
        #expect(library.continueWatching.map(\.id) == ["one"])
        _ = try await library.detail(for: "one")
        #expect(library.continueWatching.isEmpty)
    }

    @Test func resumeLabelsHandleHoursAndInvalidValues() {
        #expect(PlaybackPosition.label(2535) == "42:15")
        #expect(PlaybackPosition.label(3661.9) == "1:01:01")
        #expect(PlaybackPosition.label(-1) == "0:00")
        #expect(PlaybackPosition.label(.infinity) == "0:00")
        #expect(PlaybackPosition.label(.nan) == "0:00")
    }
}

@Suite("Library card video formats")
struct LibraryCardVideoFormatTests {
    @Test("Formats appear beside the year without fetching detail")
    func formatCaption() throws {
        let data = Data(#"{"id":"film","catalogId":"cat","kind":"Movie","title":"Film","year":1997,"videoFormats":["HDR10","Dolby Vision"]}"#.utf8)
        let dto = try JSONDecoder().decode(Components.Schemas.LibraryItemDto.self, from: data)
        let card = try #require(LibraryTitle(dto))
        #expect(card.gridSubtitle == "1997 · HDR10 · Dolby Vision")
    }

    @Test("Older server responses and absent years remain valid")
    func olderServer() throws {
        let data = Data(#"{"id":"film","catalogId":"cat","kind":"Movie","title":"Film","year":1997}"#.utf8)
        let dto = try JSONDecoder().decode(Components.Schemas.LibraryItemDto.self, from: data)
        let card = try #require(LibraryTitle(dto))
        #expect(card.videoFormats.isEmpty)
        #expect(card.gridSubtitle == "1997")
        var noYear = dto
        noYear.year = nil
        noYear.videoFormats = ["Dolby Vision"]
        #expect(LibraryTitle(noYear)?.gridSubtitle == "Dolby Vision")
        noYear.videoFormats = nil
        #expect(LibraryTitle(noYear)?.gridSubtitle == "")
    }
}

@Suite("Title credits")
struct TitleCreditTests {
    @Test("Cast order, roles, portraits and crew survive detail mapping")
    func populatedCredits() throws {
        var json = try #require(JSONSerialization.jsonObject(with: Data(item("film", "Film").utf8)) as? [String: Any])
        var detail = try #require(json["detail"] as? [String: Any])
        detail["cast"] = [
            ["provider": "tmdb", "providerId": "2", "name": "First Actor", "character": "Captain", "profileUrl": "https://images.example/actor.jpg"],
            ["provider": "tmdb", "providerId": "1", "name": "Second Actor"]
        ]
        detail["crew"] = [
            ["id": "director-credit", "provider": "tmdb", "providerId": "10", "name": "First Director", "job": "Director", "department": "Directing", "profileUrl": "https://images.example/director.jpg"],
            ["id": "writer-credit", "provider": "tmdb", "providerId": "11", "name": "Writer", "job": "Screenplay"]
        ]
        detail["directors"] = ["First Director", "Second Director"]
        detail["creators"] = ["Series Creator"]
        json["detail"] = detail
        let dto = try JSONDecoder().decode(Components.Schemas.NativeItemDto.self, from: JSONSerialization.data(withJSONObject: json))
        let result = TitleDetail(dto)
        #expect(result.cast.map(\.name) == ["First Actor", "Second Actor"])
        #expect(result.cast.first?.character == "Captain")
        #expect(result.cast.first?.profileURL?.absoluteString == "https://images.example/actor.jpg")
        #expect(result.cast.last?.profileURL == nil)
        #expect(result.cast.last?.character == nil)
        #expect(result.directors == ["First Director", "Second Director"])
        #expect(result.creators == ["Series Creator"])
        #expect(result.crew.map(\.name) == ["First Director", "Writer", "Second Director", "Series Creator"])
        #expect(result.crew.first?.profileURL?.absoluteString == "https://images.example/director.jpg")
        #expect(result.crew[1].job == "Screenplay")
        #expect(result.crew[1].profileURL == nil)
        #expect(result.crew.last?.job == "Creator")
        detail.removeValue(forKey: "crew")
        json["detail"] = detail
        let legacy = TitleDetail(try JSONDecoder().decode(Components.Schemas.NativeItemDto.self,
            from: JSONSerialization.data(withJSONObject: json)))
        #expect(legacy.crew.map(\.name) == ["First Director", "Second Director", "Series Creator"])
    }

    @Test("Empty credits remain empty")
    func emptyCredits() throws {
        let dto = try JSONDecoder().decode(Components.Schemas.NativeItemDto.self, from: Data(item("film", "Film").utf8))
        let detail = TitleDetail(dto)
        #expect(detail.cast.isEmpty && detail.crew.isEmpty && detail.directors.isEmpty && detail.creators.isEmpty)
    }
}

@Suite("Home rails") @MainActor
struct HomeStoreTests {
    private let episode = """
    [{"id":"episode","kind":"Episode","navId":"series","navKind":"Series","title":"The Show",
      "subtitle":"S01E02 · Second","posterUrl":"https://cdn/poster.jpg",
      "userData":{"key":"e","playbackPositionTicks":600000000,"playCount":0,"isFavorite":false,"played":false}}]
    """

    @Test("A failed rail retries independently; episodes navigate to their series; discovery stays out")
    func independentRetryAndMapping() async {
        let stub = SurfaceStub([
            "/native/v1/home/resume": [(500, ""), (200, episode)],
            "/native/v1/home/nextup": [(404, "")],
            "/native/v1/recommendations": [(200, """
              {"items":[
                {"kind":"Movie","tmdbId":"1","title":"Held","year":1997,"inLibrary":true,"mediaItemId":"held",
                 "reason":{"kind":"seed","detail":"Arrival"}},
                {"kind":"Movie","tmdbId":"2","title":"Discovery","inLibrary":false},
                {"kind":"Movie","tmdbId":"3","title":"Missing ID","inLibrary":true}
              ],"popularityBias":0,"maxPopularityBias":1}
              """)],
        ])
        let session = ServerSession(paired: pairing(), transport: stub)
        let store = HomeStore(session: session)
        await store.load()
        guard case .failed = store.rails[.continueWatching]?.state else { Issue.record("Expected a failed resume rail"); return }
        #expect(store.rails[.nextUp]?.state == .unsupported)
        #expect(store.rails[.recommendations]?.items.map(\.id) == ["held"])
        #expect(store.rails[.recommendations]?.items.first?.subtitle == "Because you watched Arrival")
        await store.load(.continueWatching)
        #expect(store.rails[.continueWatching]?.state == .loaded)
        let card = store.rails[.continueWatching]?.items.first
        #expect(card?.id == "episode")
        #expect(card?.destination.id == "series")
        #expect(card?.destination.kind == .series)
        #expect(card?.subtitle.contains("S01E02") == true)
        #expect(card?.subtitle.contains("Resume from") == true)
        #expect(stub.requests.filter { $0.path == "/native/v1/recommendations" }.count == 1)
    }

    @Test("Empty results are loaded and a later appearance revalidates")
    func emptyAndRefresh() async {
        let stub = SurfaceStub([
            "/native/v1/home/resume": [(200, "[]"), (200, episode)],
            "/native/v1/home/nextup": [(200, "[]")],
            "/native/v1/recommendations": [(200, "{\"items\":[],\"popularityBias\":0,\"maxPopularityBias\":1}")],
        ])
        let store = HomeStore(session: ServerSession(paired: pairing(), transport: stub))
        await store.load()
        for section in HomeSection.allCases {
            #expect(store.rails[section]?.state == .loaded)
            #expect(store.rails[section]?.items.isEmpty == true)
        }
        await store.load()
        #expect(store.rails[.continueWatching]?.items.count == 1)
    }
}

private actor SlowHomeRecommendations: ClientTransport {
    private var release: CheckedContinuation<Void, Never>?
    private var started: CheckedContinuation<Void, Never>?
    private var waiting = false

    func waitUntilBlocked() async {
        if waiting { return }
        await withCheckedContinuation { started = $0 }
    }

    func finish() { release?.resume(); release = nil }

    func send(_ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String)
        async throws -> (HTTPResponse, HTTPBody?) {
        let recommendations = request.path?.contains("/recommendations") == true
        if recommendations {
            await withCheckedContinuation { continuation in
                release = continuation
                waiting = true
                started?.resume(); started = nil
            }
        }
        var response = HTTPResponse(status: .ok)
        response.headerFields[.contentType] = "application/json"
        return (response, HTTPBody(recommendations
            ? "{\"items\":[],\"popularityBias\":0,\"maxPopularityBias\":1}" : "[]"))
    }
}

extension HomeStoreTests {
    @Test("A slow recommendation request does not block resume or next-up")
    func slowRecommendationsDoNotBlockPlaybackRows() async {
        let transport = SlowHomeRecommendations()
        let store = HomeStore(session: ServerSession(paired: pairing(), transport: transport))
        let recommendations = Task { await store.load(.recommendations) }
        await transport.waitUntilBlocked()
        await store.load(.continueWatching)
        await store.load(.nextUp)
        #expect(store.rails[.continueWatching]?.state == .loaded)
        #expect(store.rails[.nextUp]?.state == .loaded)
        #expect(store.rails[.recommendations]?.state == .loading)
        await transport.finish()
        await recommendations.value
        #expect(store.rails[.recommendations]?.state == .loaded)
    }
}


extension HomeStoreTests {
    @Test("Episode artwork owner is independent of its series navigation target")
    func episodeArtworkOwnership() throws {
        let server = URL(string: "https://media.example/")!
        let decoder = JSONDecoder()
        func card(_ extra: String, poster: String = "\"https://cdn/episode.jpg\"") throws -> HomeCard {
            let json = """
            {"id":"episode","kind":"Episode","navId":"series","navKind":"Series","title":"Show",
             "posterUrl":\(poster)\(extra)}
            """
            return try #require(HomeCard(decoder.decode(Components.Schemas.LibraryRailItemDto.self, from: Data(json.utf8))))
        }
        let episode = try card(",\"posterItemId\":\"episode\"")
        #expect(episode.destination.id == "series")
        #expect(episode.artworkURL(on: server)?.path == "/native/v1/items/episode/images/primary")
        let series = try card(",\"posterItemId\":\"series\"")
        #expect(series.artworkURL(on: server)?.path == "/native/v1/items/series/images/primary")
        let oldServer = try card("")
        #expect(oldServer.artworkURL(on: server)?.path == "/native/v1/items/series/images/primary")
        let missing = try card("", poster: "null")
        #expect(missing.artworkURL(on: server) == nil)
    }
}

@Suite("Series episode browsing")
@MainActor
struct SeriesEpisodeTests {
    private func episode(_ id: String, number: Int = 1) throws -> TitleEpisode {
        let json = """
        {"episode":{"id":"\(id)","title":"Episode title","episodeNumber":\(number),"episodeNumberEnd":3,
        "overview":"Episode synopsis","airDate":"2026-09-01T00:00:00Z",
        "userData":{"key":"k","playbackPositionTicks":1200000000,"playCount":0,"isFavorite":false,"played":false}},
        "still":"/native/v1/items/\(id)/images/backdrop?tag=frame","durationTicks":2400000000}
        """
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return TitleEpisode(try decoder.decode(Components.Schemas.NativeEpisodeDto.self, from: Data(json.utf8)))
    }

    @Test func mapsEpisodeIdentityArtworkAndProgress() throws {
        let value = try episode("episode-id", number: 2)
        #expect(value.id == "episode-id")
        #expect(value.title == "Episode title")
        #expect(value.overview == "Episode synopsis")
        #expect(value.numberLabel == "Episodes 2–3")
        #expect(value.progress == 0.5)
        #expect(value.airDate != nil)
        #expect(value.artworkURL(on: URL(string: "https://media.example")!, fallback: nil)?.absoluteString ==
                "https://media.example/native/v1/items/episode-id/images/backdrop?tag=frame")
        let absent = TitleEpisode(try JSONDecoder().decode(Components.Schemas.NativeEpisodeDto.self,
            from: Data(#"{"episode":{"id":"x","title":"Unknown"}}"#.utf8)))
        let fallback = URL(string: "https://media.example/backdrop")!
        #expect(absent.artworkURL(on: fallback, fallback: fallback) == fallback)
        #expect(absent.progress == 0)
        #expect(absent.durationSeconds == nil)
    }

    @Test func versionResolutionComesFromItsOwnPicture() throws {
        let json = #"{"id":"source","fileName":"episode.mkv","container":"mkv","sizeBytes":1000,"durationTicks":0,"streams":[{"id":"cover","type":"Video","index":0,"codec":"mjpeg","height":600,"resolutionLabel":"480p","isDefault":false,"isForced":false,"isExternal":false},{"id":"picture","type":"Video","index":1,"codec":"hevc","width":3840,"height":1600,"resolutionLabel":"2160p","isDefault":false,"isForced":false,"isExternal":false}]}"#
        let version = TitleVersion(try JSONDecoder().decode(Components.Schemas.MediaSourceDto.self, from: Data(json.utf8)))
        #expect(version.video?.resolutionLabel == "2160p")
        for height in [nil, 0, -1] as [Int32?] {
            let track = TitleTrack(Components.Schemas.MediaStreamDto(id: "video", _type: "Video", index: 0, height: height,
                isDefault: false, isForced: false, isExternal: false))
            #expect(track.resolutionLabel == nil)
        }
    }

    @Test func resolutionUsesServerLabelWithoutClientInference() {
        for label in [nil, "1080p", "Server-defined label"] as [String?] {
            let track = TitleTrack(Components.Schemas.MediaStreamDto(
                id: "video", _type: "Video", index: 0, width: 1920, height: 816,
                isDefault: false, isForced: false, isExternal: false, resolutionLabel: label))
            #expect(track.resolutionLabel == label)
        }
    }

    @Test func bestAvailableFormatDoesNotFollowTheDefaultSource() throws {
        // The pinned file is SDR, but another available version carries Dolby Vision.
        let json = #"{"episode":{"id":"episode","title":"Pilot","media":{"versionCount":2,"videoCodec":"h264","height":1080,"hdrFormat":"SDR","sizeBytes":1000,"videoFormats":["HDR10","Dolby Vision"]}}}"#
        let value = TitleEpisode(try JSONDecoder().decode(Components.Schemas.NativeEpisodeDto.self, from: Data(json.utf8)))
        #expect(value.videoFormatBadge == "Dolby Vision")
    }

    @Test(arguments: ["HDR", "HDR10", "HDR10+", "HLG"])
    func hdrVariantsShareOneCompactBadge(format: String) throws {
        let json = """
        {"episode":{"id":"episode","title":"Pilot","media":{"versionCount":1,"sizeBytes":0,"videoFormats":["\(format)"]}}}
        """
        let value = TitleEpisode(try JSONDecoder().decode(Components.Schemas.NativeEpisodeDto.self, from: Data(json.utf8)))
        #expect(value.videoFormatBadge == "HDR")
    }

    @Test func missingAggregateAndSdrHaveNoBadge() throws {
        for media in ["", #", "media": null"#,
                      #", "media": {"versionCount":1,"hdrFormat":"Dolby Vision","sizeBytes":0}"#,
                      #", "media": {"versionCount":1,"sizeBytes":0,"videoFormats":[]}"#,
                      #", "media": {"versionCount":1,"sizeBytes":0,"videoFormats":["SDR","unknown"]}"#] {
            let json = "{\"episode\":{\"id\":\"episode\",\"title\":\"Pilot\"\(media)}}"
            let value = TitleEpisode(try JSONDecoder().decode(Components.Schemas.NativeEpisodeDto.self, from: Data(json.utf8)))
            #expect(value.videoFormatBadge == nil)
        }
    }

    @Test func preservesSeriesAndOrdersAvailableSeasons() throws {
        let json = item("series", "Show").replacingOccurrences(of: #""kind":"Movie""#, with: #""kind":"Series","seasons":[{"id":"s2","title":"Second","seasonNumber":2,"episodeCount":1},{"id":"empty","title":"Empty","seasonNumber":1,"episodeCount":0},{"id":"s0","title":"Zero","seasonNumber":0,"episodeCount":1}]"#)
        let detail = TitleDetail(try JSONDecoder().decode(Components.Schemas.NativeItemDto.self, from: Data(json.utf8)))
        #expect(detail.isSeries)
        #expect(detail.seasons.map(\.id) == ["s0", "s2"])
        #expect(detail.seasons.first?.label == "Specials")
    }

    @Test func onlyLatestSeasonCanPublishAndReturningRefreshesProgress() async throws {
        var held: CheckedContinuation<[TitleEpisode], any Error>?
        let old = try episode("old")
        let current = try episode("current", number: 2)
        let first = try episode("first")
        var calls = 0
        let store = SeriesEpisodeStore { season in
            calls += 1
            if season == "old" { return try await withCheckedThrowingContinuation { held = $0 } }
            return [current, first]
        }
        let request = Task { await store.select("old") }
        while held == nil { await Task.yield() }
        await store.select("new")
        held?.resume(returning: [old])
        await request.value
        #expect(store.selectedSeasonID == "new")
        #expect(store.episodes.map(\.id) == ["first", "current"])
        await store.select("new")
        #expect(calls == 3)
    }

    @Test func emptyMissingAndRetryAreExplicit() async {
        var attempts = 0
        let store = SeriesEpisodeStore { _ in
            attempts += 1
            if attempts == 1 { throw EpisodeLoadError.missingOrUnsupported }
            return []
        }
        await store.select("s1")
        #expect(store.state == .missingOrUnsupported)
        await store.select("s1")
        #expect(store.state == .loaded)
        #expect(store.episodes.isEmpty)
    }

    @Test func nativeEndpointUsesAuthenticationAndDoesNotPopulateTheLibraryGrid() async throws {
        let surface = SurfaceStub(["/native/v1/items/series/episodes": [(200, #"[{"episode":{"id":"episode","title":"Pilot","episodeNumber":1}}]"#)]])
        let session = ServerSession(paired: pairing(), store: InMemoryCredentialStore(), transport: surface)
        let library = LibraryStore(session: session)
        #expect(try await library.episodes(for: "series", seasonID: "season").first?.id == "episode")
        #expect(library.items.isEmpty)
        #expect(surface.tokensSeen == ["Bearer old-token"])
    }
}

@Suite("Next episode in local series order")
@MainActor
struct EpisodeContextTests {
    private func row(_ id: String, _ season: Int32?, _ number: Int32?, end: Int32? = nil,
                     versions: Int32 = 1) -> TitleEpisode {
        TitleEpisode(.init(episode: .init(
            id: id, seasonId: season.map { "season-\($0)" }, seasonNumber: season,
            episodeNumber: number, episodeNumberEnd: end, title: id,
            media: .init(versionCount: versions, sizeBytes: 0))))
    }

    private func context(_ episode: TitleEpisode, season: TitleSeason? = nil) throws -> EpisodeContext {
        let json = item("series", "Show").replacingOccurrences(
            of: #""kind":"Movie""#, with: #""kind":"Series","imdbId":"tt1234567""#)
        let series = TitleDetail(try JSONDecoder().decode(Components.Schemas.NativeItemDto.self, from: Data(json.utf8)))
        return EpisodeContext(series: series, season: season, episode: episode)
    }

    @Test func completionUsesTheLibraryDurationWithoutChangingTheSelectedTimeline() throws {
        let sources = #"""
        "mediaSources":[
          {"id":"short","fileName":"short.mp4","container":"mp4","sizeBytes":123,"durationTicks":12000000000,"streams":[]},
          {"id":"long","fileName":"long.mp4","container":"mp4","sizeBytes":456,"durationTicks":15000000000,"streams":[]}
        ]
        """#
        let json = item("episode", "Show").replacingOccurrences(of: #""mediaSources":[]"#, with: sources)
        func detail(_ json: String) throws -> TitleDetail {
            TitleDetail(try JSONDecoder().decode(Components.Schemas.NativeItemDto.self, from: Data(json.utf8)))
        }
        let episode = try detail(json.replacingOccurrences(of: #""kind":"Movie""#, with: #""kind":"Episode""#))
        #expect(episode.versions.first?.durationSeconds == 1200)
        #expect(episode.episodeCompletionSeconds == 1500)
        #expect(try detail(json).episodeCompletionSeconds == nil)
    }

    @Test func followingFileRetainsSeriesIdentityAndSkipsTheCoveredRange() throws {
        let current = row("double", 2, 3, end: 4)
        let next = row("next", 2, 5, end: 6)
        let result = try context(current).successor(in: [next, row("earlier", 2, 1), current])
        #expect(result?.seriesID == "series")
        #expect(result?.imdbID == "tt1234567")
        #expect(result?.itemID == "next")
        #expect(result?.season == 2)
        #expect(result?.episode == 5)
        #expect(result?.episodeEnd == 6)
    }

    @Test func onlyTheImmediatelyFollowingSeasonCanContinueTheSeries() async throws {
        let path = "/native/v1/items/series/episodes"
        let surface = SurfaceStub([path: [(200, """
        [{"episode":{"id":"finale","seasonNumber":1,"episodeNumber":9,"title":"Finale"}},
         {"episode":{"id":"next","seasonNumber":2,"episodeNumber":1,"title":"Premiere",
           "userData":{"key":"next","playbackPositionTicks":0,"playCount":1,"isFavorite":false,"played":true}}}]
        """)]])
        let library = LibraryStore(session: ServerSession(paired: pairing(), store: InMemoryCredentialStore(), transport: surface))
        let current = try context(row("finale", 1, 9))
        let next = try await library.nextEpisode(after: current)
        #expect(next?.itemID == "next")
        #expect(next?.season == 2)
        #expect(surface.requests.map(\.fullPath) == [path])
        #expect(surface.tokensSeen == ["Bearer old-token"])
    }

    @Test func skipsNeitherGapsNorAmbiguousOrUnavailableFiles() throws {
        let current = row("current", 1, 2)
        let next = row("next", 1, 3)
        let premiere = row("premiere", 2, 1)
        let playing = try context(current)
        for rows in [
            [current], [next], [row("new-id", 1, 2), next], [row("current", 1, 2, end: 3), next],
            [current, row("gap", 1, 4), premiere], [current, row("gap", 2, 2)], [current, row("gap", 3, 1)],
            [current, row("unknown", 1, nil), premiere], [current, row("missing", 1, 3, versions: 0), premiere],
            [current, next, row("duplicate", 1, 3)], [current, next, row("overlap", 1, 1, end: 2)],
            [current, row("combined", 1, 3, end: 4), row("overlap", 1, 4)], [current, row("current", 1, 3)]
        ] {
            #expect(playing.successor(in: rows) == nil)
        }
    }

    @Test func specialsStaySeparateAndConflictingSeasonIdentitiesAreIgnored() throws {
        let special = row("special", 0, 1)
        let playing = try context(special)
        #expect(playing.successor(in: [special, row("pilot", 1, 1)]) == nil)
        #expect(playing.successor(in: [special, row("bonus", 0, 2)])?.itemID == "bonus")
        let season = TitleSeason(id: "season-1", number: 1, title: "First", episodeCount: 1)
        #expect(try context(special, season: season).season == nil)
        #expect(try context(row("legacy", nil, 1), season: season).season == 1)
    }
}

private actor EpisodePlaybackTransport: ClientTransport {
    private(set) var itemID: String?
    func send(_ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String) async throws -> (HTTPResponse, HTTPBody?) {
        if let body {
            let data = try await Data(collecting: body, upTo: 100_000)
            itemID = (try JSONSerialization.jsonObject(with: data) as? [String: Any])?["itemId"] as? String
        }
        var response = HTTPResponse(status: .ok)
        response.headerFields[.contentType] = "application/json"
        return (response, HTTPBody(#"{"itemId":"episode-id","sources":[]}"#))
    }
}

@Suite("Episode playback identity")
@MainActor
struct EpisodePlaybackIdentityTests {
    @Test func resolvesTheEpisodeRatherThanTheOwningSeries() async throws {
        let transport = EpisodePlaybackTransport()
        let session = ServerSession(paired: pairing(), store: InMemoryCredentialStore(), transport: transport)
        _ = try await PlaybackService(session: session).plans(for: "episode-id")
        #expect(await transport.itemID == "episode-id")
    }
}

@Suite("Group browsing")
@MainActor
struct GroupTests {
    @Test func distinguishesEmptyUnsupportedAndFailureAndRefreshes() async {
        let transport = SurfaceStub(["/native/v1/groups": [(404, ""), (503, ""), (200, "[]")]])
        let groups = GroupStore(session: ServerSession(paired: pairing(), transport: transport))
        await groups.load()
        #expect(groups.state == .unsupported)
        await groups.load()
        #expect(groups.state == .failed("The server returned HTTP 503."))
        await groups.load()
        #expect(groups.state == .loaded)
        #expect(groups.items.isEmpty)
    }

    @Test func decodesTypedFoldersAndSeriesPagesUsingBearer() async throws {
        let transport = SurfaceStub([
            "/native/v1/groups": [(200, #"[{"id":"retro","name":"Retro TV","kind":"smart","catalogType":"series","itemCount":2}]"#)],
            "/native/v1/groups/retro": [(200, """
            {"id":"retro","name":"Retro TV","kind":"smart","catalogType":"series","total":2,"offset":0,"limit":1,"items":[\(title("one", "Series", "First"))]}
            """), (200, """
            {"id":"retro","name":"Retro TV","kind":"smart","catalogType":"series","total":2,"offset":1,"limit":1,"items":[\(title("two", "Series", "Second"))]}
            """)]
        ])
        let groups = GroupStore(session: ServerSession(paired: pairing(), transport: transport))
        await groups.load()
        #expect(groups.items.first?.typeLabel == "Series")
        #expect(groups.items.first?.itemCount == 2)
        let first = try await groups.page(id: "retro")
        #expect(first.items.map(\.id) == ["one"])
        #expect(first.hasNext)
        let next = try await groups.page(id: "retro", offset: 1)
        #expect(next.items.map(\.id) == ["two"])
        #expect(!next.hasNext)
        #expect(transport.tokensSeen == ["Bearer old-token", "Bearer old-token", "Bearer old-token"])
    }

    @Test func missingGroupIsNotAnEmptyGroup() async {
        let transport = SurfaceStub([:])
        let groups = GroupStore(session: ServerSession(paired: pairing(), transport: transport))
        do { _ = try await groups.page(id: "gone"); Issue.record("Missing group must throw") }
        catch GroupError.missing {} catch { Issue.record("Wrong error: \(error)") }
    }

    @Test func doesNotDuplicateConcurrentListLoads() async {
        let transport = GatedCollectionTransport(firstStatus: 200)
        let groups = GroupStore(session: ServerSession(paired: pairing(), transport: transport))
        let first = Task { await groups.load() }
        await transport.waitForRequest()
        await groups.load()
        #expect(await transport.calls == 1)
        await transport.release()
        await first.value
        #expect(groups.state == .loaded)
    }
}
