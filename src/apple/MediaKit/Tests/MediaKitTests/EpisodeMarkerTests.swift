import Testing
@testable import MediaKit

@Suite("Manual episode actions")
struct EpisodeMarkerTests {
    private let marks = EpisodeMarkers(intro: 5.25..<46.75, outro: 1301.125..<1380)

    @Test("The current position alone decides visibility, including after a backward seek")
    func boundaries() {
        #expect(marks.action(at: 5.249, hasNext: true) == nil)
        #expect(marks.action(at: 5.25, hasNext: false) == .skipIntro(to: 46.75))
        #expect(marks.action(at: 46.75, hasNext: true) == nil)
        #expect(marks.action(at: 1301.124, hasNext: true) == nil)
        #expect(marks.action(at: 1301.125, hasNext: true) == .nextEpisode)
        #expect(marks.action(at: 1380, hasNext: true) == nil)
        #expect(marks.action(at: 17, hasNext: true) == .skipIntro(to: 46.75))
    }

    @Test("No assumed credits, unavailable successors or invalid positions")
    func missing() {
        #expect(marks.action(at: 1379, hasNext: false) == nil)
        #expect(EpisodeMarkers().action(at: 1379, hasNext: true) == nil)
        for time in [Double.nan, .infinity, -.infinity, -1] {
            #expect(marks.action(at: time, hasNext: true) == nil)
        }
    }
}
