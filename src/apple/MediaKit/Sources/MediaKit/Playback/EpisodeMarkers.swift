/// Times in seconds on the timeline of the selected file. Endpoints are exclusive.
public struct EpisodeMarkers: Equatable, Sendable {
    public enum Action: Equatable, Sendable {
        case skipIntro(to: Double)
        case nextEpisode
    }

    public let intro: Range<Double>?
    public let outro: Range<Double>?

    public init(intro: Range<Double>? = nil, outro: Range<Double>? = nil) {
        self.intro = intro
        self.outro = outro
    }

    public func action(at position: Double, hasNext: Bool) -> Action? {
        guard position.isFinite, position >= 0 else { return nil }
        if let intro, intro.contains(position) { return .skipIntro(to: intro.upperBound) }
        if hasNext, outro?.contains(position) == true { return .nextEpisode }
        return nil
    }
}

extension EpisodeContext {
    public func markers(duration: Double, database: IntroDB = .shared) async -> EpisodeMarkers {
        // A combined file has its own timeline. Timings for either half cannot identify it.
        guard let imdbID, let season, season > 0, let episode,
              episodeEnd == nil || episodeEnd == episode else { return .init() }
        return await database.markers(imdbID: imdbID, season: season, episode: episode, duration: duration)
    }
}
