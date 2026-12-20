import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import MediaServerAPI

/// The panel keeps just one exchange. A new pause starts with no conversation.
public struct ViewingExchange: Sendable {
    public let question: String
    public let answer: String
    public let sources: [String]
}

public enum ViewingFailure: Error {
    case invalidQuestion, unavailable, insufficientContext, rateLimited
}

public struct ViewingAssistant: Sendable {
    let api: Client
    var liveRequest: (@MainActor @Sendable () throws -> URLRequest)?

    public func ask(
        _ text: String, itemID: String, stream: PlayableStream, position: Double,
        previous: ViewingExchange? = nil
    ) async throws -> ViewingExchange {
        let question = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard stream.canAsk else { throw ViewingFailure.unavailable }
        guard !question.isEmpty, question.utf16.count <= 500,
              position >= 0, let ticks = Int64(exactly: (position * 10_000_000).rounded(.down))
        else { throw ViewingFailure.invalidQuestion }

        let response = try await api.askAboutPlayback(body: .json(.init(
            itemId: itemID, mediaSourceId: stream.mediaSourceId, positionTicks: ticks,
            question: question, subtitleStreamId: stream.subtitleStreamId,
            previousQuestion: previous?.question, previousAnswer: previous?.answer)))
        switch response {
        case .ok(let reply):
            let result = try reply.body.json
            return ViewingExchange(question: question, answer: result.answer, sources: result.sources)
        case .unprocessableContent: throw ViewingFailure.insufficientContext
        case .badRequest: throw ViewingFailure.invalidQuestion
        case .tooManyRequests: throw ViewingFailure.rateLimited
        default: throw ViewingFailure.unavailable
        }
    }
}
