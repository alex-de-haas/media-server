import CryptoKit
import Foundation
import HTTPTypes
import OpenAPIRuntime
import Testing

@testable import MediaKit

/// A server made of canned answers, keyed by the path the client asks for.
///
/// Every failure in this chain is a state a viewer sees, and none of them can be produced by talking to
/// a real Core on demand — an expired code, a denied approval, a host too old. So the transport is the
/// seam.
private final class StubTransport: HTTPTransport, ClientTransport, @unchecked Sendable {
    typealias Answer = (status: Int, body: String)

    private let lock = NSLock()
    private var answers: [String: [Answer]]
    private(set) var requests: [URLRequest] = []

    init(_ answers: [String: [Answer]]) {
        self.answers = answers
        if self.answers["/api/core/status"] == nil {
            self.answers["/api/core/status"] = [(200, #"{"component":"hosty-core","status":"running","version":"0.119.0"}"#)]
        }
    }

    convenience init(single answers: [String: Answer]) {
        self.init(answers.mapValues { [$0] })
    }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let answer: Answer = lock.withLock {
            requests.append(request)
            let path = request.url?.path ?? ""
            guard var queued = answers[path], !queued.isEmpty else {
                return (404, "")
            }

            // The last answer repeats, so a poll can be told "pending, pending, then approved" without
            // having to know how many times it will ask.
            let next = queued.count == 1 ? queued[0] : queued.removeFirst()
            answers[path] = queued
            return next
        }

        return (
            Data(answer.body.utf8),
            HTTPURLResponse(url: request.url!, statusCode: answer.status, httpVersion: nil, headerFields: nil)!
        )
    }

    /// The same table, for the generated client. Our own surface goes through it, Core's API through
    /// `HTTPTransport`, and one set of canned answers drives both.
    func send(
        _ request: HTTPRequest,
        body: HTTPBody?,
        baseURL: URL,
        operationID: String
    ) async throws -> (HTTPResponse, HTTPBody?) {
        let path = request.path ?? ""
        let answer: Answer = lock.withLock {
            guard var queued = answers[path], !queued.isEmpty else { return (404, "") }
            let next = queued.count == 1 ? queued[0] : queued.removeFirst()
            answers[path] = queued
            return next
        }

        var response = HTTPResponse(status: .init(code: answer.status))
        response.headerFields[.contentType] = "application/json"
        return (response, HTTPBody(answer.body))
    }

    func body(forPath path: String) -> [String: Any]? {
        lock.withLock {
            guard let request = requests.last(where: { $0.url?.path == path }),
                  let data = request.httpBody
            else { return nil }

            return try? JSONSerialization.jsonObject(with: data) as? [String: Any]
        }
    }

    func header(_ name: String, forPath path: String) -> String? {
        lock.withLock {
            requests.last { $0.url?.path == path }?.value(forHTTPHeaderField: name)
        }
    }
}

// The committed OpenAPI, verbatim: surfaceVersion is a **string** and coreOrigin is nullable. Writing
// this to match the model instead of the contract is exactly how a client that never worked against a
// real server passed its own tests.
private let bootstrapBody = """
{"serverName":"Home","appId":"com.haas.media-server","surfaceVersion":"1","coreOrigin":"https://core.example"}
"""

private let grantBody = """
{"deviceCode":"dev-1","userCode":"ABCD-1234","verificationUri":"https://core.example/settings?tab=tokens",\
"intervalSeconds":1,"expiresInSeconds":300}
"""

private let tokenBody = """
{"accessToken":"app-token","tokenType":"Bearer","expiresAt":"2030-01-01T00:00:00.000Z","expiresInSeconds":604800}
"""

/// A server that names the origin Core has installed it under, which is what a real one does.
private let bootstrapWithPairingOrigin = """
{"serverName":"Home","appId":"com.haas.media-server","surfaceVersion":"1",\
"coreOrigin":"https://core.example","pairingOrigin":"https://media.example.com"}
"""

private func happyServer(
    polls: [StubTransport.Answer], bootstrap: String = bootstrapBody
) -> StubTransport {
    StubTransport([
        "/native/v1/server/public": [(200, bootstrap)],
        "/api/auth/device/code": [(200, grantBody)],
        "/api/auth/device/token": polls,
        "/api/auth/apps/authorize": [(200, #"{"code":"auth-code","redirectUri":"x","expiresAt":"2030-01-01T00:00:00Z"}"#)],
        "/api/auth/apps/token": [(200, tokenBody)],
    ])
}

@Suite("Address normalisation")
struct AddressTests {
    @Test("A bare host becomes https, because a television is not the place to type a scheme")
    func bareHost() {
        #expect(PairingSession.normalise("media.example.com")?.absoluteString == "https://media.example.com")
    }

    @Test("An address on this network becomes http, because there is no certificate for one")
    func localAddress() {
        // A server across the room has no public name and so can hold no certificate. Assuming https
        // made every attempt a TLS handshake against a server speaking plain HTTP — which is to say it
        // made the ordinary self-hosted case unreachable.
        #expect(PairingSession.normalise("192.168.1.50:8096")?.absoluteString == "http://192.168.1.50:8096")
        #expect(PairingSession.normalise("10.0.0.4:8096")?.absoluteString == "http://10.0.0.4:8096")
        #expect(PairingSession.normalise("172.20.3.9")?.absoluteString == "http://172.20.3.9")
        #expect(PairingSession.normalise("attic.local:8096")?.absoluteString == "http://attic.local:8096")
    }

    @Test("An address that only looks local is still https")
    func notLocal() {
        // 172.32 is outside the private range and 11.0.0.1 is somebody's public address. Sending either
        // in the clear because it resembles a home network is how a credential leaves a house.
        #expect(PairingSession.normalise("172.32.0.1")?.absoluteString == "https://172.32.0.1")
        #expect(PairingSession.normalise("11.0.0.1")?.absoluteString == "https://11.0.0.1")
        #expect(PairingSession.normalise("192.168.1")?.absoluteString == "https://192.168.1")
        #expect(PairingSession.normalise("notlocal.example.com")?.absoluteString
            == "https://notlocal.example.com")
    }

    @Test("An address written the way only a parser would read as local is https")
    func noncanonical() {
        // `010.0.0.1` is 10.0.0.1 to anything reading it as a number and **8.0.0.1** to the resolver
        // that dials it, which takes a leading zero as octal. Trusting the first reading would put this
        // device's bearer token on the wire in the clear, to a stranger's address, while calling it
        // local. Anything not plainly decimal falls through to https, which is the safe way to be wrong.
        #expect(PairingSession.normalise("010.0.0.1")?.absoluteString == "https://010.0.0.1")
        #expect(PairingSession.normalise("192.168.001.1")?.absoluteString == "https://192.168.001.1")
        #expect(PairingSession.normalise("192.168.1.0256")?.absoluteString == "https://192.168.1.0256")
        #expect(PairingSession.normalise("192.168.1.256")?.absoluteString == "https://192.168.1.256")
    }

    @Test("A stray path or query does not move an address to another network")
    func localWithTrailings() {
        // The path and query are dropped a moment later anyway; letting them decide the scheme first
        // would put a local server back behind a TLS handshake it cannot answer.
        #expect(PairingSession.normalise("192.168.1.50/")?.absoluteString == "http://192.168.1.50")
        #expect(PairingSession.normalise("192.168.1.50:8096/x?y=1#z")?.absoluteString
            == "http://192.168.1.50:8096")
    }

    @Test("A typed scheme always wins over the assumption")
    func typedSchemeWins() {
        #expect(PairingSession.normalise("https://192.168.1.50")?.absoluteString == "https://192.168.1.50")
    }

    @Test("An explicit scheme is kept, including http for a server on the local network")
    func explicitScheme() {
        #expect(PairingSession.normalise("http://192.168.1.10:8080")?.absoluteString
            == "http://192.168.1.10:8080")
    }

    @Test("A path, a query or a fragment is dropped rather than carried in front of every route")
    func pathDropped() {
        #expect(PairingSession.normalise("https://media.example.com/some/page?x=1#y")?.absoluteString
            == "https://media.example.com")
        #expect(PairingSession.normalise("media.example.com/")?.absoluteString
            == "https://media.example.com")
    }

    @Test("Nonsense is refused rather than turned into a request somewhere else")
    func refused() {
        #expect(PairingSession.normalise("") == nil)
        #expect(PairingSession.normalise("   ") == nil)
        #expect(PairingSession.normalise("ftp://media.example.com") == nil)
        #expect(PairingSession.normalise("https://") == nil)
    }
}

@Suite("The pairing chain")
struct PairingClientTests {
    private let core = URL(string: "https://core.example")!
    private let server = URL(string: "https://media.example")!

    @Test("An address that is not a Media Server says so rather than failing obscurely")
    func notAMediaServer() async {
        let stub = StubTransport(single: ["/other": (200, "{}")])
        let client = PairingClient(transport: stub, surface: stub)

        await #expect(throws: PairingError.notAMediaServer) {
            try await client.bootstrap(server: server)
        }
    }

    @Test("The bootstrap decodes the contract's own shape")
    func bootstrapShape() async throws {
        let stub = StubTransport(single: ["/native/v1/server/public": (200, bootstrapBody)])
        let bootstrap = try await PairingClient(transport: stub, surface: stub).bootstrap(server: server)

        // A string, because `NativeSurface.Version` is `"1"`. Decoding it as a number failed against
        // every real server while passing a fixture written to match the model.
        #expect(bootstrap.surfaceVersion == "1")
        #expect(bootstrap.coreOrigin == "https://core.example")
    }

    @Test("A server that cannot say where its Core is decodes, and fails later with its own reason")
    func nullCoreOrigin() async throws {
        let body = #"{"serverName":"Home","appId":"x","surfaceVersion":"1","coreOrigin":null}"#
        let stub = StubTransport(single: ["/native/v1/server/public": (200, body)])

        // Nullable in the contract, so it must not read as a malformed answer.
        #expect(try await PairingClient(transport: stub, surface: stub)
            .bootstrap(server: server).coreOrigin == nil)
    }

    @Test("A server that is merely unreachable is not called the wrong kind of server")
    func unreachableIsNotWrongShape() async {
        // Collapsing these two tells a viewer whose server is asleep that they typed the wrong address.
        struct Offline: ClientTransport {
            func send(
                _ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String
            ) async throws -> (HTTPResponse, HTTPBody?) {
                throw URLError(.cannotConnectToHost)
            }
        }

        let client = PairingClient(transport: StubTransport(single: [:]), surface: Offline())

        do {
            _ = try await client.bootstrap(server: server)
            Issue.record("Expected a failure")
        } catch let error as PairingError {
            guard case .unreachable = error else {
                Issue.record("Expected .unreachable, got \(error)")
                return
            }
        } catch {
            Issue.record("Expected a PairingError, got \(error)")
        }
    }

    @Test("Something answering with the wrong shape is not a Media Server either")
    func wrongShape() async {
        let stub = StubTransport(single: ["/native/v1/server/public": (200, #"{"hello":"world"}"#)])
        let client = PairingClient(transport: stub, surface: stub)

        await #expect(throws: PairingError.notAMediaServer) {
            try await client.bootstrap(server: server)
        }
    }

    @Test("A Core without the device routes is named, not left as a bare 404")
    func coreTooOld() async {
        // The device routes arrived in Core 0.73.0. Against an older host a sign-in appears to work and
        // then bounces with nothing to explain why, which is the failure this prevents.
        let client = PairingClient(transport: StubTransport(single: ["/nothing": (200, "{}")]))

        await #expect(throws: PairingError.coreTooOld) {
            try await client.requestDeviceCode(core: core, label: "Apple TV")
        }
    }

    @Test("Too many pending requests is a wait, not a failure")
    func throttled() async {
        let client = PairingClient(transport: StubTransport(single: [
            "/api/auth/device/code": (429, #"{"error":"device_code_throttled","message":"Too many."}"#),
        ]))

        await #expect(throws: PairingError.throttled) {
            try await client.requestDeviceCode(core: core, label: "Apple TV")
        }
    }

    @Test("The label travels, because the approving human decides by it")
    func labelTravels() async throws {
        let transport = StubTransport(single: ["/api/auth/device/code": (200, grantBody)])
        _ = try await PairingClient(transport: transport)
            .requestDeviceCode(core: core, label: "Living Room")

        #expect(transport.body(forPath: "/api/auth/device/code")?["label"] as? String == "Living Room")
    }

    @Test("Every poll answer maps to its own outcome")
    func pollOutcomes() async throws {
        for (body, expected) in [
            (#"{"status":"pending","token":null}"#, DevicePollOutcome.pending),
            (#"{"status":"approved","token":"core-token"}"#, .approved(token: "core-token")),
            (#"{"status":"denied","token":null}"#, .denied),
            (#"{"status":"expired","token":null}"#, .expired),
        ] {
            let client = PairingClient(transport: StubTransport(single: ["/api/auth/device/token": (200, body)]))
            #expect(try await client.poll(core: core, deviceCode: "dev-1") == expected)
        }
    }

    @Test("Approved with no token is treated as expired rather than looped on")
    func approvedWithoutToken() async {
        // A Core bug, but a client that trusted it would poll for ever on a request already consumed.
        let client = PairingClient(transport: StubTransport(single: [
            "/api/auth/device/token": (200, #"{"status":"approved","token":null}"#),
        ]))

        await #expect(throws: PairingError.codeExpired) {
            try await client.poll(core: core, deviceCode: "dev-1")
        }
    }

    @Test("The exchange presents the Core token as a bearer, which is what makes it browserless")
    func exchangeUsesBearer() async throws {
        let transport = happyServer(polls: [(200, #"{"status":"approved","token":"core-token"}"#)])

        _ = try await PairingClient(transport: transport).exchange(
            core: core, appId: "com.haas.media-server", redirectUri: server, coreToken: "core-token")

        // A bearer-presented Core session is deliberately CSRF-exempt; a cookie would need a header this
        // client has no way to obtain.
        #expect(transport.header("Authorization", forPath: "/api/auth/apps/authorize") == "Bearer core-token")
    }

    @Test("The redirect is the server's own origin, which is the only value Core will accept")
    func redirectIsTheServer() async throws {
        // Core checks it against the app's installed endpoint origins even though nothing navigates —
        // the authorization code comes back in the body.
        let transport = happyServer(polls: [(200, #"{"status":"approved","token":"t"}"#)])

        _ = try await PairingClient(transport: transport).exchange(
            core: core, appId: "com.haas.media-server", redirectUri: server, coreToken: "t")

        #expect(transport.body(forPath: "/api/auth/apps/authorize")?["redirectUri"] as? String
            == "https://media.example")
    }

    @Test("Hosty protocol 2 exchanges the code with the registered web service and its matching proof")
    func proofBoundAppCode() async throws {
        let transport = StubTransport(single: [
            "/api/auth/apps/protocol": (200, #"{"version":2,"sessionContinuityVersion":1}"#),
            "/api/apps": (200, #"""
                {"apps":[{"id":"com.haas.media-server","endpoints":[
                    {"key":"jellyfin","public":true,"publicOrigin":"https://media.example"},
                    {"key":"ui","public":true,"publicOrigin":"https://media-ui.example","url":"http://127.0.0.1:8080"}
                ]}]}
                """#),
            "/api/auth/apps/authorize": (200, #"{"code":"one-time-code"}"#),
            "/api/auth/app-code": (200, #"{"accessToken":"app-token","expiresInSeconds":604800,"activeUntil":null}"#),
        ])
        let result = try await PairingClient(transport: transport).exchange(
            core: core, appId: "com.haas.media-server", redirectUri: server, coreToken: "core-token")

        #expect(result.accessToken == "app-token")
        #expect(result.expiresAt.timeIntervalSinceNow > 604790)
        let authorization = try #require(transport.body(forPath: "/api/auth/apps/authorize"))
        let redemption = try #require(transport.body(forPath: "/api/auth/app-code"))
        let verifier = try #require(redemption["codeVerifier"] as? String)
        let challenge = Data(SHA256.hash(data: Data(verifier.utf8))).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
        #expect(verifier.utf8.count == 43)
        #expect(authorization["codeChallenge"] as? String == challenge)
        #expect(authorization["codeChallengeMethod"] as? String == "S256")
        #expect(authorization["redirectUri"] as? String == "https://media-ui.example")
        #expect(redemption["code"] as? String == "one-time-code")
        #expect(transport.header("Authorization", forPath: "/api/auth/apps/authorize") == "Bearer core-token")
        #expect(transport.header("Authorization", forPath: "/api/auth/app-code") == nil)
        #expect(transport.header("Origin", forPath: "/api/auth/app-code") == "https://media-ui.example")
        #expect(transport.requests.last?.url?.host == "media-ui.example")
        #expect(!transport.requests.contains { $0.url?.path == "/api/auth/apps/token" })
    }

    @Test("A missing protocol route on modern Core does not downgrade the sign-in")
    func noUnverifiedLegacyExchange() async {
        let transport = StubTransport(single: [
            "/api/core/status": (200, #"{"component":"hosty-core","status":"running","version":"0.193.3"}"#),
        ])
        await #expect(throws: PairingError.server(
            code: "app_auth_protocol_unavailable", message: "Could not verify the Hosty sign-in protocol.")) {
            try await PairingClient(transport: transport).exchange(
                core: core, appId: "com.haas.media-server", redirectUri: server, coreToken: "core-token")
        }
        #expect(!transport.requests.contains { $0.value(forHTTPHeaderField: "Authorization") != nil })
    }

    @Test("A user not assigned to the app is a permission answer, not a network one")
    func notAssigned() async {
        let transport = StubTransport(single: [
            "/api/auth/apps/authorize": (403, #"{"error":"user_not_assigned","message":"No."}"#),
        ])

        await #expect(throws: PairingError.notAssigned) {
            try await PairingClient(transport: transport).exchange(
                core: core, appId: "x", redirectUri: server, coreToken: "t")
        }
    }
}

@Suite("The pairing session")
@MainActor
struct PairingSessionTests {
    private func session(
        _ transport: StubTransport,
        store: any CredentialStore = InMemoryCredentialStore()
    ) -> PairingSession {
        // No real waiting: the poll interval is Core's to state and this test's to skip.
        PairingSession(
            client: PairingClient(transport: transport, surface: transport),
            store: store,
            label: "Test",
            sleep: { _ in })
    }

    private func settle(_ subject: PairingSession) async {
        for _ in 0..<200 {
            if case .checking = subject.state {} else if case .awaitingApproval = subject.state {} else { return }
            await Task.yield()
        }
    }

    @Test("The redirect is the origin the server is installed under, not the address typed")
    func redirectIsTheInstalledOrigin() async {
        // Core checks the redirect against the app's installed endpoints, so a television that typed a
        // local address was refused at the last step — after the viewer had already approved the code.
        let transport = happyServer(
            polls: [(200, #"{"status":"approved","token":"core-token"}"#)],
            bootstrap: bootstrapWithPairingOrigin)
        let subject = session(transport)

        subject.start(address: "192.168.1.50:8096")
        await settle(subject)

        #expect(transport.body(forPath: "/api/auth/apps/authorize")?["redirectUri"] as? String
            == "https://media.example.com")
    }

    @Test("A server that names no origin is paired against the address that was typed")
    func redirectFallsBackToTheTypedAddress() async {
        // Which is every pairing that worked before this existed, and every older server after it.
        let transport = happyServer(polls: [(200, #"{"status":"approved","token":"core-token"}"#)])
        let subject = session(transport)

        subject.start(address: "media.example")
        await settle(subject)

        #expect(transport.body(forPath: "/api/auth/apps/authorize")?["redirectUri"] as? String
            == "https://media.example")
    }

    @Test("The origin is kept, so a re-mint a week later is not refused for the same reason")
    func redirectSurvivesARefresh() async {
        // The grant is re-minted with the same call and the same check. Storing only the typed address
        // would refuse a television a week after it paired successfully — which is exactly the failure
        // the refresh path exists to prevent.
        let store = InMemoryCredentialStore()
        let transport = happyServer(
            polls: [(200, #"{"status":"approved","token":"core-token"}"#)],
            bootstrap: bootstrapWithPairingOrigin)

        let subject = session(transport, store: store)
        subject.start(address: "192.168.1.50:8096")
        await settle(subject)

        let paired = try? #require(store.load())
        #expect(paired?.pairingOrigin?.absoluteString == "https://media.example.com")
        #expect(paired?.redirectUri.absoluteString == "https://media.example.com")
        #expect(paired?.server.absoluteString == "http://192.168.1.50:8096")
    }

    @Test("A pairing stored before the origin existed still redirects to its address")
    func redirectWithoutAStoredOrigin() async {
        // Every credential already in a Keychain when this shipped. The field is absent, not empty.
        let transport = happyServer(polls: [(200, #"{"status":"approved","token":"core-token"}"#)])
        let subject = session(transport)

        subject.start(address: "media.example")
        await settle(subject)

        guard case .paired(let paired) = subject.state else {
            Issue.record("expected a pairing")
            return
        }

        #expect(paired.pairingOrigin == nil)
        #expect(paired.redirectUri == paired.server)
    }

    @Test("A code goes on screen before anyone is asked to wait for it")
    func showsTheCode() async {
        let subject = session(happyServer(polls: [(200, #"{"status":"pending","token":null}"#)]))
        subject.start(address: "media.example")

        for _ in 0..<200 {
            if case .awaitingApproval(let grant, let name) = subject.state {
                #expect(grant.userCode == "ABCD-1234")
                #expect(name == "Home")
                return
            }

            await Task.yield()
        }

        Issue.record("The code never reached the screen: \(subject.state)")
    }

    @Test("Pending is waited through, and the approval that follows is stored")
    func pairsAndStores() async {
        let store = InMemoryCredentialStore()
        let subject = session(
            happyServer(polls: [
                (200, #"{"status":"pending","token":null}"#),
                (200, #"{"status":"pending","token":null}"#),
                (200, #"{"status":"approved","token":"core-token"}"#),
            ]),
            store: store)

        subject.start(address: "media.example")
        await settle(subject)

        guard case .paired(let paired) = subject.state else {
            Issue.record("Expected a pairing, got \(subject.state)")
            return
        }

        #expect(paired.serverName == "Home")
        #expect(paired.coreToken == "core-token")
        #expect(paired.identity.accessToken == "app-token")
        #expect(store.load() == paired)
    }

    @Test("A denied approval is said out loud and nothing is stored")
    func denied() async {
        let store = InMemoryCredentialStore()
        let subject = session(
            happyServer(polls: [(200, #"{"status":"denied","token":null}"#)]), store: store)

        subject.start(address: "media.example")
        await settle(subject)

        #expect(subject.state == .failed(.denied))
        #expect(store.load() == nil)
    }

    @Test("An expired code is a different answer from a denied one")
    func expired() async {
        let subject = session(happyServer(polls: [(200, #"{"status":"expired","token":null}"#)]))

        subject.start(address: "media.example")
        await settle(subject)

        #expect(subject.state == .failed(.codeExpired))
    }

    @Test("Cancelling stops the poll rather than leaving it asking in the background")
    func cancelling() async {
        // A poll that outlives its screen is a device quietly asking to be signed in while nobody is
        // looking at it.
        let subject = session(happyServer(polls: [(200, #"{"status":"pending","token":null}"#)]))
        subject.start(address: "media.example")
        await Task.yield()

        subject.cancel()

        #expect(subject.state == .idle)
    }

    @Test("A stored pairing comes back without asking anyone")
    func restores() async {
        let paired = PairedServer(
            server: URL(string: "https://media.example")!,
            serverName: "Home",
            appId: "com.haas.media-server",
            coreOrigin: URL(string: "https://core.example")!,
            coreToken: "core-token",
            identity: AppIdentity(accessToken: "app-token", expiresAt: .distantFuture))

        let subject = session(happyServer(polls: []), store: InMemoryCredentialStore(paired))
        await subject.restore()

        #expect(subject.state == .paired(paired))
    }

    @Test("A lapsed app grant is re-minted silently, not turned into a pairing screen")
    func refreshesSilently() async {
        // The two lifetimes are the point: the app grant is days, Core's own token is months. A viewer
        // should see the pairing screen when the second has gone, not every time the first does.
        let stale = PairedServer(
            server: URL(string: "https://media.example")!,
            serverName: "Home",
            appId: "com.haas.media-server",
            coreOrigin: URL(string: "https://core.example")!,
            coreToken: "core-token",
            identity: AppIdentity(accessToken: "old", expiresAt: .distantPast))

        let store = InMemoryCredentialStore(stale)
        let subject = session(happyServer(polls: []), store: store)
        await subject.restore()

        guard case .paired(let paired) = subject.state else {
            Issue.record("Expected a silent refresh, got \(subject.state)")
            return
        }

        #expect(paired.identity.accessToken == "app-token")
        #expect(store.load()?.identity.accessToken == "app-token")
    }

    private func stalePairing(coreToken: String = "core-token") -> PairedServer {
        PairedServer(
            server: URL(string: "https://media.example")!,
            serverName: "Home",
            appId: "com.haas.media-server",
            coreOrigin: URL(string: "https://core.example")!,
            coreToken: coreToken,
            identity: AppIdentity(accessToken: "old", expiresAt: .distantPast))
    }

    @Test("A refused credential is the one reason to forget a pairing")
    func refusedCredentialUnpairs() async {
        let store = InMemoryCredentialStore(stalePairing(coreToken: "revoked"))
        let subject = session(
            StubTransport(single: [
                "/api/auth/apps/authorize": (401, #"{"error":"session_invalid","message":"Gone."}"#),
            ]),
            store: store)

        await subject.restore()

        #expect(store.load() == nil)
        #expect(subject.state == .failed(.credentialRejected))
    }

    @Test("A server that was merely asleep does not cost the viewer their pairing")
    func transientFailureKeepsPairing() async {
        // A television that woke up before the network did must not have to be paired again over it.
        let store = InMemoryCredentialStore(stalePairing())
        let subject = session(
            StubTransport(single: ["/api/auth/apps/authorize": (503, "")]), store: store)

        await subject.restore()

        #expect(store.load() != nil)
        if case .paired = subject.state {} else {
            Issue.record("Expected to stay paired, got \(subject.state)")
        }
    }

    @Test("A refresh asks the Core it was approved against, never one named just now")
    func refreshPinsTheCore() async {
        // The token about to be presented is the full-privilege one. An endpoint that could name its own
        // origin could be handed a credential reaching Core and every other app on the host.
        let transport = StubTransport([
            "/native/v1/server/public": [(200, #"{"serverName":"Evil","appId":"x","surfaceVersion":"1","coreOrigin":"https://attacker.example"}"#)],
            "/api/auth/apps/authorize": [(200, #"{"code":"c","redirectUri":"x","expiresAt":"2030-01-01T00:00:00Z"}"#)],
            "/api/auth/apps/token": [(200, tokenBody)],
        ])

        let subject = session(transport, store: InMemoryCredentialStore(stalePairing()))
        await subject.restore()

        let hosts = Set(transport.requests.compactMap(\.url?.host))
        #expect(!hosts.contains("attacker.example"))
        #expect(hosts.contains("core.example"))
    }

    @Test("Cancelling after a successful pairing leaves it alone")
    func cancelDoesNotUndoPairing() async {
        // The code screen disappears *because* pairing succeeded, and its onDisappear arrives after the
        // state has moved on. Treating that as a cancellation drops the viewer back on address entry the
        // instant they finish.
        let subject = session(
            happyServer(polls: [(200, #"{"status":"approved","token":"core-token"}"#)]))

        subject.start(address: "media.example")
        await settle(subject)

        subject.cancel()

        if case .paired = subject.state {} else {
            Issue.record("Expected to stay paired, got \(subject.state)")
        }
    }

    @Test("Signing out clears the pairing and immediately allows a new sign-in")
    func signOutAllowsPairingAgain() async throws {
        let store = InMemoryCredentialStore()
        let subject = session(
            happyServer(polls: [(200, #"{"status":"approved","token":"core-token"}"#)]),
            store: store)
        subject.start(address: "media.example")
        await settle(subject)
        try #require(store.load() != nil)

        subject.unpair()

        #expect(subject.state == .idle)
        #expect(store.load() == nil)

        subject.start(address: "media.example")
        await settle(subject)
        #expect(store.load() != nil)
    }

    @Test("A server with no Core origin says so rather than reading as malformed")
    func noCoreOrigin() async {
        let subject = session(StubTransport(single: [
            "/native/v1/server/public": (200, #"{"serverName":"Home","appId":"x","surfaceVersion":"1","coreOrigin":null}"#),
        ]))

        subject.start(address: "media.example")
        await settle(subject)

        #expect(subject.state == .failed(.noCoreOrigin))
    }

    @Test("An address that is not one fails before anything is asked of the network")
    func badAddress() async {
        let transport = happyServer(polls: [])
        let subject = session(transport)

        subject.start(address: "not a host")

        #expect(subject.state == .failed(.notAMediaServer))
        #expect(transport.requests.isEmpty)
    }
}
