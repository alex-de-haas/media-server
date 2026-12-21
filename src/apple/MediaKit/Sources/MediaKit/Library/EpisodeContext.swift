/// The series identifies marker data. The local episode ID owns playback and history.
public struct EpisodeContext: Equatable, Sendable {
    public let seriesID: String
    public let imdbID: String?
    public let season: Int?
    public let episode: Int?
    public let episodeEnd: Int?
    public let itemID: String

    public init(series: TitleDetail, season: TitleSeason?, episode: TitleEpisode) {
        let matches = series.isSeries &&
            (season == nil || episode.seasonID == nil || episode.seasonID == season?.id) &&
            (season?.number == nil || episode.seasonNumber == nil || episode.seasonNumber == season?.number)
        self.init(seriesID: series.id, imdbID: series.imdbID,
                  season: matches ? episode.seasonNumber ?? season?.number : nil, row: episode)
    }

    private init(seriesID: String, imdbID: String?, season: Int?, row: TitleEpisode) {
        self.seriesID = seriesID
        self.imdbID = imdbID
        self.season = season
        episode = row.number
        episodeEnd = row.numberEnd
        itemID = row.id
    }

    /// Home's Next Up can point backwards on a rewatch. Follow the playing file's last
    /// episode instead, checking both identities against the latest local listing.
    func successor(in rows: [TitleEpisode]) -> EpisodeContext? {
        guard let season, season >= 0, let episode, episode > 0 else { return nil }

        func uniqueRow(_ season: Int, _ number: Int) -> TitleEpisode? {
            guard let row = rows.first(where: { $0.seasonNumber == season && $0.number == number }),
                  !row.id.isEmpty, row.isAvailable, let range = row.episodeRange else { return nil }
            let conflicts = rows.filter { other in
                if other.id == row.id { return true }
                guard other.seasonNumber == season else { return false }
                return other.episodeRange?.overlaps(range) ?? true
            }
            return conflicts.count == 1 ? row : nil
        }

        guard let current = uniqueRow(season, episode), current.id == itemID,
              current.numberEnd == episodeEnd else { return nil }
        let last = episodeEnd ?? episode
        let sameSeason = rows.contains { $0.seasonNumber == season && ($0.number ?? 0) > last }
        // A gap is not a season boundary. Specials never lead into the regular seasons.
        guard sameSeason || (season > 0 && rows.allSatisfy({ $0.seasonNumber != nil })),
              let next = uniqueRow(sameSeason ? season : season + 1, sameSeason ? last + 1 : 1)
        else { return nil }
        return EpisodeContext(seriesID: seriesID, imdbID: imdbID, season: next.seasonNumber, row: next)
    }
}

private extension TitleEpisode {
    var episodeRange: ClosedRange<Int>? {
        guard let number, number > 0, (numberEnd ?? number) >= number else { return nil }
        return number...(numberEnd ?? number)
    }
}
