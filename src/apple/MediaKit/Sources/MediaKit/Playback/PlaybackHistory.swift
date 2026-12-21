/// One viewing owns one session, even when the next episode opens before this one closes.
@MainActor
public final class PlaybackHistory {
    private enum Event: Sendable {
        case progress(Double)
        case stop(Double, @MainActor () async -> Void)
    }

    private let events: AsyncStream<Event>.Continuation

    public init(playback: PlaybackService, itemID: String, sourceID: String, startAt: Double) {
        // Only the latest unsent position matters. Stop replaces it and waits for any
        // in-flight write so late progress cannot restore a cleared resume position.
        let (stream, continuation) = AsyncStream<Event>.makeStream(bufferingPolicy: .bufferingNewest(1))
        events = continuation
        Task {
            let session = try? await playback.start(
                itemId: itemID, mediaSourceId: sourceID, positionSeconds: startAt)
            for await event in stream {
                switch event {
                case .progress(let seconds):
                    if let session {
                        await playback.report(itemId: itemID, playSessionId: session, positionSeconds: seconds)
                    }
                case .stop(let seconds, let afterStop):
                    if let session {
                        await playback.stop(itemId: itemID, playSessionId: session, positionSeconds: seconds)
                    }
                    await afterStop()
                    return
                }
            }
        }
    }

    deinit { events.finish() }

    public func report(_ seconds: Double) {
        guard seconds.isFinite, seconds >= 0 else { return }
        events.yield(.progress(seconds))
    }

    public func finish(_ seconds: Double, afterStop: @escaping @MainActor () async -> Void) {
        events.yield(.stop(seconds.isFinite ? max(0, seconds) : 0, afterStop))
        events.finish()
    }
}
