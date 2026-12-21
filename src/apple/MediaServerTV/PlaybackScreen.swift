import MediaKit
import SwiftUI

/// The values used by one player stay together until AVKit tears it down. An old controller
/// can still finish after its successor has started reporting progress.
@MainActor
struct ActivePlayback: Identifiable {
    let id = UUID()
    let detail: TitleDetail
    let episode: EpisodeContext?
    let stream: PlayableStream
    var version: TitleVersion? { detail.versions.first { $0.id == stream.mediaSourceId } }
    let startAt: Double
    let preferences: PlaybackPreferences
    let diagnostics: PlaybackDiagnostics?
    let history: PlaybackHistory

    init(detail: TitleDetail, episode: EpisodeContext?, stream: PlayableStream, from position: Double,
         asked: Date, playback: PlaybackService) {
        self.detail = detail
        self.episode = detail.kind == "Episode" && episode?.itemID == detail.id ? episode : nil
        self.stream = stream
        startAt = position
        preferences = PlaybackPreferencesStore().load()
        diagnostics = preferences.showDiagnostics ? PlaybackDiagnostics() : nil
        diagnostics?.resolved(after: Date().timeIntervalSince(asked))
        history = PlaybackHistory(playback: playback, itemID: detail.id,
                                  sourceID: stream.mediaSourceId, startAt: position)
    }
}

struct PlaybackScreen: View {
    let current: ActivePlayback
    let library: LibraryStore
    let playback: PlaybackService
    let advance: (EpisodeContext) async -> Bool
    let close: () -> Void
    let stopped: @MainActor () async -> Void

    @State private var markers = EpisodeMarkers()
    @State private var next: EpisodeContext?
    @State private var checkedNext = false
    @State private var advancing = false
    @State private var ended = false
    @State private var offerNext = false
    @State private var failed = false

    var body: some View {
        let version = current.version
        PlayerView(
            stream: current.stream, itemID: current.detail.id,
            isEpisode: current.detail.kind == "Episode", assistant: playback.assistant,
            startAt: current.startAt, diagnostics: current.diagnostics,
            ownLoader: current.preferences.usesOwnLoader, cacheStorage: current.preferences.cacheStorage,
            audioTracks: version?.audio ?? [], subtitleTracks: version?.subtitles ?? [],
            switchTracks: switchTracks,
            markers: markers, nextNumber: advancing ? nil : next?.episode, onNext: { advancing = true },
            onProgress: current.history.report,
            onFinished: { position, reachedEnd in
                let completion = reachedEnd ? current.detail.episodeCompletionSeconds : nil
                current.history.finish(completion ?? position, afterStop: stopped)
                if reachedEnd {
                    ended = true
                    finishOrOfferNext()
                }
            }
        )
        .task {
            guard let episode = current.episode, let version else { return }
            markers = await episode.markers(duration: version.durationSeconds)
        }
        .task {
            guard let episode = current.episode else { return }
            let result = try? await library.nextEpisode(after: episode)
            guard !Task.isCancelled else { return }
            next = result
            checkedNext = true
            finishOrOfferNext()
        }
        .task(id: advancing) {
            guard advancing, let next else { return }
            if await advance(next) || Task.isCancelled { return }
            advancing = false
            failed = true
        }
        .overlay {
            if advancing {
                ProgressView().controlSize(.large)
            } else if ended && current.episode != nil && !checkedNext {
                VStack(spacing: 24) {
                    ProgressView().controlSize(.large)
                    Button("Close", action: close)
                }
                .onExitCommand(perform: close)
            }
        }
        .alert("Episode finished", isPresented: $offerNext) {
            Button("Next Episode") { advancing = true }
            Button("Close", role: .cancel, action: close)
        }
        .alert("Could not play the next episode.", isPresented: $failed) {
            Button("Close", role: .cancel) { if ended { close() } }
        }
    }

    // A seek to the end can beat the episode list. Wait for both events in either order.
    private func finishOrOfferNext() {
        guard ended, !advancing, !failed else { return }
        guard current.episode != nil else { close(); return }
        guard checkedNext else { return }
        if next != nil { offerNext = true } else { close() }
    }

    private func switchTracks(_ audio: String?, _ subtitle: String?, _ off: Bool) async -> PlayableStream? {
        let source = current.stream.mediaSourceId
        guard case .play(let replacement) = try? await playback.plan(
            for: current.detail.id, preferring: source, audioStreamId: audio,
            subtitleStreamId: subtitle, subtitlesOff: off),
            replacement.mediaSourceId == source else { return nil }
        return replacement
    }
}
