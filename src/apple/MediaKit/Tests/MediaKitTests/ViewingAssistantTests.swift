import Foundation
import HTTPTypes
import MediaServerAPI
import OpenAPIRuntime
import Testing

@testable import MediaKit

@Suite("Viewing assistant")
struct ViewingAssistantTests {
    private let server = URL(string: "https://media.example")!

    private func stream(enabled: Bool) throws -> PlayableStream {
        let capability = enabled ? #","canAsk":true"# : ""
        let json = """
            {"itemId":"episode","sources":[{"mediaSourceId":"version","decision":"Remux",
            "url":"/play?token=private","subtitleStreamId":"track"}]\(capability)}
            """
        let dto = try JSONDecoder().decode(Components.Schemas.NativePlaybackResolutionResponse.self,
                                           from: Data(json.utf8))
        guard case .play(let value) = PlaybackPlan.all(dto, server: server).first else {
            throw ViewingFailure.unavailable
        }
        return value
    }

    @Test("Live uses the paired server bearer and a single pause, with the microphone off for dictation")
    @MainActor func liveConnection() throws {
        let request = try ViewingVoice.request(server: server, token: "private")
        #expect(request.url?.absoluteString == "wss://media.example/native/v1/playback/live")
        #expect(request.value(forHTTPHeaderField: "Authorization") == "Bearer private")
        let edition = try stream(enabled: true)
        let opening = try ViewingVoice.start(itemID: "episode", stream: edition, position: 15.25,
                                             microphone: false, question: " Кто? ")
        #expect(!opening.contains("private"))
        let data = try #require(JSONSerialization.jsonObject(with: Data(opening.utf8)) as? [String: Any])
        #expect(data["mediaSourceId"] as? String == "version")
        #expect(data["positionTicks"] as? Int == 152500000)
        #expect(data["question"] as? String == "Кто?")
        #expect(data["microphone"] as? Bool == false)
        #expect(throws: ViewingFailure.invalidQuestion) {
            _ = try ViewingVoice.start(itemID: "episode", stream: edition, position: 1, microphone: false, question: nil)
        }
        let audio = try ViewingVoice.start(itemID: "episode", stream: edition, position: 1, microphone: true, question: nil)
        #expect(!audio.contains("question"))
    }

    @Test("Live accepts PCM and captions and refuses malformed media")
    @MainActor func liveOutput() throws {
        let data = Data([0, 1, 2, 3])
        #expect(try ViewingVoice.decode(.data(data)) == .audio(data))
        #expect(try ViewingVoice.decode(.string("ready")) == .ready)
        let text = #"{"speaker":"assistant","text":"Привет"}"#
        #expect(try ViewingVoice.decode(.string(text)) == .caption("Привет", user: false))
        #expect(throws: ViewingFailure.unavailable) {
            _ = try ViewingVoice.decode(.data(Data([1])))
        }
    }

    @Test("Missing capability on older servers leaves Ask disabled")
    func oldServer() throws {
        #expect(try !stream(enabled: false).canAsk)
        #expect(try stream(enabled: true).canAsk)
    }

    @Test("Only the selected edition, pause and previous exchange are sent")
    func followUp() async throws {
        let transport = QuestionTransport(status: 200)
        let assistant = ViewingAssistant(api: Client(serverURL: server, transport: transport))
        let previous = ViewingExchange(question: "Кто?", answer: "Анна", sources: ["S01E02"])
        let answer = try await assistant.ask("  Когда? ", itemID: "episode",
            stream: stream(enabled: true), position: 15.25, previous: previous)
        #expect(answer.question == "Когда?")
        #expect(answer.sources == ["S01E03"])
        #expect(answer.answer == "Вчера.")
        let body = try #require(await transport.body)
        #expect(body.itemId == "episode")
        #expect(body.mediaSourceId == "version")
        #expect(body.subtitleStreamId == "track")
        #expect(body.positionTicks == 152_500_000)
        #expect(body.previousQuestion == previous.question)
        #expect(body.previousAnswer == previous.answer)
    }

    @Test("A missing source does not become an invented answer")
    func insufficient() async throws {
        let transport = QuestionTransport(status: 422)
        let assistant = ViewingAssistant(api: Client(serverURL: server, transport: transport))
        let selected = try stream(enabled: true)
        await #expect(throws: ViewingFailure.invalidQuestion) {
            try await assistant.ask("   ", itemID: "episode", stream: selected, position: 0)
        }
        #expect(await transport.body == nil)
        await #expect(throws: ViewingFailure.insufficientContext) {
            try await assistant.ask("Why?", itemID: "episode", stream: selected, position: 1)
        }
    }
}

private actor QuestionTransport: ClientTransport {
    let status: Int
    private(set) var body: Components.Schemas.ViewingQuestion?

    init(status: Int) { self.status = status }

    func send(_ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String) async throws
        -> (HTTPResponse, HTTPBody?) {
        #expect(request.path == "/native/v1/playback/ask")
        #expect(request.method == .post)
        if let body {
            let bytes = try await Data(collecting: body, upTo: 16_384)
            #expect(!String(decoding: bytes, as: UTF8.self).contains("private"))
            self.body = try JSONDecoder().decode(Components.Schemas.ViewingQuestion.self, from: bytes)
        }
        var response = HTTPResponse(status: .init(code: status))
        response.headerFields[.contentType] = "application/json"
        return (response, HTTPBody(#"{"answer":"Вчера.","sources":["S01E03"]}"#))
    }
}
