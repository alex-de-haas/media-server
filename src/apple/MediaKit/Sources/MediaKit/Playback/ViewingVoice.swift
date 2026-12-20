import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// One conversation attached to a single edition and pause. The client never connects to a vendor.
@MainActor
public final class ViewingVoice {
    public enum Event: Sendable, Equatable {
        case ready
        case audio(Data)
        case caption(String, user: Bool)
    }

    private struct Start: Encodable {
        let itemId: String
        let mediaSourceId: String
        let positionTicks: Int64
        let subtitleStreamId: String?
        let microphone: Bool
        let question: String?
    }

    private struct Caption: Decodable {
        let speaker: String
        let text: String
    }

    private final class LocalOnly: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest,
                        completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
            completionHandler(nil)
        }
    }

    private let network: URLSession
    private let socket: URLSessionWebSocketTask
    private let microphone: Bool
    private let opening: String

    public init(assistant: ViewingAssistant, itemID: String, stream: PlayableStream, position: Double,
                microphone: Bool, question: String?) throws {
        guard let request = try assistant.liveRequest?() else { throw ViewingFailure.unavailable }
        self.opening = try Self.start(itemID: itemID, stream: stream, position: position,
                                      microphone: microphone, question: question)
        self.microphone = microphone
        network = URLSession(configuration: .ephemeral, delegate: LocalOnly(), delegateQueue: nil)
        socket = network.webSocketTask(with: request)
        socket.maximumMessageSize = 96_000
    }

    static func request(server: URL, token: String) throws -> URLRequest {
        guard var url = URLComponents(url: server.appendingPathComponent("native/v1/playback/live"),
                                      resolvingAgainstBaseURL: false),
              url.scheme == "https" || url.scheme == "http", url.user == nil,
              url.password == nil, !token.isEmpty else { throw ViewingFailure.unavailable }
        url.scheme = url.scheme == "https" ? "wss" : "ws"
        url.query = nil
        url.fragment = nil
        guard let target = url.url else { throw ViewingFailure.unavailable }
        var request = URLRequest(url: target)
        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        return request
    }

    static func start(itemID: String, stream: PlayableStream, position: Double,
                      microphone: Bool, question: String?) throws -> String {
        guard stream.canAsk, position >= 0,
              let ticks = Int64(exactly: (position * 10_000_000).rounded(.down)) else {
            throw ViewingFailure.unavailable
        }
        let text = question?.trimmingCharacters(in: .whitespacesAndNewlines)
        guard microphone || text?.isEmpty == false, (text?.utf16.count ?? 0) <= 500 else {
            throw ViewingFailure.invalidQuestion
        }
        let start = Start(itemId: itemID, mediaSourceId: stream.mediaSourceId, positionTicks: ticks,
                          subtitleStreamId: stream.subtitleStreamId, microphone: microphone, question: text)
        return String(decoding: try JSONEncoder().encode(start), as: UTF8.self)
    }

    public func begin() async throws {
        socket.resume()
        try await socket.send(.string(opening))
        guard try await receive() == .ready else { throw ViewingFailure.unavailable }
    }

    public func ask(_ text: String) async throws {
        guard !text.isEmpty, text.utf16.count <= 500 else { throw ViewingFailure.invalidQuestion }
        try await socket.send(.string(text))
    }

    public func send(_ pcm: Data) async throws {
        guard microphone, !pcm.isEmpty, pcm.count <= 9600, pcm.count.isMultiple(of: 2)
        else { throw ViewingFailure.unavailable }
        try await socket.send(.data(pcm))
    }

    static func decode(_ message: URLSessionWebSocketTask.Message) throws -> Event {
        switch message {
        case .data(let bytes) where !bytes.isEmpty && bytes.count.isMultiple(of: 2):
            return .audio(bytes)
        case .string("ready"):
            return .ready
        case .string(let value):
            let delta = try JSONDecoder().decode(Caption.self, from: Data(value.utf8))
            guard ["user", "assistant"].contains(delta.speaker) else { throw ViewingFailure.unavailable }
            return .caption(delta.text, user: delta.speaker == "user")
        default:
            throw ViewingFailure.unavailable
        }
    }

    public func receive() async throws -> Event {
        try Self.decode(await socket.receive())
    }

    public func stop() {
        socket.cancel(with: .normalClosure, reason: nil)
        network.invalidateAndCancel()
    }
}
