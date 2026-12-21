import AVKit
import MediaKit
import SwiftUI
import os

/// `AVPlayerViewController`, not a player of our own.
///
/// Recorded as a decision in the epic and still the right one: the transport bar, the skip gestures, the
/// track picker and the Siri remote's whole vocabulary come free and cannot be reimplemented to the same
/// standard.
///
/// The one thing it cannot do here is choose a track. The container carries a single dub and a single
/// subtitle — that is what made the header small enough to play at all — so AVKit's own picker has
/// nothing to choose between. Ours goes in the transport bar beside it, and switching means asking the
/// server for the same film with a different track and re-seating the player where the viewer was: a
/// second of interruption, against a film that plays.
///
/// A bare `AVPlayerLayer` lived here for one measurement, to find out whether AVKit's scrubbing
/// filmstrip was reading the film. It was not — the re-reading was our own `preferredForwardBufferDuration`
/// — so the alternative is gone rather than left where somebody could switch to a player with no
/// transport bar and no Dolby Vision.
struct PlayerView: UIViewControllerRepresentable {
    let stream: PlayableStream
    let itemID: String
    let isEpisode: Bool
    let assistant: ViewingAssistant
    let startAt: Double
    let diagnostics: PlaybackDiagnostics?

    /// Feed the player ourselves, from a window read ahead of it. See `RemuxLoader`.
    let ownLoader: Bool
    let cacheStorage: PlaybackCacheStorage

    /// What this edition has to offer, for the menu. Known already from the title screen, so choosing
    /// costs no request until something is chosen.
    let audioTracks: [TitleTrack]
    let subtitleTracks: [TitleTrack]

    /// Asks the server for the same film with different tracks. Answers with what to play, or nil when
    /// it could not — in which case the film keeps playing as it was, which is the better failure.
    ///
    /// The last argument turns subtitles off, which is not the same as naming none: absent means the
    /// stored preference decides, and a viewer whose preference names a language would be handed it
    /// straight back.
    let switchTracks: (String?, String?, Bool) async -> PlayableStream?

    let markers: EpisodeMarkers
    let nextNumber: Int?
    let onNext: () -> Void
    let onProgress: (Double) -> Void
    let onPlaybackEnded: () -> Void
    let onFinished: (Double) -> Void

    func makeUIViewController(context: Context) -> AVPlayerViewController {
        // No `preferredForwardBufferDuration`, and its removal is a measurement rather than a tidy-up.
        //
        // It was set to 60 in #211 to make the television hold more than two seconds of buffer. Two runs
        // later the buffer was still two seconds, so it never did that. What it did do — and what no
        // range log before it exists to compare against, since it landed first — is match the one number
        // the server keeps reporting: every one of those forty-to-seventy-megabyte re-reads of the head
        // of the film stops at **sixty-one seconds**, from wherever it started. Sixty seconds asked for,
        // sixty-one seconds fetched, and none of it near the play head.
        //
        // So this asks for nothing and lets the player choose, which is what it was doing before #211
        // and while playback was no worse than it is now.
        let item = context.coordinator.feed(stream, ownLoader: ownLoader, cacheStorage: cacheStorage)
        let player = AVPlayer(playerItem: item)

        // The server already chose the subtitle and the coordinator applies that choice to the item
        // itself. Left on, this would let the player put the *device's* preference back over it
        // whenever the current item changes or its selection is re-evaluated — which is the
        // "Subtitles Off" setting that hid a server-selected track in the first place. Only on the
        // remux path: direct play has no choice of ours to defend, and AVKit's own picker is what
        // works there.
        if stream.decision == .remux {
            player.appliesMediaSelectionCriteriaAutomatically = false
        }

        if startAt > 1 {
            player.seek(to: CMTime(seconds: startAt, preferredTimescale: 600))
        }

        let controller = AVPlayerViewController()
        controller.player = player

        // Loaded before asking for the overlay host, because `contentOverlayView` is nil until it is —
        // and the fallback would then be a view that does not exist either.
        controller.loadViewIfNeeded()

        // Over the player's own chrome, so it survives the transport bar appearing and going. Typed,
        // because `view` is implicitly unwrapped and the coalescing would otherwise stay optional.
        let overlayHost: UIView = controller.contentOverlayView ?? controller.view

        if let diagnostics {
            // The same value the seek above used, so a resumed film is not reported as opening the
            // instant its play head landed where it was sent.
            diagnostics.loader = context.coordinator.loader
            diagnostics.start(observing: item, from: startAt > 1 ? startAt : 0)
            let overlay = UIHostingController(rootView: DiagnosticsOverlay(diagnostics: diagnostics))
            overlay.view.backgroundColor = .clear
            // A child of the player, not a loose view inside it: a hosting controller that never joins
            // the hierarchy misses trait changes and appearance callbacks, and is harder to take down.
            controller.addChild(overlay)
            overlayHost.addSubview(overlay.view)
            overlay.view.frame = overlayHost.bounds
            overlay.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            overlay.didMove(toParent: controller)
            context.coordinator.overlay = overlay
        }

        context.coordinator.observe(player, onProgress: onProgress)
        context.coordinator.observeCompletion(player, onEnded: onPlaybackEnded)
        context.coordinator.guardPlayback(player)
        context.coordinator.present(
            controller, audio: audioTracks, subtitles: subtitleTracks,
            chosen: stream, switching: switchTracks)

        context.coordinator.updateActions(markers, nextNumber: nextNumber, onNext: onNext)
        player.play()
        return controller
    }

    func updateUIViewController(_ controller: AVPlayerViewController, context: Context) {
        context.coordinator.updateActions(markers, nextNumber: nextNumber, onNext: onNext)
    }

    static func dismantleUIViewController(_ controller: AVPlayerViewController, coordinator: Coordinator) {
        coordinator.finish()
    }

    func makeCoordinator() -> Coordinator {
        Coordinator(onFinished: onFinished, diagnostics: diagnostics, itemID: itemID,
                    isEpisode: isEpisode, assistant: assistant)
    }

    /// One row of the track menu, and whether it is the one being heard.
    ///
    /// Built from what the **server said it chose**, not from what was asked for: a stored preference
    /// answers when nothing was picked, so the first menu a viewer opens already has a tick against a
    /// row nobody in this process selected.
    static func menu(
        audio: [TitleTrack],
        subtitles: [TitleTrack],
        chosen: PlayableStream,
        choose: @escaping (String?, String?, Bool) -> Void
    ) -> [UIMenuElement] {
        var sections: [UIMenuElement] = []

        // The transport bar presents these menus as icon buttons. Titles label the menus,
        // but do not give viewers a visible button for opening them.
        if audio.count > 1 {
            sections.append(UIMenu(title: "Audio Tracks", image: UIImage(systemName: "globe"), options: .singleSelection, children: audio.map { track in
                let action = UIAction(title: track.menuTitle(), state: track.id == chosen.audioStreamId ? .on : .off) { _ in
                    choose(track.id, chosen.subtitleStreamId, chosen.subtitleStreamId == nil)
                }
                action.subtitle = track.audioMenuDetails
                return action
            }))
        }

        if !subtitles.isEmpty {
            // "Off" is a row rather than the absence of one: a viewer who turned subtitles on has to be
            // able to turn them off again, and nothing else on this screen does that.
            let off = UIAction(title: "Off", state: chosen.subtitleStreamId == nil ? .on : .off) { _ in
                choose(chosen.audioStreamId, nil, true)
            }

            sections.append(UIMenu(
                title: "Subtitles", image: UIImage(systemName: "captions.bubble"), options: .singleSelection,
                children: [off] + subtitles.map { track in
                    UIAction(title: track.menuTitle(), state: track.id == chosen.subtitleStreamId ? .on : .off) { _ in
                        choose(chosen.audioStreamId, track.id, false)
                    }
                }))
        }

        return sections
    }

    @MainActor
    final class Coordinator {
        private static let log = Logger(subsystem: "com.haas.mediaserver", category: "playback")

        private let onFinished: (Double) -> Void

        /// Set by `observe`, and read only from the main actor. See there.
        private var onProgress: ((Double) -> Void)?

        private let diagnostics: PlaybackDiagnostics?
        private var token: Any?
        private var actionObserver: Any?
        private var markers = EpisodeMarkers()
        private var nextNumber: Int?
        private var onNext: (() -> Void)?
        private var visibleAction: EpisodeMarkers.Action?
        private weak var player: AVPlayer?
        var overlay: UIHostingController<DiagnosticsOverlay>?

        private weak var controller: AVPlayerViewController?
        private weak var panel: UIViewController?
        // tvOS can move a paused item to a nearby keyframe in the background.
        private var assistantPause: CMTime?
        private let itemID: String
        private let isEpisode: Bool
        private let assistant: ViewingAssistant
        private var audio: [TitleTrack] = []
        private var subtitles: [TitleTrack] = []
        private var switching: ((String?, String?, Bool) async -> PlayableStream?)?
        private var chosen: PlayableStream?

        /// The switch in flight, so leaving the film can stop it. Without this a resolve that lands
        /// after the player has gone replaces its item and calls `play()` — audio from a film nobody
        /// is watching any more.
        private var switchTask: Task<Void, Never>?

        /// The loader feeding the current item, when the film is being fed rather than fetched.
        private(set) var loader: RemuxLoader?
        private var ownLoader = true
        private var cacheStorage: PlaybackCacheStorage = .memory
        private let guardian = LoaderGuardian()
        private let completion = PlaybackCompletionObserver()
        private var finished = false

        /// The re-seat in flight, so leaving the film can stop it — the same hazard as a track switch:
        /// a seek that lands after the viewer has gone would start a film nobody is watching.
        private var reseatTask: Task<Void, Never>?
        private var subtitleTask: Task<Void, Never>?
        private var subtitlesEnabled = false

        init(onFinished: @escaping (Double) -> Void, diagnostics: PlaybackDiagnostics?,
             itemID: String, isEpisode: Bool, assistant: ViewingAssistant) {
            self.onFinished = onFinished
            self.diagnostics = diagnostics
            self.itemID = itemID
            self.isEpisode = isEpisode
            self.assistant = assistant
        }

        /// Every ten seconds, which is often enough that a resume lands where the viewer left and rare
        /// enough that a two-hour film is a few hundred requests rather than a few hundred thousand.
        ///
        /// The reporter is held here rather than captured by the observer's block: that block is
        /// `@Sendable`, a plain closure is not, and the two only meet through something the compiler
        /// knows is main-actor bound — which this coordinator is.
        func observe(_ player: AVPlayer, onProgress: @escaping (Double) -> Void) {
            self.player = player
            self.onProgress = onProgress
            token = player.addPeriodicTimeObserver(
                forInterval: CMTime(seconds: 10, preferredTimescale: 1), queue: .main
            ) { [weak self] time in
                let seconds = time.seconds
                guard seconds.isFinite, seconds > 0 else { return }
                // The observer was asked for on the main queue, so this already runs on the main
                // actor; the hop is the one AVFoundation's block signature cannot state.
                MainActor.assumeIsolated {
                    guard let self else { return }
                    self.onProgress?(self.assistantPause?.seconds ?? seconds)
                }
            }
        }

        // Position updates for AVKit actions are independent of ten-second server reports.
        // Observe the player so the same markers follow track changes and loader recovery.
        func updateActions(_ markers: EpisodeMarkers, nextNumber: Int?, onNext: @escaping () -> Void) {
            guard isEpisode, !finished, let player else { return }
            self.markers = markers
            self.nextNumber = nextNumber
            self.onNext = onNext
            if actionObserver == nil, markers.intro != nil || markers.outro != nil {
                actionObserver = player.addPeriodicTimeObserver(
                    forInterval: CMTime(value: 1, timescale: 5), queue: .main
                ) { [weak self] _ in
                    MainActor.assumeIsolated { self?.refreshAction() }
                }
            }
            refreshAction()
        }

        private func currentAction() -> EpisodeMarkers.Action? {
            guard !finished, panel == nil, let player,
                  player.currentItem?.status == .readyToPlay else { return nil }
            return markers.action(at: player.currentTime().seconds, hasNext: nextNumber != nil)
        }

        private func refreshAction() {
            let action = currentAction()
            guard let controller, action != visibleAction else { return }
            visibleAction = action
            guard let action else {
                controller.contextualActions = []
                return
            }
            let title: String
            switch action {
            case .skipIntro: title = String(localized: "Skip Intro")
            case .nextEpisode:
                guard let nextNumber else { return }
                title = String(localized: "Next: Ep. \(nextNumber)")
            }
            let button = UIAction(title: title) { [weak self] _ in
                // Focus may still be on a disappearing button immediately after a seek.
                guard let self, self.currentAction() == action else { return }
                switch action {
                case .skipIntro(let end):
                    self.player?.seek(to: CMTime(seconds: end, preferredTimescale: 1000),
                                      toleranceBefore: .zero, toleranceAfter: .zero)
                case .nextEpisode:
                    self.onNext?()
                }
            }
            if case .skipIntro = action {
                button.accessibilityLabel = String(localized: "Skip the opening credits")
            } else {
                button.accessibilityLabel = String(localized: "Next Episode")
            }
            controller.contextualActions = [button]
        }

        func observeCompletion(_ player: AVPlayer, onEnded: @escaping () -> Void) {
            completion.start(watching: player) { [weak self] in
                guard let self else { return }
                self.finish()
                onEnded()
            }
        }

        /// The item to play — and, on the remux path with the loader on, the loader feeding it.
        ///
        /// Direct play keeps the plain asset. The server never assembled that file, and a loader that
        /// assumes it did has no business in front of it.
        func feed(_ stream: PlayableStream, ownLoader: Bool, cacheStorage: PlaybackCacheStorage) -> AVPlayerItem {
            loader?.stop()
            loader = nil
            self.ownLoader = ownLoader
            self.cacheStorage = cacheStorage

            let item: AVPlayerItem
            if ownLoader, stream.decision == .remux {
                let fed = RemuxLoader(origin: stream.url, cacheStorage: cacheStorage)
                loader = fed
                item = AVPlayerItem(asset: fed.makeAsset())
            } else {
                item = AVPlayerItem(asset: AVURLAsset(url: stream.url))
            }
            subtitlesEnabled = stream.subtitleStreamId != nil
            if stream.decision == .remux {
                selectSubtitles(on: item)
            } else {
                // Direct play is AVKit's to decide, so nothing is scheduled — but a selection still in
                // flight for the item being replaced must not land on a player that has moved on.
                subtitleTask?.cancel()
                subtitleTask = nil
            }
            return item
        }

        private func selectSubtitles(on item: AVPlayerItem) {
            subtitleTask?.cancel()
            let enabled = subtitlesEnabled
            subtitleTask = Task { @MainActor in
                do {
                    try await RemuxSubtitles.apply(to: item, enabled: enabled)
                } catch {
                    // Replaced items and dismissed players must not receive a late selection, and
                    // every track switch and loader recovery cancels one. AVFoundation does not always
                    // report an interrupted load as a `CancellationError` — it has its own — so the
                    // task's own state is what says whether this was expected.
                    guard !Task.isCancelled else { return }
                    Self.log.error("Subtitle selection failed: \(String(describing: error), privacy: .public)")
                }
            }
        }

        /// Watches for a player that has stopped asking with bytes in hand, and re-seats it — which
        /// is what a viewer does with pause and play, done for them.
        func guardPlayback(_ player: AVPlayer) {
            guard let loader else {
                guardian.stop()
                return
            }

            guardian.start(watching: player, fedBy: loader) { [weak self] _ in
                self?.reseat(player)
            }
        }

        /// A new item on the same loader. The window survives, so the new item's first requests are
        /// answered from the cache, and the position is restored exactly.
        private func reseat(_ player: AVPlayer) {
            guard let loader else { return }
            diagnostics?.recovered()

            let at = player.currentTime()
            let item = AVPlayerItem(asset: loader.makeAsset())
            player.replaceCurrentItem(with: item)
            selectSubtitles(on: item)
            guardian.restarted()

            reseatTask?.cancel()
            reseatTask = Task { @MainActor [weak self] in
                await player.seek(to: at, toleranceBefore: .zero, toleranceAfter: .zero)
                guard !Task.isCancelled, let self else { return }
                self.diagnostics?.start(observing: item, from: at.seconds)
                if self.panel == nil { player.play() }
            }
        }

        /// Puts the track menu in the transport bar and remembers what it needs to rebuild it.
        func present(
            _ controller: AVPlayerViewController,
            audio: [TitleTrack],
            subtitles: [TitleTrack],
            chosen: PlayableStream,
            switching: @escaping (String?, String?, Bool) async -> PlayableStream?
        ) {
            self.controller = controller
            self.audio = audio
            self.subtitles = subtitles
            self.chosen = chosen
            self.switching = switching
            refreshMenu()
        }

        private func refreshMenu() {
            guard let controller, let chosen else { return }
            var items: [UIMenuElement] = []
            // Direct play keeps AVKit's own track picker. Ask works with both transports.
            if chosen.decision == .remux {
                items = PlayerView.menu(audio: audio, subtitles: subtitles, chosen: chosen) {
                    [weak self] audioId, subtitleId, off in
                    self?.switch(audio: audioId, subtitle: subtitleId, off: off)
                }
            }
            if chosen.canAsk {
                items.append(UIAction(title: String(localized: "Ask"), image: UIImage(systemName: "bubble.left.and.text.bubble.right")) {
                    [weak self] _ in self?.openAssistant()
                })
            }
            controller.transportBarCustomMenuItems = items
        }

        private func restoreAssistantPause() {
            guard !finished, let player, let time = assistantPause else { return }
            player.pause()
            if player.currentTime() != time {
                player.seek(to: time, toleranceBefore: .zero, toleranceAfter: .zero)
            }
        }

        private func openAssistant() {
            guard !finished, let controller, controller.presentedViewController == nil,
                  let player, let chosen, chosen.canAsk else { return }
            let rate = player.rate
            player.pause()
            let time = player.currentTime()
            guard time.isNumeric, time >= .zero else {
                if rate != 0 { player.rate = rate }
                return
            }
            assistantPause = time
            let view = ViewingPanel(assistant: assistant, itemID: itemID, isEpisode: isEpisode,
                                    stream: chosen, position: time.seconds,
                                    restorePause: { [weak self] in self?.restoreAssistantPause() }) { [weak self] resume in
                guard let self, let panel = self.panel, !panel.isBeingDismissed else { return }
                panel.dismiss(animated: true) { [weak self] in
                    guard let self, !self.finished else { return }
                    self.restoreAssistantPause()
                    self.assistantPause = nil
                    self.panel = nil
                    self.refreshAction()
                    if resume && UIApplication.shared.applicationState == .active { self.player?.play() }
                }
            }
            let host = UIHostingController(rootView: view)
            host.modalPresentationStyle = .overFullScreen
            host.modalTransitionStyle = .crossDissolve
            host.view.backgroundColor = .clear
            panel = host
            refreshAction()
            controller.present(host, animated: true)
        }

        /// Swapping a track means a different container, so it means a different URL and a new item.
        ///
        /// The position is taken before asking and restored exactly afterwards: a viewer who changes a
        /// dub expects the film to carry on where it was, and landing a second earlier repeats a line
        /// of dialogue they just heard. Everything else — the menu, the diagnostics — follows the item.
        ///
        /// A refusal leaves the film playing as it was. That is the better failure: the alternative is
        /// stopping a working film because a menu did not get its way.
        private func `switch`(audio audioId: String?, subtitle subtitleId: String?, off: Bool) {
            guard let player, let switching else { return }
            let at = player.currentTime()

            switchTask?.cancel()
            switchTask = Task { @MainActor [weak self] in
                let replacement = await switching(audioId, subtitleId, off)

                // Checked after every suspension. The viewer may have left in the meantime, and a film
                // that resumes into a player nobody can see is heard rather than watched.
                guard !Task.isCancelled, let self, self.panel == nil, let replacement else { return }

                let item = self.feed(replacement, ownLoader: self.ownLoader, cacheStorage: self.cacheStorage)
                player.replaceCurrentItem(with: item)
                await player.seek(to: at, toleranceBefore: .zero, toleranceAfter: .zero)
                guard !Task.isCancelled else { return }

                self.diagnostics?.loader = self.loader
                self.diagnostics?.start(observing: item)
                self.guardPlayback(player)
                if self.panel == nil { player.play() }

                self.chosen = replacement
                self.refreshMenu()
            }
        }

        /// The position is read from the player rather than passed in: whichever controller was showing,
        /// this is the one thing that knows where the viewer actually got to.
        func finish() {
            // Natural completion also dismisses the cover, which calls dismantle afterwards.
            guard !finished else { return }
            finished = true
            if let actionObserver { player?.removeTimeObserver(actionObserver) }
            actionObserver = nil
            onNext = nil
            refreshAction()
            panel?.dismiss(animated: false)
            panel = nil
            completion.stop()
            onProgress = nil
            guardian.stop()
            loader?.stop()
            loader = nil
            reseatTask?.cancel()
            reseatTask = nil
            switchTask?.cancel()
            switchTask = nil
            subtitleTask?.cancel()
            subtitleTask = nil

            let position = assistantPause?.seconds ?? player?.currentTime().seconds ?? 0
            player?.pause()

            if let token, let player {
                player.removeTimeObserver(token)
            }

            token = nil
            diagnostics?.stop()
            overlay?.willMove(toParent: nil)
            overlay?.view.removeFromSuperview()
            overlay?.removeFromParent()
            overlay = nil
            onFinished(position.isFinite ? position : 0)
        }
    }
}
