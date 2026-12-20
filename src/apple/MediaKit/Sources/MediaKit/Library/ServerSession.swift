import Foundation
import HTTPTypes
import MediaServerAPI
import Observation
import OpenAPIRuntime

/// A paired server, with a credential that keeps itself alive.
///
/// The app grant states an `expiresAt` thirty days out — its *absolute* cap — but it also lapses after
/// seven days idle, and nothing in the token says which of the two will come first. So a television left
/// alone for a week holds a credential that looks fresh and is not. A clock cannot tell; only a request
/// can, and the answer is a `401`.
///
/// That is why the refresh lives in a middleware rather than in a check before each call: the retry is
/// then invisible to everything above it, and there is exactly one place that knows how to re-mint.
@MainActor
@Observable
public final class ServerSession {
    public private(set) var paired: PairedServer

    /// Set after sign-out or a permanent refusal from Core. The root view returns to pairing.
    ///
    /// It has to be a signal rather than a silent `nil`: the stored grant's absolute expiry can still be
    /// weeks away, so the next launch would restore it as paired and fail exactly the same way.
    public private(set) var credentialLost = false

    private let store: any CredentialStore
    private let pairing: PairingClient
    private let transport: (any ClientTransport)?

    /// Serialises re-minting, so five requests failing together produce one exchange rather than five.
    private var refreshing: Task<RefreshOutcome, Never>?

    /// One loader for the whole app, so the poster grid's cache survives moving between tabs. Not
    /// observed: it is a service, and nothing redraws because a cache filled.
    @ObservationIgnored
    public private(set) var artwork: ArtworkLoader!

    @ObservationIgnored public private(set) var indexing: IndexingFeed!

    public init(
        paired: PairedServer,
        store: any CredentialStore = KeychainCredentialStore(),
        pairing: PairingClient = PairingClient(),
        transport: (any ClientTransport)? = nil
    ) {
        self.paired = paired
        self.store = store
        self.pairing = pairing
        self.transport = transport
        self.indexing = IndexingFeed(session: self)

        // Built here rather than lazily: every stored property is set, so capturing self is legal, and
        // `@Observable` has no lazy of its own.
        artwork = ArtworkLoader(
            token: { [weak self] in await self?.tokenForArtwork() },
            refresh: { [weak self] in await self?.refreshForArtwork() })
    }

    nonisolated private func tokenForArtwork() async -> String? {
        await currentToken()
    }

    nonisolated private func refreshForArtwork() async -> String? {
        await self.refreshToken()
    }

    /// The generated client, pointed at this server and carrying the current credential.
    public func api() -> Client {
        MediaServerAPIClient.make(
            server: paired.server,
            token: nil,
            transport: transport,
            middlewares: [RefreshingBearerMiddleware(
                token: { [weak self] in await self?.currentToken() },
                refresh: { [weak self] in await self?.refreshToken() })])
    }

    /// SSE uses the same bearer refresh flow as REST, with a streaming URLSession body.
    func eventBytes(using network: URLSession) async throws -> URLSession.AsyncBytes {
        guard let token = currentToken() else { throw CancellationError() }

        var request = URLRequest(url: paired.server.appendingPathComponent("native/v1/events"))
        request.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        var (bytes, response) = try await network.bytes(for: request)
        if (response as? HTTPURLResponse)?.statusCode == 401, let token = await refreshToken() {
            bytes.task.cancel()
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
            (bytes, response) = try await network.bytes(for: request)
        }
        guard let http = response as? HTTPURLResponse, http.statusCode == 200,
              http.mimeType == "text/event-stream" else {
            bytes.task.cancel()
            throw URLError(.badServerResponse)
        }
        return bytes
    }

    func voiceRequest() throws -> URLRequest {
        guard let token = currentToken() else { throw ViewingFailure.unavailable }
        return try ViewingVoice.request(server: paired.server, token: token)
    }

    private func currentToken() -> String? {
        credentialLost ? nil : paired.identity.accessToken
    }

    public func signOut() {
        refreshing?.cancel()
        store.clear()
        credentialLost = true
    }

    /// Re-mints the app grant from the Core token, once, however many callers ask at the same moment.
    private enum RefreshOutcome: Sendable {
        case minted(AppIdentity)
        case transient
        case terminal
    }

    private func refreshToken() async -> String? {
        guard !credentialLost else { return nil }

        if let inFlight = refreshing {
            return token(from: await inFlight.value)
        }

        let task = Task<RefreshOutcome, Never> { [paired, pairing] in
            do {
                let identity = try await pairing.exchange(
                    core: paired.coreOrigin,
                    appId: paired.appId,
                    redirectUri: paired.redirectUri,
                    coreToken: paired.coreToken)

                return .minted(identity)
            } catch {
                // The same distinction `PairingSession.restore()` draws: a refusal is over, a server
                // having a bad day is not. Only the first is a reason to forget a pairing.
                return (error as? PairingError)?.isTerminal == true ? .terminal : .transient
            }
        }

        refreshing = task
        let outcome = await task.value
        refreshing = nil
        guard !credentialLost else { return nil }

        switch outcome {
        case .minted(let identity):
            paired.identity = identity
            store.save(paired)
        case .terminal:
            signOut()
        case .transient:
            break
        }

        return token(from: outcome)
    }

    private func token(from outcome: RefreshOutcome) -> String? {
        if !credentialLost, case .minted(let identity) = outcome { return identity.accessToken }
        return nil
    }
}

/// Attaches the app identity token, and re-mints it once when the server says it is no longer good.
struct RefreshingBearerMiddleware: ClientMiddleware {
    let token: @Sendable () async -> String?
    let refresh: @Sendable () async -> String?

    func intercept(
        _ request: HTTPRequest,
        body: HTTPBody?,
        baseURL: URL,
        operationID: String,
        next: (HTTPRequest, HTTPBody?, URL) async throws -> (HTTPResponse, HTTPBody?)
    ) async throws -> (HTTPResponse, HTTPBody?) {
        var authorised = request
        if let token = await token() {
            authorised.headerFields[.authorization] = "Bearer \(token)"
        }

        let (response, responseBody) = try await next(authorised, body, baseURL)

        // Only a request with nothing to send is retried. An `HTTPBody` is a stream and is consumed by
        // the attempt that failed, so replaying one would send an empty body and call it a retry.
        guard response.status == .unauthorized, body == nil, let fresh = await refresh() else {
            return (response, responseBody)
        }

        var retry = request
        retry.headerFields[.authorization] = "Bearer \(fresh)"
        return try await next(retry, nil, baseURL)
    }
}
