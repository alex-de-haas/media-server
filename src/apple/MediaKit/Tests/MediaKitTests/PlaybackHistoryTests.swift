import Foundation
import HTTPTypes
import MediaServerAPI
import OpenAPIRuntime
import Testing
@testable import MediaKit

@Suite("Playback history across episode transitions")
@MainActor
struct PlaybackHistoryTests {
    @Test("An earlier episode may finish opening or reporting after its successor", arguments: ["start", "progress"])
    func overlappingViewings(blocked: String) async throws {
        let transport = HistoryTransport(blocked: blocked)
        let url = URL(string: "https://media.example")!
        let paired = PairedServer(server: url, serverName: "Test", appId: "test", coreOrigin: url,
                                  coreToken: "", identity: AppIdentity(accessToken: "test", expiresAt: .distantFuture))
        let playback = PlaybackService(session: ServerSession(
            paired: paired, store: InMemoryCredentialStore(), transport: transport))
        var completions: [String] = []
        let first = PlaybackHistory(playback: playback, itemID: "one", sourceID: "a", startAt: 1)
        first.report(10)
        for _ in 0..<200 where await !transport.waiting { try await Task.sleep(for: .milliseconds(10)) }
        try #require(await transport.waiting)

        first.report(20)
        first.finish(30) { completions.append("one") }
        first.finish(40) { Issue.record("Duplicate completion") }
        first.report(50)

        let second = PlaybackHistory(playback: playback, itemID: "two", sourceID: "b", startAt: 0)
        second.finish(7) { completions.append("two") }
        for _ in 0..<200 where completions.isEmpty { try await Task.sleep(for: .milliseconds(10)) }
        #expect(completions == ["two"])
        await transport.release()
        for _ in 0..<200 where completions.count < 2 { try await Task.sleep(for: .milliseconds(10)) }
        #expect(completions == ["two", "one"])
        #expect(await transport.starts == ["one:a:10000000", "two:b:0"])
        var reports = ["stop:two:session-two:70000000"]
        if blocked == "progress" { reports.append("progress:one:session-one:100000000") }
        reports.append("stop:one:session-one:300000000")
        #expect(await transport.reports == reports)
    }
}

private actor HistoryTransport: ClientTransport {
    private let blocked: String
    private var gate: CheckedContinuation<Void, Never>?
    private(set) var starts: [String] = []
    private(set) var reports: [String] = []
    var waiting: Bool { gate != nil }

    init(blocked: String) { self.blocked = blocked }

    func release() {
        gate?.resume()
        gate = nil
    }

    func send(_ request: HTTPRequest, body: HTTPBody?, baseURL: URL, operationID: String) async throws
        -> (HTTPResponse, HTTPBody?) {
        let action = try #require(request.path?.split(separator: "/").last.map(String.init))
        let bytes = try await Data(collecting: #require(body), upTo: 16_384)
        if action == "start" {
            let start = try JSONDecoder().decode(Components.Schemas.NativeSessionStart.self, from: bytes)
            starts.append("\(start.itemId):\(start.mediaSourceId ?? ""):\(start.positionTicks ?? -1)")
            if blocked == action, start.itemId == "one" { await withCheckedContinuation { gate = $0 } }
            var response = HTTPResponse(status: .ok)
            response.headerFields[.contentType] = "application/json"
            return (response, HTTPBody(#"{"playSessionId":"session-\#(start.itemId)"}"#))
        }
        let report = try JSONDecoder().decode(Components.Schemas.NativeSessionReport.self, from: bytes)
        if blocked == action, report.itemId == "one" { await withCheckedContinuation { gate = $0 } }
        reports.append("\(action):\(report.itemId):\(report.playSessionId ?? ""):\(report.positionTicks)")
        return (HTTPResponse(status: .noContent), nil)
    }
}
