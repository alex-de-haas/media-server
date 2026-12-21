import AVFoundation
import MediaKit
import Observation

/// Owns the audio session only while the movie is paused and the panel is visible.
@MainActor
@Observable
final class ViewingConversation {
    enum Status { case idle, connecting, listening, dictating, noInput, disconnected }
    private(set) var status = Status.idle
    private(set) var prompt = ""
    private(set) var reply = ""
    var active: Bool { status == .connecting || status == .listening || status == .dictating }

    @ObservationIgnored private var current: ViewingVoice?
    @ObservationIgnored private var receiveTask: Task<Void, Never>?
    @ObservationIgnored private var sendTask: Task<Void, Never>?
    @ObservationIgnored private var audio: ConversationAudio?
    @ObservationIgnored private var connectionTimeout: Task<Void, Never>?
    @ObservationIgnored private var lastSpeakerWasUser = true

    func begin(_ call: ViewingVoice, microphone: Bool, question: String?) {
        stop()
        status = .connecting
        current = call
        prompt = question ?? ""
        reply = ""
        lastSpeakerWasUser = true
        receiveTask = Task {
            guard current === call, !Task.isCancelled else { return }
            if microphone {
                let allowed = await AVAudioApplication.requestRecordPermission()
                guard current === call else { return }
                guard allowed else { stop(.noInput); return }
            }
            do {
                let device = ConversationAudio()
                audio = device
                try device.prepare(microphone: microphone)
                connectionTimeout = Task {
                    do { try await Task.sleep(for: .seconds(30)) } catch { return }
                    if current === call && status == .connecting { stop(.disconnected) }
                }
                try await call.begin()
                guard current === call else { return }
                connectionTimeout?.cancel()
                try device.start()
                if microphone {
                    let samples = try device.capture()
                    sendTask = Task {
                        do {
                            for await bytes in samples {
                                guard current === call else { return }
                                try await call.send(bytes)
                            }
                        } catch { }
                        if current === call { stop(.noInput) }
                    }
                }
                status = microphone ? .listening : .dictating
                while !Task.isCancelled {
                    let event = try await call.receive()
                    guard current === call else { return }
                    switch event {
                    case .audio(let data):
                        try device.play(data)
                    case .caption(let text, let user):
                        if user {
                            if !lastSpeakerWasUser { prompt = ""; reply = "" }
                            prompt = String((prompt + text).suffix(500))
                        } else {
                            reply = String((reply + text).suffix(1000))
                        }
                        lastSpeakerWasUser = user
                    case .ready: break
                    }
                }
            } catch AudioFailure.input {
                if current === call { stop(.noInput) }
            } catch {
                if current === call { stop(.disconnected) }
            }
        }
    }

    func followUp(_ text: String) {
        guard status == .dictating, let call = current else { return }
        prompt = text
        reply = ""
        lastSpeakerWasUser = true
        Task {
            guard current === call else { return }
            do { try await call.ask(text) }
            catch { if current === call { stop(.disconnected) } }
        }
    }

    func stop(_ result: Status = .idle) {
        connectionTimeout?.cancel()
        connectionTimeout = nil
        current?.stop()
        current = nil
        receiveTask?.cancel()
        receiveTask = nil
        sendTask?.cancel()
        sendTask = nil
        audio?.stop()
        audio = nil
        status = result
    }
}

private enum AudioFailure: Error { case input, output }

@MainActor
private final class ConversationAudio {
    private let session = AVAudioSession.sharedInstance()
    private let engine = AVAudioEngine()
    private let player = AVAudioPlayerNode()
    private let format = AVAudioFormat(standardFormatWithSampleRate: 24_000, channels: 1)!
    private let originalCategory: AVAudioSession.Category
    private let originalMode: AVAudioSession.Mode
    private let originalOptions: AVAudioSession.CategoryOptions
    private var tapping = false
    private var continuation: AsyncStream<Data>.Continuation?

    init() {
        let session = AVAudioSession.sharedInstance()
        originalCategory = session.category
        originalMode = session.mode
        originalOptions = session.categoryOptions
    }

    func prepare(microphone: Bool) throws {
        if microphone {
            do {
                try session.setCategory(.playAndRecord, mode: .voiceChat)
                guard session.isInputAvailable else { throw AudioFailure.input }
                try session.setActive(true)
                try engine.inputNode.setVoiceProcessingEnabled(true)
            } catch { throw AudioFailure.input }
        } else {
            try session.setCategory(.playback, mode: .default)
            try session.setActive(true)
        }
        engine.attach(player)
        engine.connect(player, to: engine.mainMixerNode, format: format)
    }

    func start() throws {
        try engine.start()
        player.play()
    }

    func capture() throws -> AsyncStream<Data> {
        let node = engine.inputNode
        let input = node.outputFormat(forBus: 0)
        guard input.sampleRate > 0, input.channelCount > 0,
              let converter = MicrophoneConverter(input) else { throw AudioFailure.input }
        let (samples, sink) = AsyncStream<Data>.makeStream(bufferingPolicy: .bufferingNewest(8))
        continuation = sink
        node.installTap(onBus: 0, bufferSize: 960, format: input, block: converter.tap(sink))
        tapping = true
        return samples
    }

    func play(_ bytes: Data) throws {
        // System dictation can interrupt playback between two turns.
        if !engine.isRunning {
            try session.setActive(true)
            try engine.start()
        }
        if !player.isPlaying { player.play() }
        let count = AVAudioFrameCount(bytes.count / 2)
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: count),
              let samples = buffer.floatChannelData?[0] else { throw AudioFailure.output }
        buffer.frameLength = count
        bytes.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            for i in 0..<Int(count) {
                let sample = raw.loadUnaligned(fromByteOffset: 2 * i, as: Int16.self)
                samples[i] = Float(Int16(littleEndian: sample)) / 32768
            }
        }
        player.scheduleBuffer(buffer)
    }

    func stop() {
        if tapping { engine.inputNode.removeTap(onBus: 0) }
        continuation?.finish()
        if player.engine != nil { player.stop() }
        engine.stop()
        try? session.setCategory(originalCategory, mode: originalMode, options: originalOptions)
    }
}

/// The audio tap invokes this converter serially off the UI actor. Only copied PCM crosses actors.
private final class MicrophoneConverter: @unchecked Sendable {
    private let converter: AVAudioConverter
    private var next: AVAudioPCMBuffer?

    init?(_ input: AVAudioFormat) {
        guard let target = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 24_000,
                                         channels: 1, interleaved: true),
              let converter = AVAudioConverter(from: input, to: target) else { return nil }
        self.converter = converter
    }

    func tap(_ sink: AsyncStream<Data>.Continuation) -> AVAudioNodeTapBlock {
        { [self] input, _ in
            let capacity = AVAudioFrameCount(ceil(Double(input.frameLength) * 24_000 / input.format.sampleRate)) + 64
            guard let output = AVAudioPCMBuffer(pcmFormat: converter.outputFormat, frameCapacity: capacity)
            else { sink.finish(); return }
            next = input
            let result = converter.convert(to: output, error: nil) { [self] _, status in
                guard let buffer = next else { status.pointee = .noDataNow; return nil }
                next = nil
                status.pointee = .haveData
                return buffer
            }
            next = nil
            guard result != .error, let samples = output.int16ChannelData?[0] else { sink.finish(); return }
            for start in stride(from: 0, to: Int(output.frameLength), by: 2400) {
                let length = min(2400, Int(output.frameLength) - start)
                sink.yield(Data(bytes: samples.advanced(by: start), count: length * 2))
            }
        }
    }
}
