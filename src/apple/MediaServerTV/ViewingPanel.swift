import AVFoundation
import MediaKit
import SwiftUI
import UIKit

/// The panel belongs to a single pause. Closing it clears both the draft and the last exchange.
struct ViewingPanel: View {
    let assistant: ViewingAssistant
    let itemID: String
    let isEpisode: Bool
    let stream: PlayableStream
    let position: Double
    let restorePause: () -> Void
    let close: (Bool) -> Void

    @State private var voice = ViewingConversation()
    @State private var draft = ""
    @State private var previous: ViewingExchange?
    @State private var pending: String?
    @State private var failure: LocalizedStringKey?

    private var question: String { draft.trimmingCharacters(in: .whitespacesAndNewlines) }

    var body: some View {
        ZStack(alignment: .trailing) {
            LinearGradient(colors: [.clear, .black.opacity(0.65)], startPoint: .leading, endPoint: .trailing)
                .ignoresSafeArea()

            VStack(alignment: .leading, spacing: 26) {
                HStack {
                    Label("Ask", systemImage: "bubble.left.and.text.bubble.right")
                        .font(.title2.bold())
                    Spacer()
                    let seconds = Int(position)
                    Text(verbatim: String(format: "%02d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60))
                        .monospacedDigit().foregroundStyle(.secondary)
                }

                if voice.active {
                    if voice.status == .connecting {
                        ProgressView("Connecting to Live…")
                    } else {
                        if voice.status == .listening {
                            Label("Microphone on · Speak naturally", systemImage: "mic.fill")
                                .foregroundStyle(.green)
                        } else {
                            Label("Live · Dictate another question below", systemImage: "waveform")
                                .foregroundStyle(.mint)
                        }
                        if !voice.prompt.isEmpty {
                            Text(verbatim: voice.prompt).lineLimit(2).font(.caption).foregroundStyle(.secondary)
                        }
                        if !voice.reply.isEmpty {
                            ScrollView {
                                Text(verbatim: voice.reply).frame(maxWidth: .infinity, alignment: .leading)
                            }
                            .frame(maxHeight: 235)
                            .focusable()
                            .defaultScrollAnchor(.bottom)
                        }
                    }
                } else if voice.status == .noInput {
                    Text("No microphone available. Connect AirPods or use Siri Remote dictation below.")
                        .foregroundStyle(.orange)
                } else if voice.status == .disconnected {
                    Text("Live ended. Start again or choose a text answer.").foregroundStyle(.orange)
                } else if pending != nil {
                    ProgressView("Checking the story…")
                } else if let failure {
                    Text(failure).foregroundStyle(.orange)
                } else if let reply = previous {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 14) {
                            Text(verbatim: reply.question).font(.caption).foregroundStyle(.secondary)
                            Text(verbatim: reply.answer)
                            Label {
                                Text(verbatim: reply.sources.joined(separator: "  ·  "))
                            } icon: {
                                Image(systemName: "bookmark")
                            }
                            .font(.caption).foregroundStyle(.secondary)
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .frame(maxHeight: 290)
                    .focusable()
                } else {
                    Text("Select the field and hold the Siri button to dictate. For hands-free chat, connect a microphone.")
                    Button {
                        draft = isEpisode
                            ? String(localized: "What should I remember from earlier episodes?")
                            : String(localized: "What were they just talking about?")
                    } label: {
                        Text(isEpisode ? LocalizedStringKey("Recap earlier episodes") : LocalizedStringKey("Explain the last lines"))
                    }
                }

                if voice.status == .listening || voice.status == .connecting {
                    Button("End conversation") { voice.stop() }
                } else {
                    TextField("Type or dictate a question", text: $draft)
                        .disabled(pending != nil)
                        .onSubmit { askAloud() }
                    if question.utf16.count > 500 {
                        Text("Shorten the question to 500 characters.").font(.caption).foregroundStyle(.orange)
                    }
                    if pending != nil {
                        Button("Cancel") { pending = nil }
                    } else {
                        HStack(spacing: 28) {
                            Button("Ask aloud") { askAloud() }
                                .disabled(question.isEmpty || question.utf16.count > 500)
                            if voice.active {
                                Button("End conversation") { voice.stop() }
                            } else if question.isEmpty {
                                Button("Open microphone") { startVoice(microphone: true) }
                            } else {
                                Button("Text answer") {
                                    voice.stop()
                                    failure = nil
                                    pending = question
                                }
                                .disabled(question.utf16.count > 500)
                            }
                        }
                    }
                }
                if !voice.active {
                    Text("The Live provider may send your question, earlier exchange, title, pause time, subtitles and watched summaries to OpenAI. Open microphone also streams your voice.")
                        .font(.caption).foregroundStyle(.secondary)
                }
                HStack(spacing: 28) {
                    Button("Close") { finish(false) }
                    Button("Resume") { finish(true) }
                }
            }
            .padding(48)
            .frame(width: 940, alignment: .leading)
            .background(.black.opacity(0.87), in: RoundedRectangle(cornerRadius: 36))
            .preferredColorScheme(.dark)
        }
        .onExitCommand { finish(false) }
        .onDisappear { voice.stop() }
        .onChange(of: voice.status) { _, state in
            if state == .disconnected && draft.isEmpty { draft = voice.prompt }
        }
        // This modal has its own UIHostingController. Its SwiftUI scene phase can stay
        // active after Home. Temporary inactivity during dictation should keep Live open.
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)) { _ in
            voice.stop()
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            restorePause()
        }
        .onReceive(NotificationCenter.default.publisher(for: AVAudioSession.routeChangeNotification)) { event in
            let reason = event.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt
            if voice.active && reason == AVAudioSession.RouteChangeReason.oldDeviceUnavailable.rawValue {
                voice.stop(.disconnected)
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: AVAudioSession.interruptionNotification)) { event in
            let kind = event.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt
            if voice.status == .listening && kind == AVAudioSession.InterruptionType.began.rawValue {
                voice.stop(.disconnected)
            }
        }
        .task(id: pending) {
            guard let text = pending else { return }
            do {
                let reply = try await assistant.ask(text, itemID: itemID, stream: stream,
                                                    position: position, previous: previous)
                guard !Task.isCancelled, pending == text else { return }
                previous = reply
                draft = ""
            } catch {
                guard !Task.isCancelled, pending == text else { return }
                switch error {
                case ViewingFailure.insufficientContext:
                    failure = "There is too little information in watched episodes or recent subtitles."
                case ViewingFailure.invalidQuestion:
                    failure = "Enter a question of up to 500 characters."
                case ViewingFailure.rateLimited:
                    failure = "Too many questions. Try again in a minute."
                default:
                    failure = "The assistant is unavailable. Try again later."
                }
            }
            pending = nil
        }
    }

    private func askAloud() {
        guard pending == nil, !question.isEmpty, question.utf16.count <= 500 else { return }
        if voice.status == .dictating {
            voice.followUp(question)
            draft = ""
        } else if !voice.active {
            startVoice(microphone: false)
        }
    }

    private func startVoice(microphone: Bool) {
        let first = microphone ? nil : question
        do {
            let call = try ViewingVoice(assistant: assistant, itemID: itemID, stream: stream,
                                        position: position, microphone: microphone, question: first)
            failure = nil
            previous = nil
            voice.begin(call, microphone: microphone, question: first)
            draft = ""
        } catch { voice.stop(.disconnected) }
    }

    private func finish(_ resume: Bool) {
        pending = nil
        voice.stop()
        close(resume)
    }
}
