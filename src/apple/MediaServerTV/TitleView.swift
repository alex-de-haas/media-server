import MediaKit
import SwiftUI

/// One title, with everything a viewer needs before pressing play.
///
/// Versions come first among the details because they are the only choice that changes what is played
/// rather than how — a 4K copy and a 1080p one are different films as far as an evening is concerned.
struct TitleView: View {
    private let originalID: String
    @State private var episode: EpisodeContext?
    private var itemID: String { episode?.itemID ?? originalID }
    let library: LibraryStore
    let loader: ArtworkLoader
    let playback: PlaybackService

    init(title: LibraryTitle, library: LibraryStore, loader: ArtworkLoader, playback: PlaybackService) {
        self.init(itemID: title.id, library: library, loader: loader, playback: playback)
    }

    init(itemID: String, library: LibraryStore, loader: ArtworkLoader, playback: PlaybackService,
         episode: EpisodeContext? = nil) {
        self.originalID = itemID
        _episode = State(initialValue: episode)
        self.library = library
        self.loader = loader
        self.playback = playback
    }

    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.colorScheme) private var systemColorScheme
    // Cast portraits are public provider URLs and must never receive the server credential.
    @State private var portraitLoader = ArtworkLoader(token: { nil })
    @State private var detail: TitleDetail?
    @State private var failure: String?
    @State private var detailRetry = 0
    // Nil keeps automatic playback selection until the viewer chooses a version.
    @State private var chosenVersion: String?
    @State private var automaticVersion: String?
    @State private var selectionFailed = false
    private var selectedVersion: String? { chosenVersion ?? automaticVersion }
    @State private var showsTechnicalDetails = false
    @FocusState private var focusedPlayPosition: Double?

    @State private var plan: PlaybackPlan?
    @State private var playing: ActivePlayback?
    @State private var resolvingFrom: Double?

    var body: some View {
        ScrollView {
            if let detail {
                loaded(detail)
            } else if let failure {
                VStack(spacing: 16) {
                    Text("Could not open this title").font(.title)
                    Text(failure).font(.callout).foregroundStyle(.secondary)
                    Button("Retry") { detailRetry += 1 }
                }
                .padding(80)
            } else {
                ProgressView().padding(120)
            }
        }
        .background(alignment: .top) {
            CinemaBackdrop(url: detail?.backdropURL(on: library.server), loader: loader)
                .frame(height: 850).ignoresSafeArea()
        }
        .background(detail?.backdropPath != nil ? Color.black : CinemaStyle.canvas)
        .environment(\.colorScheme, detail?.backdropPath != nil ? .dark : systemColorScheme)
        .task(id: detailRetry) {
            failure = nil
            do {
                let loaded = try await library.detail(for: itemID)
                guard loaded.id == itemID else { return }
                detail = loaded
            } catch {
                failure = String(describing: error)
            }
        }
        .task(id: scenePhase == .active && playing == nil) {
            guard scenePhase == .active, playing == nil else { return }
            for await connected in library.indexing.connections() {
                guard !Task.isCancelled else { break }
                if connected { await refresh() }
            }
        }
        .task(id: detail) {
            guard let detail, !detail.isSeries, chosenVersion == nil, playing == nil else { return }
            automaticVersion = nil
            selectionFailed = false
            do {
                let answer = try await playback.plan(for: itemID, sourceOrder: detail.versions.map(\.id))
                guard !Task.isCancelled, playing == nil else { return }
                automaticVersion = answer.mediaSourceId
            } catch {
                guard !Task.isCancelled else { return }
                selectionFailed = true
            }
        }
        .fullScreenCover(isPresented: Binding(
            get: { playing != nil }, set: { if !$0 { playing = nil } }
        )) {
            if let current = playing {
                PlaybackScreen(
                    current: current, library: library, playback: playback,
                    advance: { next in await advance(from: current, to: next) },
                    close: { if playing?.id == current.id { playing = nil } },
                    stopped: { if itemID == current.detail.id { await refresh() } }
                )
                // One controller and history session for each episode, even inside the same cover.
                .id(current.id)
                .ignoresSafeArea()
            }
        }
    }

    /// Reads the title again once a viewing has been reported, so the screen says what the server now
    /// knows: a film left halfway offers to resume, one watched to the end is marked so. The screen was
    /// fetched once when it opened and kept saying "Play" about a film the viewer had just left.
    private func refresh() async {
        guard let loaded = try? await library.detail(for: itemID), loaded.id == itemID else { return }
        detail = loaded
    }

    /// Resume where the viewer left, or start over — both, for a film that was started, because a
    /// viewer who wants the beginning again had no way to ask for it. One button otherwise, and a
    /// mark beside it for a film watched to the end: the server resets its resume point to zero,
    /// which would leave it looking exactly like one never started.
    @ViewBuilder
    private func playButtons(_ detail: TitleDetail) -> some View {
        HStack(spacing: 24) {
            if detail.resumeSeconds > 0 {
                playButton("Resume from \(PlaybackPosition.label(detail.resumeSeconds))", detail, from: detail.resumeSeconds)
                playButton("From the beginning", detail, from: 0)
            } else {
                playButton("Play", detail, from: 0)
            }

            if detail.played {
                // Beside the button rather than in it: watched is a fact about the film, and the
                // button says what pressing it does.
                Label("Watched", systemImage: "checkmark.circle.fill")
                    .foregroundStyle(.secondary)
            }
        }
    }

    @ViewBuilder
    private func playButton(_ name: LocalizedStringKey, _ detail: TitleDetail, from position: Double) -> some View {
        let button = Button {
            Task { await play(detail, from: position) }
        } label: {
            if resolvingFrom == position {
                ProgressView()
            } else {
                Label(name, systemImage: "play.fill")
            }
        }
        .disabled(resolvingFrom != nil)
        .focused($focusedPlayPosition, equals: position)

        if position == detail.resumeSeconds {
            button.buttonStyle(.borderedProminent)
        } else {
            button.buttonStyle(.bordered)
        }
    }

    private func play(_ detail: TitleDetail, from position: Double) async {
        resolvingFrom = position
        defer { resolvingFrom = nil }
        let asked = Date()
        do {
            let answer = try await playback.plan(for: itemID, preferring: chosenVersion,
                                                 sourceOrder: detail.versions.map(\.id))
            automaticVersion = answer.mediaSourceId
            plan = answer
            guard case .play(let stream) = answer else { return }
            playing = ActivePlayback(detail: detail, episode: episode, stream: stream,
                                     from: position, asked: asked, playback: playback)
        } catch {
            plan = .refused(.unknown(error.localizedDescription), source: chosenVersion ?? "")
        }
    }

    /// Keep the current episode intact until the server can actually play its successor.
    private func advance(from current: ActivePlayback, to next: EpisodeContext) async -> Bool {
        guard let loaded = try? await library.detail(for: next.itemID),
              loaded.id == next.itemID, loaded.kind == "Episode", !Task.isCancelled else { return false }
        let asked = Date()
        guard let answer = try? await playback.plan(for: next.itemID, sourceOrder: loaded.versions.map(\.id)),
              case .play(let stream) = answer, !Task.isCancelled,
              playing?.id == current.id, scenePhase == .active else { return false }

        // Choosing Next Episode skips the remaining credits, including on short shows
        // with long credits. A failed transition or Back still records the actual time.
        if let duration = current.version?.durationSeconds, duration > 0 {
            current.history.finish(duration) {}
        }
        episode = next
        detail = loaded
        chosenVersion = nil
        automaticVersion = stream.mediaSourceId
        selectionFailed = false
        plan = answer
        playing = ActivePlayback(detail: loaded, episode: next, stream: stream,
                                 from: loaded.resumeSeconds, asked: asked, playback: playback)
        return true
    }

    /// Each refusal is shown as itself. The server answers with a machine-readable reason precisely so a
    /// client need not say "cannot play this", and `packaging_pending` is not even a refusal — it means
    /// the walk has not reached this file yet, which on a spinning disk is minutes.
    @ViewBuilder
    private func refusalNotice(_ refusal: PlaybackRefusal) -> some View {
        HStack(spacing: 16) {
            Image(systemName: refusal.isPending ? "clock" : "exclamationmark.triangle")
            VStack(alignment: .leading, spacing: 4) {
                Text(refusalTitle(refusal)).font(.headline)
                Text(refusalDetail(refusal)).font(.callout).foregroundStyle(.secondary)
            }
        }
        .padding(24)
        .background(.thinMaterial, in: RoundedRectangle(cornerRadius: 12))
    }

    private func refusalTitle(_ refusal: PlaybackRefusal) -> String {
        switch refusal {
        case .packagingPending: "Waiting for indexing"
        case .unsupportedVideoCodec, .packagingUnsupportedVideo: "This picture cannot be played here"
        case .unsupportedAudioCodec, .packagingUnsupportedAudio: "This soundtrack cannot be played here"
        case .unsupportedDynamicRange: "This needs a display this one is not"
        case .noAudioTrack: "This copy has no sound"
        case .requiresConversion: "Create an MKV first"
        case .noFile: "The file is missing"
        case .packagingUnavailable, .unknown: "This cannot be played"
        }
    }

    private func refusalDetail(_ refusal: PlaybackRefusal) -> String {
        switch refusal {
        case .packagingPending:
            "This version is waiting for indexing to finish before it can play. Try again shortly."
        case .unsupportedVideoCodec, .packagingUnsupportedVideo:
            "The video is in a format this device cannot decode and the server cannot repackage."
        case .unsupportedAudioCodec, .packagingUnsupportedAudio:
            "The only soundtrack is in a format that cannot be sent to this device. A copy with AC-3, E-AC-3 or AAC would play."
        case .unsupportedDynamicRange:
            "Forcing SDR in Settings may help."
        case .noAudioTrack:
            "Nothing to hear, so nothing was offered."
        case .requiresConversion:
            "This Blu-ray disc needs to be converted to MKV from its Media tab in the web app."
        case .noFile:
            "The server knows about this title but cannot find the file."
        case .packagingUnavailable:
            "The server cannot repackage this container at the moment."
        case .unknown(let code):
            code
        }
    }

    @ViewBuilder
    private func loaded(_ detail: TitleDetail) -> some View {
        VStack(alignment: .leading, spacing: 32) {
            VStack(alignment: .leading, spacing: 16) {
                Text(detail.title).font(.system(size: 64, weight: .bold))
                    .frame(maxWidth: 1000, alignment: .leading)
                Text(facts(detail)).font(.callout).foregroundStyle(.secondary)
            }
            if !detail.isSeries { playButtons(detail).padding(.vertical, 12) }
            if detail.isSeries {
                SeriesEpisodesView(detail: detail, library: library, loader: loader, playback: playback)
            }

            if let overview = detail.overview, !overview.isEmpty {
                Text(overview).font(.body)
                    .fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: 950, alignment: .leading)
            }
            if case .refused(let refusal, let source) = plan {
                if refusal.isPending, let version = detail.versions.first(where: { $0.id == source }),
                   let status = library.indexing.status(for: version.id, snapshot: version.indexing),
                   status.label != nil || status.state == "ready" {
                    if status.state == "ready" {
                        Text("Indexing finished. Press Play to try this version again.")
                            .font(.callout).foregroundStyle(.secondary)
                    } else {
                        indexingIndicator(version.id, snapshot: version.indexing)
                    }
                } else { refusalNotice(refusal) }
            }

            if !detail.versions.isEmpty {
                VStack(alignment: .leading, spacing: 20) {
                    versions(detail.versions)
                    if selectedVersion == nil {
                        Text(selectionFailed
                             ? "Choose a version, or press Play to retry automatic selection."
                             : "Checking playback version…")
                            .font(.callout).foregroundStyle(.secondary)
                    }
                    if let version = detail.versions.first(where: { $0.id == selectedVersion }) {
                        Button("Audio, subtitles & file details") {
                            showsTechnicalDetails = true
                        }
                        .sheet(isPresented: $showsTechnicalDetails) {
                            tracks(version)
                        }
                    }
                }
                .padding(.top, 20)
            }
            credits(detail)
        }
        .padding(CinemaStyle.inset)
        .frame(maxWidth: .infinity, alignment: .leading)
        .defaultFocus($focusedPlayPosition, detail.resumeSeconds)
    }

    @ViewBuilder
    private func credits(_ detail: TitleDetail) -> some View {
        if !detail.crew.isEmpty {
            creditShelf("Crew") {
                ForEach(detail.crew) { person in
                    creditCard(name: person.name, role: person.job, portrait: person.profileURL)
                }
            }
        }
        if !detail.cast.isEmpty {
            creditShelf("Cast") {
                ForEach(detail.cast) { person in
                    creditCard(name: person.name, role: person.character, portrait: person.profileURL)
                }
            }
        }
    }

    private func creditShelf<Content: View>(_ heading: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(heading).font(.title2)
            ScrollView(.horizontal) {
                HStack(alignment: .top, spacing: 24, content: content).padding(.vertical, 12)
            }
            .scrollClipDisabled()
            .focusSection()
        }
    }

    private func creditCard(name: String, role: String?, portrait: URL?) -> some View {
        TechnicalDetailRow {
            VStack(alignment: .leading, spacing: 12) {
                ServerArtwork(url: portrait, loader: portraitLoader, symbol: "person.fill")
                    .frame(width: 196, height: 245)
                    .clipShape(RoundedRectangle(cornerRadius: 12))
                Text(name).font(.callout.weight(.semibold)).lineLimit(2)
                Text(role ?? " ").font(.caption).foregroundStyle(.secondary)
                    .lineLimit(2, reservesSpace: true)
            }
        }
        .frame(width: 220)
        .accessibilityElement(children: .combine)
    }

    private func facts(_ detail: TitleDetail) -> String {
        var parts: [String] = []
        if let year = detail.year { parts.append(String(year)) }
        if let runtime = detail.runtimeSeconds, runtime > 0 {
            parts.append("\(Int(runtime / 60)) min")
        }
        if let rating = detail.officialRating { parts.append(rating) }
        if let community = detail.communityRating {
            parts.append(String(format: "★ %.1f", community))
        }

        parts.append(contentsOf: detail.genres.prefix(3))
        return parts.joined(separator: " · ")
    }

    @ViewBuilder
    private func indexingIndicator(_ id: String, snapshot: IndexingStatus?) -> some View {
        if let status = library.indexing.status(for: id, snapshot: snapshot), let label = status.label {
            VStack(alignment: .leading, spacing: 6) {
                Text(label).font(.caption)
                if status.state == "indexing", let percent = status.percent {
                    ProgressView(value: Double(max(0, min(99, percent))), total: 100)
                        .frame(maxWidth: 360)
                        .accessibilityLabel(label)
                } else if status.state == "waiting" || status.state == "saving" {
                    ProgressView().controlSize(.small)
                }
                if !library.indexing.connected {
                    Text("Reconnecting…").font(.caption2).foregroundStyle(.secondary)
                }
            }
        }
    }

    @ViewBuilder
    private func versions(_ versions: [TitleVersion]) -> some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("Versions").font(.title2)

            ForEach(versions) { version in
                Button {
                    chosenVersion = version.id
                } label: {
                    HStack(spacing: 20) {
                        Image(systemName: version.id == selectedVersion ? "checkmark.circle.fill" : "circle")
                        VStack(alignment: .leading, spacing: 10) {
                            Text(version.versionName.flatMap { $0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? nil : $0 } ?? "Original")
                            indexingIndicator(version.id, snapshot: version.indexing)
                            Text([version.container.uppercased(), version.video?.codec?.uppercased(), version.video?.resolutionLabel, version.sizeDescription]
                                .compactMap { $0 }.joined(separator: " · "))
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        Spacer(minLength: 32)
                        if let picture = version.video {
                            dynamicRange(picture, alignment: .trailing)
                                .multilineTextAlignment(.trailing)
                        }
                    }
                    .padding(.vertical, 8)
                }
                .buttonStyle(.bordered)
                .accessibilityValue(version.id == selectedVersion ? "Selected for playback" : "")
            }
        }
    }

    @ViewBuilder
    private func tracks(_ version: TitleVersion) -> some View {
        VStack(alignment: .leading, spacing: 24) {
            VStack(alignment: .leading, spacing: 8) {
                Text("Audio, subtitles & file details").font(.title2.bold())
                Text(version.versionName ?? "Original").foregroundStyle(.secondary)
            }
            List {
                Section("File") {
                    TechnicalDetailRow {
                        VStack(alignment: .leading, spacing: 12) {
                            Text("\(version.container.uppercased()) · \(version.sizeDescription)")
                            if let picture = version.video { dynamicRange(picture) }
                        }
                    }
                }
                trackList("Audio", version.audio, details: true)
                trackList("Subtitles", version.subtitles, details: false)
            }
        }
        .padding(48)
        .frame(width: 1280, height: 820)
    }

    /// The picture's dynamic range as capsules — "Dolby Vision 8.1", "HDR10" — with the one note a dual-layer
    /// profile 7 earns on this device. Text marks rather than logos: the Dolby Vision mark is licensed, and a
    /// capsule reads the same.
    @ViewBuilder
    private func dynamicRange(_ picture: TitleTrack, alignment: HorizontalAlignment = .leading) -> some View {
        let badges = picture.dynamicRangeBadges
        if !badges.isEmpty {
            VStack(alignment: alignment, spacing: 8) {
                HStack(spacing: 12) {
                    ForEach(badges, id: \.self) { badge in
                        Text(badge)
                            .font(.caption.weight(.semibold))
                            .padding(.horizontal, 14)
                            .padding(.vertical, 6)
                            .background(.secondary.opacity(0.25), in: Capsule())
                    }
                }

                if let note = picture.dolbyVisionNote {
                    Text(note)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    /// The same names the player's track menu gives these tracks, so a viewer who opens the menu a
    /// moment later reads the row they have already seen rather than a second description of it.
    /// Codec and channel count belong to the audio list alone: a subtitle's codec is a delivery detail
    /// nobody chooses by.
    @ViewBuilder
    private func trackList(_ heading: String, _ tracks: [TitleTrack], details: Bool) -> some View {
        Section(heading) {
            if tracks.isEmpty {
                TechnicalDetailRow { Text("None").foregroundStyle(.secondary) }
            } else {
                ForEach(tracks) { track in
                    TechnicalDetailRow {
                        HStack(spacing: 8) {
                            Text(track.menuTitle())
                            if details, let extra = track.audioMenuDetails {
                                Text(extra).foregroundStyle(.secondary)
                            }
                            // A dub or a subtitle file beside the video is the thing this library holds and
                            // no other client of it can play, so it is worth pointing at.
                            if track.isExternal {
                                indexingIndicator(track.id, snapshot: track.indexing)
                                Image(systemName: "doc.badge.plus")
                                    .foregroundStyle(.secondary)
                                    .help("Beside the file")
                            }
                        }
                        .font(.callout)
                    }
                }
            }
        }
    }
}

/// Information rows need a visible focus target even though selecting them performs no action.
private struct TechnicalDetailRow<Content: View>: View {
    @ViewBuilder var content: () -> Content
    @FocusState private var isFocused: Bool

    var body: some View {
        content()
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(12)
            .background(.primary.opacity(isFocused ? 0.12 : 0), in: RoundedRectangle(cornerRadius: 10))
            .overlay {
                RoundedRectangle(cornerRadius: 10)
                    .strokeBorder(.primary.opacity(isFocused ? 0.6 : 0), lineWidth: 2)
            }
            .focusable()
            .focused($isFocused)
    }
}

private struct SeriesEpisodesView: View {
    let detail: TitleDetail
    let library: LibraryStore
    let loader: ArtworkLoader
    let playback: PlaybackService
    @State private var store: SeriesEpisodeStore
    @State private var selectedSeason: String?
    @State private var retry = 0
    @FocusState private var focusedSeason: String?
    @FocusState private var focusedEpisode: String?

    init(detail: TitleDetail, library: LibraryStore, loader: ArtworkLoader, playback: PlaybackService) {
        self.detail = detail
        self.library = library
        self.loader = loader
        self.playback = playback
        _selectedSeason = State(initialValue: detail.seasons.first?.id)
        _store = State(initialValue: SeriesEpisodeStore { season in
            try await library.episodes(for: detail.id, seasonID: season)
        })
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 28) {
            if detail.seasons.isEmpty {
                Text("No episodes available").foregroundStyle(.secondary)
            } else {
                ScrollView(.horizontal) {
                    HStack(spacing: 24) {
                        ForEach(detail.seasons) { season in
                            Button { selectedSeason = season.id } label: {
                                Text(season.label)
                                    .foregroundStyle(selectedSeason == season.id ? Color.black : Color.white)
                                    .padding(.horizontal, 22).padding(.vertical, 12)
                                    .background(selectedSeason == season.id ? Color.white : Color.clear, in: Capsule())
                            }
                                .buttonStyle(PosterFocusStyle())
                                .focused($focusedSeason, equals: season.id)
                                .accessibilityAddTraits(selectedSeason == season.id ? .isSelected : [])
                        }
                    }
                    .padding(.vertical, 14)
                    .padding(.horizontal, 20)
                }
                .scrollIndicators(.hidden)
                .focusSection()
                .onChange(of: focusedSeason) { _, season in
                    if let season { selectedSeason = season }
                }

                if !store.episodes.isEmpty {
                    ScrollView(.horizontal) {
                        LazyHStack(alignment: .top, spacing: 32) {
                            ForEach(store.episodes) { episode in
                                NavigationLink {
                                    TitleView(itemID: episode.id, library: library, loader: loader, playback: playback,
                                              episode: EpisodeContext(series: detail, season: detail.seasons.first {
                                                  $0.id == store.selectedSeasonID
                                              }, episode: episode))
                                } label: {
                                    episodeCard(episode)
                                }
                                .buttonStyle(PosterFocusStyle())
                                .focused($focusedEpisode, equals: episode.id)
                                .accessibilityLabel("\(episode.numberLabel), \(episode.title)\(episode.played ? ", watched" : "")")
                            }
                        }
                        .padding(20)
                    }
                    .scrollIndicators(.hidden)
                    .focusSection()
                }
                switch store.state {
                case .loading:
                    ProgressView().frame(height: store.episodes.isEmpty ? 260 : 40)
                case .loaded:
                    if store.episodes.isEmpty { Text("No episodes available in this season").foregroundStyle(.secondary) }
                case .missingOrUnsupported:
                    Text("Episodes are unavailable. Reload the series or update your server to support episode browsing.")
                    Button("Retry") { retry += 1 }
                case .failed(let message):
                    Text("Could not load episodes").font(.headline)
                    Text(message).font(.caption).foregroundStyle(.secondary)
                    Button("Retry") { retry += 1 }
                }
            }
        }
        .task(id: "\(selectedSeason ?? "")-\(retry)") {
            if let selectedSeason { await store.select(selectedSeason) }
        }
    }

    private func episodeCard(_ episode: TitleEpisode) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            ServerArtwork(url: episode.artworkURL(on: library.server, fallback: detail.backdropURL(on: library.server)),
                          loader: loader, symbol: "tv", fallbackTitle: episode.title)
                .frame(width: 340, height: 191)
                .overlay(alignment: .topTrailing) {
                    if let format = episode.videoFormatBadge {
                        Text(format).font(.caption2.weight(.semibold))
                            .padding(.horizontal, 8).padding(.vertical, 4)
                            .background(.black.opacity(0.7), in: RoundedRectangle(cornerRadius: 5))
                            .padding(10)
                    }
                }
                .overlay(alignment: .bottomLeading) {
                    if let seconds = episode.durationSeconds {
                        Text(Duration.seconds(seconds).formatted(.units(allowed: [.hours, .minutes], width: .abbreviated)))
                            .font(.caption2.weight(.semibold))
                            .padding(8).background(.black.opacity(0.65), in: RoundedRectangle(cornerRadius: 8))
                            .padding(10)
                    }
                }
                .overlay(alignment: .bottom) {
                    if episode.progress > 0 {
                        ProgressView(value: episode.progress).tint(.white).padding(.horizontal, 10).padding(.bottom, 4)
                    }
                }
                .clipShape(RoundedRectangle(cornerRadius: 14))
            HStack {
                Text(episode.numberLabel.uppercased())
                if episode.played { Image(systemName: "checkmark.circle.fill") }
            }.font(.caption2).foregroundStyle(.secondary)
            Text(episode.title).font(.headline).lineLimit(1)
            if let overview = episode.overview, !overview.isEmpty {
                Text(overview).font(.caption).foregroundStyle(.secondary).lineLimit(2)
            }
            if let date = episode.airDate {
                Text(date, format: Date.FormatStyle(date: .abbreviated, time: .omitted, timeZone: TimeZone(secondsFromGMT: 0)!))
                    .font(.caption2).foregroundStyle(.secondary)
            }
        }
        .frame(width: 340, alignment: .leading)
    }
}
