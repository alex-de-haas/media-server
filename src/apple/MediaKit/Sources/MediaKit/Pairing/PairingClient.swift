import CryptoKit
import Foundation
import MediaServerAPI
import OpenAPIRuntime

/// The HTTP the pairing chain needs, behind a protocol so the chain can be tested without a server.
public protocol HTTPTransport: Sendable {
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse)
}

/// `URLSession`, with cookies off.
///
/// Cookies are not isolated by port, so two Hosty hosts at one address on different ports would share a
/// jar and overwrite each other's sessions. Every credential here is attached by hand instead.
public struct URLSessionTransport: HTTPTransport {
    private let session: URLSession

    public init() {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil
        configuration.httpShouldSetCookies = false
        configuration.timeoutIntervalForRequest = 15
        session = URLSession(configuration: configuration, delegate: NoRedirects(), delegateQueue: nil)
    }

    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw PairingError.unreachable("The server did not answer over HTTP.")
        }

        return (data, http)
    }

    private final class NoRedirects: NSObject, URLSessionTaskDelegate {
        func urlSession(
            _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
            newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void
        ) {
            completionHandler(nil)
        }
    }
}

/// Uses Hosty's device authorization and app identity protocols to sign in without a browser.
public struct PairingClient: Sendable {
    private let transport: any HTTPTransport

    /// Where the generated client sends its requests, so a test can point it somewhere that is not the
    /// network.
    private let surface: (any ClientTransport)?

    /// Two transports, because there are two servers with two contracts. `transport` carries Core's API,
    /// which publishes no document and is read by hand; `surface` carries our own, which is generated.
    public init(
        transport: any HTTPTransport = URLSessionTransport(),
        surface: (any ClientTransport)? = nil
    ) {
        self.transport = transport
        self.surface = surface
    }

    // MARK: - 1. Who is answering

    /// Asks an address whether it is a Media Server, and where its Core is.
    ///
    /// The one call here that goes through the **generated** client, because it is the one call on our
    /// own surface — the rest of the chain is Core's API, which publishes no document. So this route
    /// cannot drift from `src/api/openapi/` and the others are still read by hand.
    public func bootstrap(server: URL) async throws -> ServerBootstrap {
        do {
            let client = MediaServerAPIClient.make(server: server, token: nil, transport: surface)
            let answer = try await client.getNativeV1ServerPublic()
            return ServerBootstrap(try answer.ok.body.json)
        } catch let error as PairingError {
            throw error
        } catch let error as ClientError {
            // "Nothing answered" and "something answered wrongly" are different sentences on screen, and
            // collapsing them tells a viewer whose server is merely asleep that they typed the wrong
            // address. The generated client wraps both, so the cause has to be unwrapped.
            if let url = error.underlyingError as? URLError {
                throw PairingError.unreachable(url.localizedDescription)
            }

            // Anything else: a status this surface does not document, or a body it does not describe.
            throw PairingError.notAMediaServer
        } catch {
            throw PairingError.notAMediaServer
        }
    }

    // MARK: - 2. A code for a human to approve

    public func requestDeviceCode(core: URL, label: String) async throws -> DeviceCodeGrant {
        var request = URLRequest(url: core.appendingPathComponent("api/auth/device/code"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONEncoder().encode(["label": label])

        let (data, response) = try await send(request)

        // The device routes arrived in Core 0.73.0. Against an older host they are simply absent, and
        // saying "this host is too old" beats a bare 404 the viewer cannot act on.
        if response.statusCode == 404 {
            throw PairingError.coreTooOld
        }

        if response.statusCode == 429 {
            throw PairingError.throttled
        }

        guard response.statusCode == 200,
              let grant = try? JSONDecoder.pairing.decode(DeviceCodeGrant.self, from: data)
        else {
            throw error(from: data, status: response.statusCode)
        }

        return grant
    }

    // MARK: - 3. Waiting for it

    public func poll(core: URL, deviceCode: String) async throws -> DevicePollOutcome {
        var request = URLRequest(url: core.appendingPathComponent("api/auth/device/token"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONEncoder().encode(["deviceCode": deviceCode])

        let (data, response) = try await send(request)
        guard response.statusCode == 200,
              let answer = try? JSONDecoder.pairing.decode(DevicePollAnswer.self, from: data)
        else {
            throw error(from: data, status: response.statusCode)
        }

        switch answer.status {
        case "approved":
            // Approved with no token would be a Core bug, but a client that trusted it would loop for
            // ever on a request that has already been consumed.
            guard let token = answer.token else { throw PairingError.codeExpired }
            return .approved(token: token)
        case "pending": return .pending
        case "denied": return .denied
        default: return .expired
        }
    }

    // MARK: - 4. Narrowing it to this app

    /// Gets an app-scoped grant. On protocol 2, the installed web service redeems a proof-bound code
    /// with its own service credential.
    public func exchange(core: URL, appId: String, redirectUri: URL, coreToken: String) async throws -> AppIdentity {
        let proof: AppCodeProof?
        if try await requiresAppCodeProof(core: core) {
            let origin = try await appWebOrigin(core: core, appId: appId, coreToken: coreToken)
            proof = AppCodeProof(origin: origin)
        } else {
            proof = nil
        }

        var authorize = URLRequest(url: core.appendingPathComponent("api/auth/apps/authorize"))
        authorize.httpMethod = "POST"
        authorize.setValue("application/json", forHTTPHeaderField: "Content-Type")
        authorize.setValue("Bearer \(coreToken)", forHTTPHeaderField: "Authorization")
        var authorization = ["appId": appId, "redirectUri": (proof?.origin ?? redirectUri).absoluteString]
        if let proof {
            authorization["codeChallenge"] = proof.challenge
            authorization["codeChallengeMethod"] = "S256"
        }
        authorize.httpBody = try JSONEncoder().encode(authorization)

        let (authorizeData, authorizeResponse) = try await send(authorize)
        guard authorizeResponse.statusCode == 200,
              let code = try? JSONDecoder.pairing.decode(AuthorizeAnswer.self, from: authorizeData).code
        else {
            throw error(from: authorizeData, status: authorizeResponse.statusCode)
        }

        if let proof {
            return try await redeemAppCode(code, proof: proof)
        }

        var token = URLRequest(url: core.appendingPathComponent("api/auth/apps/token"))
        token.httpMethod = "POST"
        token.setValue("application/json", forHTTPHeaderField: "Content-Type")
        token.httpBody = try JSONEncoder().encode(["code": code])

        let (tokenData, tokenResponse) = try await send(token)
        guard tokenResponse.statusCode == 200,
              let identity = try? JSONDecoder.pairing.decode(TokenAnswer.self, from: tokenData)
        else {
            throw error(from: tokenData, status: tokenResponse.statusCode)
        }

        return AppIdentity(accessToken: identity.accessToken, expiresAt: identity.expiresAt)
    }

    private func requiresAppCodeProof(core: URL) async throws -> Bool {
        let metadata = URLRequest(
            url: core.appendingPathComponent("api/auth/apps/protocol"),
            cachePolicy: .reloadIgnoringLocalAndRemoteCacheData)
        let (data, response) = try await send(metadata)
        if response.statusCode == 200,
           let protocolInfo = try? JSONDecoder().decode(AppAuthProtocol.self, from: data),
           protocolInfo.version == 2 {
            return true
        }

        // A missing protocol route is only trustworthy on a verified legacy Core.
        if response.statusCode == 404 {
            let statusRequest = URLRequest(url: core.appendingPathComponent("api/core/status"))
            let (statusData, statusResponse) = try await send(statusRequest)
            if statusResponse.statusCode == 200,
               let status = try? JSONDecoder().decode(CoreStatus.self, from: statusData),
               status.supportsLegacyAppAuth {
                return false
            }
        } else if response.statusCode != 200 {
            throw error(from: data, status: response.statusCode)
        }

        throw PairingError.server(
            code: "app_auth_protocol_unavailable", message: "Could not verify the Hosty sign-in protocol.")
    }

    private func appWebOrigin(core: URL, appId: String, coreToken: String) async throws -> URL {
        var request = URLRequest(url: core.appendingPathComponent("api/apps"))
        request.setValue("Bearer \(coreToken)", forHTTPHeaderField: "Authorization")
        let (data, response) = try await send(request)
        guard response.statusCode == 200 else { throw error(from: data, status: response.statusCode) }

        guard let directory = try? JSONDecoder().decode(AppDirectory.self, from: data) else {
            throw PairingError.server(code: "app_directory_invalid", message: "Could not read the Hosty app directory.")
        }
        guard let app = directory.apps.first(where: { $0.id == appId }) else {
            throw PairingError.notAssigned
        }
        guard let endpoint = app.endpoints.first(where: { $0.key == "ui" && $0.isPublic }),
              let origin = [endpoint.publicOrigin, endpoint.browserOrigin, endpoint.localOrigin, endpoint.url]
                .compactMap({ $0.flatMap(Self.appOrigin) }).first
        else {
            throw PairingError.server(
                code: "app_web_origin_missing", message: "Hosty did not advertise a Media Server web address for sign-in.")
        }
        return origin
    }

    private static func appOrigin(_ address: String) -> URL? {
        guard let components = URLComponents(string: address),
              let host = components.host, !host.isEmpty,
              components.user == nil, components.password == nil,
              components.query == nil, components.fragment == nil,
              components.path.isEmpty || components.path == "/",
              components.scheme == "https" || (components.scheme == "http" && PairingSession.isOnThisNetwork(host))
        else { return nil }
        return PairingSession.normalise(address)
    }

    private func redeemAppCode(_ code: String, proof: AppCodeProof) async throws -> AppIdentity {
        var request = URLRequest(url: proof.origin.appendingPathComponent("api/auth/app-code"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue(proof.origin.absoluteString, forHTTPHeaderField: "Origin")
        request.httpBody = try JSONEncoder().encode(["code": code, "codeVerifier": proof.verifier])

        let (data, response) = try await send(request)
        guard response.statusCode == 200 else {
            let failure = try? JSONDecoder().decode(AppCodeError.self, from: data)
            throw PairingError.server(code: failure?.code ?? "http_\(response.statusCode)",
                message: failure?.message ?? "Media Server could not finish sign-in (HTTP \(response.statusCode)).")
        }
        guard let grant = try? JSONDecoder().decode(AppCodeGrant.self, from: data),
              !grant.accessToken.isEmpty, grant.expiresInSeconds > 0 else {
            throw PairingError.server(code: "app_grant_invalid", message: "Media Server returned an invalid sign-in token.")
        }
        return AppIdentity(accessToken: grant.accessToken, expiresAt: Date().addingTimeInterval(grant.expiresInSeconds))
    }

    // MARK: - Plumbing

    private func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        do {
            return try await transport.send(request)
        } catch let error as PairingError {
            throw error
        } catch {
            throw PairingError.unreachable(error.localizedDescription)
        }
    }

    /// Core answers failures with a code and a message. The two worth naming are named; the rest are
    /// carried through rather than flattened, because a reason a viewer can read beats "failed".
    private func error(from data: Data, status: Int) -> PairingError {
        let failure = try? JSONDecoder.pairing.decode(ErrorAnswer.self, from: data)

        switch failure?.error {
        case "user_not_assigned", "app_access_denied":
            return .notAssigned
        case "device_code_throttled":
            return .throttled
        default:
            break
        }

        // A refused credential has to be told apart from a server having a bad day, because only the
        // first is a reason to forget a pairing.
        if status == 401 || status == 403 {
            return .credentialRejected
        }

        guard let failure else {
            return .server(code: "http_\(status)", message: "The server answered \(status).")
        }

        return .server(code: failure.error, message: failure.message ?? "")
    }

    private struct DevicePollAnswer: Decodable {
        let status: String
        let token: String?
    }

    private struct AuthorizeAnswer: Decodable {
        let code: String
    }

    private struct TokenAnswer: Decodable {
        let accessToken: String
        let expiresAt: Date
    }

    private struct AppAuthProtocol: Decodable {
        let version: Int
    }

    private struct CoreStatus: Decodable {
        let component: String
        let status: String
        let version: String

        var supportsLegacyAppAuth: Bool {
            let parts = version.split(separator: ".", omittingEmptySubsequences: false)
            guard component == "hosty-core", status == "running", parts.count == 3,
                  let minor = Int(parts[1]), (73..<120).contains(minor), let patch = Int(parts[2]),
                  patch >= 0 else { return false }
            return version == "0.\(minor).\(patch)"
        }
    }

    private struct AppDirectory: Decodable {
        struct App: Decodable {
            let id: String
            let endpoints: [Endpoint]
        }

        struct Endpoint: Decodable {
            let key: String
            let isPublic: Bool
            let publicOrigin: String?
            let browserOrigin: String?
            let localOrigin: String?
            let url: String?

            enum CodingKeys: String, CodingKey {
                case key, publicOrigin, browserOrigin, localOrigin, url
                case isPublic = "public"
            }
        }

        let apps: [App]
    }

    private struct AppCodeProof {
        let origin: URL
        let verifier: String
        let challenge: String

        init(origin: URL) {
            self.origin = origin
            let verifier = Self.base64URL(Data((0..<32).map { _ in UInt8.random(in: .min ... .max) }))
            self.verifier = verifier
            challenge = Self.base64URL(Data(SHA256.hash(data: Data(verifier.utf8))))
        }

        private static func base64URL(_ data: Data) -> String {
            data.base64EncodedString()
                .replacingOccurrences(of: "+", with: "-")
                .replacingOccurrences(of: "/", with: "_")
                .replacingOccurrences(of: "=", with: "")
        }
    }

    private struct AppCodeGrant: Decodable {
        let accessToken: String
        let expiresInSeconds: TimeInterval
    }

    private struct AppCodeError: Decodable {
        let code: String
        let message: String?
    }

    private struct ErrorAnswer: Decodable {
        let error: String
        let message: String?
    }
}

/// ISO-8601 as Core writes it, and as this reads it back.
///
/// A `FormatStyle` rather than an `ISO8601DateFormatter`: the formatter is a reference type that is not
/// `Sendable`, so sharing one is a concurrency error, and building one per call to avoid that would be
/// paying for a date parse with an allocation.
enum PairingDates {
    static let fractional = Date.ISO8601FormatStyle(includingFractionalSeconds: true)
    static let whole = Date.ISO8601FormatStyle()

    /// Core states fractional seconds; other things on the same wire do not. Accepting both costs one
    /// fallback and saves a class of failure that only shows up on a round second.
    static func parse(_ text: String) -> Date? {
        (try? fractional.parse(text)) ?? (try? whole.parse(text))
    }

    static func format(_ date: Date) -> String {
        fractional.format(date)
    }
}

extension JSONDecoder {
    /// Core writes camelCase and ISO-8601 with fractional seconds; `.iso8601` alone rejects those.
    static var pairing: JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let text = try container.decode(String.self)
            guard let date = PairingDates.parse(text) else {
                throw DecodingError.dataCorruptedError(
                    in: container, debugDescription: "Not an ISO-8601 date: \(text)")
            }

            return date
        }

        return decoder
    }
}
