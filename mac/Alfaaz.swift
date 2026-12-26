// Alfaaz for Mac. Copies text from any playing video, offline. Behaves like windows-src/TextCopy.cs.
import AppKit
import AVFoundation
import Carbon.HIToolbox
import ScreenCaptureKit
import SwiftUI

struct Problem: LocalizedError {
    let errorDescription: String?
    init(_ text: String) { errorDescription = text }
}

func python(_ script: String, _ arguments: [String] = []) throws -> Process {
    let resources = Bundle.main.resourceURL!
    let process = Process()
    process.executableURL = resources.appendingPathComponent("python/bin/python3")
    // -B: files written into the app would break its signature.
    process.arguments = ["-B", resources.appendingPathComponent("src/" + script).path] + arguments
    guard FileManager.default.isExecutableFile(atPath: process.executableURL!.path) else { throw Problem("Alfaaz is incomplete. Copy the whole app again.") }
    return process
}

func temporary(_ ending: String) -> URL {
    FileManager.default.temporaryDirectory.appendingPathComponent("alfaaz-" + UUID().uuidString + ending)
}

/// Gives the output of a helper line by line. Used from one thread at a time.
final class Lines {
    private let handle: FileHandle
    private var rest = Data()
    init(_ pipe: Pipe) { handle = pipe.fileHandleForReading }

    func next() -> Data? {
        while true {
            if let end = rest.firstIndex(of: 10) {
                let line = Data(rest[rest.startIndex..<end])
                rest = Data(rest[rest.index(after: end)...])
                return line
            }
            let more = handle.availableData
            if more.isEmpty { return nil }
            rest.append(more)
        }
    }
}

// MARK: - Text in pictures, Roman spelling

/// Asks reader.py, which stays loaded so each read is quick.
final class Reader {
    private let queue = DispatchQueue(label: "alfaaz.reader") // one question at a time, so answers are not mixed up
    private var process: Process?
    private var input = Pipe()
    private var lines = Lines(Pipe())

    func warmUp() { queue.async { try? self.start() } }
    func stop() { process?.terminate() }

    func read(_ picture: URL) async throws -> String { try await ask(picture.path) }
    func roman(_ hindi: String) async throws -> String {
        try await ask("roman " + String(decoding: JSONEncoder().encode(hindi), as: UTF8.self))
    }

    private func ask(_ question: String) async throws -> String {
        try await withCheckedThrowingContinuation { done in
            queue.async { done.resume(with: Result { try self.answer(question) }) }
        }
    }

    private func start() throws {
        if let process, process.isRunning { return }
        let helper = try python("reader.py")
        let output = Pipe()
        input = Pipe()
        lines = Lines(output)
        helper.standardInput = input
        helper.standardOutput = output
        try helper.run()
        process = helper
        _ = try line()
    }

    private func line() throws -> Data {
        let helper = process
        let limit = DispatchWorkItem { helper?.terminate() }
        DispatchQueue.global().asyncAfter(deadline: .now() + 60, execute: limit)
        defer { limit.cancel() }
        guard let line = lines.next() else { throw Problem("The text reader stopped. Try again.") }
        return line
    }

    private func answer(_ question: String) throws -> String {
        try start()
        try input.fileHandleForWriting.write(contentsOf: Data((question + "\n").utf8))
        let answer = try JSONDecoder().decode([String: String].self, from: line())
        if let error = answer["error"] { throw Problem(error) }
        return answer["text"] ?? ""
    }
}

// MARK: - Speech

/// Runs speech.py on one file. The file is only ever read.
final class SpeechJob {
    struct Step: Decodable {
        var shape: [Float]?
        var progress: Double?
        var text: String?
        var error: String?
    }

    private var process: Process?
    private var cancelled = false

    /// The words. Empty if there were none, nil if cancelled.
    @MainActor func run(_ file: URL, step: @escaping @MainActor (Step) -> Void) async throws -> String? {
        if cancelled { return nil }
        let helper = try python("speech.py", [file.path])
        let output = Pipe()
        helper.standardOutput = output
        helper.standardInput = FileHandle.nullDevice
        helper.standardError = FileHandle.nullDevice
        try helper.run()
        process = helper
        let last: Step? = await withCheckedContinuation { done in
            DispatchQueue.global().async {
                let lines = Lines(output)
                var last: Step?
                while let line = lines.next() {
                    guard let now = try? JSONDecoder().decode(Step.self, from: line) else { continue }
                    last = now
                    DispatchQueue.main.async { step(now) }
                }
                done.resume(returning: last)
            }
        }
        if cancelled { return nil }
        if let error = last?.error { throw Problem(error) }
        guard let text = last?.text else { throw Problem("The speech could not be read. Close other heavy apps and try again.") }
        return text
    }

    @MainActor func cancel() {
        cancelled = true
        process?.terminate()
    }
}

/// Records what the Mac plays, not the microphone.
final class Recorder: NSObject, SCStreamOutput, SCStreamDelegate {
    let file = temporary(".wav")
    private(set) var level: Float = 0
    var stopped: ((Error) -> Void)?
    private let queue = DispatchQueue(label: "alfaaz.recorder")
    private var stream: SCStream?
    private var wav: AVAudioFile?
    private var failure: Error?

    func start() async throws {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        guard let display = content.displays.first else { throw Problem("No screen was found.") }
        let settings = SCStreamConfiguration()
        settings.capturesAudio = true
        settings.excludesCurrentProcessAudio = true
        settings.sampleRate = 48000
        settings.channelCount = 1
        settings.width = 2 // the picture is not used
        settings.height = 2
        settings.minimumFrameInterval = CMTime(value: 1, timescale: 1)
        let stream = SCStream(filter: SCContentFilter(display: display, excludingWindows: []), configuration: settings, delegate: self)
        try stream.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue)
        try await stream.startCapture()
        self.stream = stream
    }

    func finish() async throws {
        try? await stream?.stopCapture()
        try queue.sync {
            wav = nil // closing the file completes it
            if let failure { throw failure }
        }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .audio, sample.isValid, failure == nil, let about = sample.formatDescription?.audioStreamBasicDescription,
              let format = AVAudioFormat(standardFormatWithSampleRate: about.mSampleRate, channels: about.mChannelsPerFrame) else { return }
        do {
            try sample.withAudioBufferList { list, _ in
                guard let sound = AVAudioPCMBuffer(pcmFormat: format, bufferListNoCopy: list.unsafePointer), let data = sound.floatChannelData else { return }
                if wav == nil {
                    wav = try AVAudioFile(forWriting: file, settings: [
                        AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: about.mSampleRate, AVNumberOfChannelsKey: Int(about.mChannelsPerFrame),
                        AVLinearPCMBitDepthKey: 16, AVLinearPCMIsFloatKey: false, AVLinearPCMIsBigEndianKey: false])
                }
                try wav?.write(from: sound)
                var peak: Float = 0
                for i in 0..<Int(sound.frameLength) { peak = max(peak, abs(data[0][i])) }
                level = peak
            }
        } catch { failure = error }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) { stopped?(error) }
}

// MARK: - Box on a frozen screen

/// Takes keys without bringing Alfaaz to the front, so a full screen video stays where it is.
final class KeyPanel: NSPanel {
    override var canBecomeKey: Bool { true }
}

final class PickerView: NSView {
    var done: (NSRect?) -> Void = { _ in }
    private var start: NSPoint?
    private var box = NSRect.zero

    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func resetCursorRects() { addCursorRect(bounds, cursor: .crosshair) }

    override func draw(_ dirty: NSRect) {
        let shade = NSBezierPath(rect: bounds)
        shade.windingRule = .evenOdd
        if !box.isEmpty { shade.appendRect(box) }
        NSColor.black.withAlphaComponent(0.45).setFill()
        shade.fill()
        if !box.isEmpty {
            let line = NSBezierPath(rect: box)
            line.lineWidth = 3
            NSColor(red: 0.957, green: 0.725, blue: 0.243, alpha: 1).setStroke()
            line.stroke()
        } else if start == nil {
            let hint = NSAttributedString(string: "Drag a box around the text      Esc to cancel",
                                          attributes: [.font: NSFont.systemFont(ofSize: 16, weight: .semibold), .foregroundColor: NSColor.white])
            let size = hint.size()
            let pill = NSRect(x: (bounds.width - size.width) / 2 - 24, y: 64, width: size.width + 48, height: size.height + 24)
            NSColor(red: 0.055, green: 0.09, blue: 0.098, alpha: 1).setFill()
            NSBezierPath(roundedRect: pill, xRadius: pill.height / 2, yRadius: pill.height / 2).fill()
            hint.draw(at: NSPoint(x: pill.minX + 24, y: pill.minY + 12))
        }
    }

    override func mouseDown(with event: NSEvent) {
        start = convert(event.locationInWindow, from: nil)
        needsDisplay = true
    }
    override func mouseDragged(with event: NSEvent) {
        guard let start else { return }
        let now = convert(event.locationInWindow, from: nil)
        box = NSRect(x: min(start.x, now.x), y: min(start.y, now.y), width: abs(now.x - start.x), height: abs(now.y - start.y)).intersection(bounds)
        needsDisplay = true
    }
    override func mouseUp(with event: NSEvent) {
        if box.width > 8 && box.height > 8 { done(box); return }
        start = nil
        box = .zero
        needsDisplay = true
    }
    override func rightMouseDown(with event: NSEvent) { done(nil) }
    override func keyDown(with event: NSEvent) { if event.keyCode == UInt16(kVK_Escape) { done(nil) } }
}

/// Photographs every screen and lets the user drag a box, so moving video holds still. Nil if cancelled.
@MainActor func pickFromScreen() async throws -> URL? {
    var shots: [(NSScreen, CGImage)] = []
    let top = NSScreen.screens.first?.frame.maxY ?? 0
    for screen in NSScreen.screens {
        let file = temporary(".png"), f = screen.frame
        defer { try? FileManager.default.removeItem(at: file) }
        let camera = Process()
        camera.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        camera.arguments = ["-x", "-R", "\(Int(f.minX)),\(Int(top - f.maxY)),\(Int(f.width)),\(Int(f.height))", file.path]
        try camera.run()
        camera.waitUntilExit()
        guard let data = try? Data(contentsOf: file), let picture = NSBitmapImageRep(data: data)?.cgImage else { throw Problem("The screen could not be photographed.") }
        shots.append((screen, picture))
    }

    var panels: [NSPanel] = []
    let chosen: CGImage? = await withCheckedContinuation { result in
        var finished = false
        for (screen, picture) in shots {
            let panel = KeyPanel(contentRect: screen.frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
            panel.level = .screenSaver
            panel.hidesOnDeactivate = false
            panel.isReleasedWhenClosed = false
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
            let frozen = NSImageView(frame: NSRect(origin: .zero, size: screen.frame.size))
            frozen.image = NSImage(cgImage: picture, size: screen.frame.size)
            frozen.imageScaling = .scaleAxesIndependently
            let view = PickerView(frame: frozen.bounds)
            view.done = { box in
                if finished { return }
                finished = true
                let scale = CGFloat(picture.width) / screen.frame.width
                result.resume(returning: box.flatMap {
                    picture.cropping(to: CGRect(x: $0.minX * scale, y: $0.minY * scale, width: $0.width * scale, height: $0.height * scale))
                })
            }
            frozen.addSubview(view)
            panel.contentView = frozen
            panel.setFrame(screen.frame, display: true)
            panel.orderFrontRegardless()
            panels.append(panel)
        }
        let here = panels.first { $0.frame.contains(NSEvent.mouseLocation) } ?? panels.first
        here?.makeKey()
        here?.makeFirstResponder(here?.contentView?.subviews.first)
        if panels.isEmpty { result.resume(returning: nil) }
    }
    panels.forEach { $0.close() }
    guard let chosen else { return nil }
    let file = temporary(".png")
    try NSBitmapImageRep(cgImage: chosen).representation(using: .png, properties: [:])?.write(to: file)
    return file
}

// MARK: - State

enum Source: String {
    case screen = "Screen", speech = "Speech", file = "Video file"
    var colour: Color {
        switch self {
        case .screen: return Color(red: 0.957, green: 0.725, blue: 0.243)
        case .speech: return Color(red: 1, green: 0.478, blue: 0.42)
        case .file: return Color(red: 0.365, green: 0.725, blue: 0.941)
        }
    }
}

struct Entry: Identifiable {
    let id = UUID()
    let from: Source
    var text: String
    let file: String?
    let time = Date()
    var about: String {
        let words = text.split(whereSeparator: \.isWhitespace).count
        return "\(words) word\(words == 1 ? "" : "s"),  " + time.formatted(date: .omitted, time: .shortened) + (file.map { ",  " + $0 } ?? "")
    }
}

@MainActor final class Alfaaz: ObservableObject {
    enum Phase { case rest, listening, writing }
    static let bars = 52
    static let still: [Float] = (0..<bars).map { (i: Int) -> Float in
        let x = Double(i)
        let swing: Double = sin(x * 0.33) * sin(x * 0.121 + 0.4)
        return Float(0.05 + 0.16 * swing * swing)
    }

    @Published var items: [Entry] = [] // newest first
    @Published var removed: [Entry]? // for Undo
    @Published var status = ""
    @Published var phase = Phase.rest
    @Published var since = Date()
    @Published var hint = "The sound of your video shows up here"
    @Published var wave = Alfaaz.still
    @Published var progress = 0.0
    @Published var source = Source.speech
    @Published var grabHint = "⌃ ⌥ X"
    @Published var speechHint = "⌃ ⌥ S"
    @Published var roman = UserDefaults.standard.string(forKey: "Script") != "Hindi" {
        didSet { if roman != oldValue { scriptChanged() } }
    }

    let reader = Reader()
    weak var window: NSWindow?
    private var picking = false
    private var recorder: Recorder?
    private var starting: Task<Void, Error>?
    private var job: SpeechJob?
    private var timer: Timer?
    private var toast: NSPanel?
    private var spoken: (id: UUID, hindi: String, shown: String)?

    func grab() {
        guard !picking, allowed() else { return }
        picking = true
        Task {
            defer { picking = false }
            // Our own windows must be off the screen before it is photographed.
            toast?.close()
            window?.alphaValue = 0
            defer { window?.alphaValue = 1 }
            do {
                try await Task.sleep(nanoseconds: 200_000_000)
                guard let picture = try await pickFromScreen() else { return }
                window?.alphaValue = 1
                defer { try? FileManager.default.removeItem(at: picture) }
                let text = try await reader.read(picture).trimmingCharacters(in: .whitespacesAndNewlines)
                if text.isEmpty { showToast("No text found", "Pause on a clear frame and draw the box a little bigger.", .screen) }
                else { keep(.screen, text, nil) }
            } catch { warn(error) }
        }
    }

    /// First call starts listening to what the Mac plays, the next one stops and copies the words.
    func listen() {
        if phase == .writing { return }
        if phase == .listening { stopListening(); return }
        guard allowed() else { return }
        let recorder = Recorder()
        self.recorder = recorder
        begin(.listening, .speech)
        wave = Array(repeating: 0, count: Self.bars)
        hint = "Hearing everything this Mac plays"
        recorder.stopped = { _ in DispatchQueue.main.async { [weak self] in if self?.phase == .listening { self?.stopListening() } } }
        let starting = Task { try await recorder.start() }
        self.starting = starting
        Task {
            do { try await starting.value }
            catch where phase == .listening { rest(); warn(error) }
            catch {}
        }
        var quiet = 0
        timer = Timer.scheduledTimer(withTimeInterval: 0.04, repeats: true) { _ in
            MainActor.assumeIsolated {
                self.wave.removeFirst()
                self.wave.append(recorder.level)
                quiet = recorder.level < 0.001 ? quiet + 1 : 0
                let now = quiet > 75 ? "No sound right now. Is the video playing?" : "Hearing everything this Mac plays"
                if self.hint != now { self.hint = now }
            }
        }
        showToast("Listening to the video", "Press ⌃ ⌥ S again to stop and copy the words.", .speech)
    }

    private func stopListening() {
        guard let recorder else { return }
        let starting = self.starting
        write(recorder.file, .speech, nil, ifEmpty: "Start copying speech while the video is playing.") {
            try await starting?.value
            try await recorder.finish()
            return FileManager.default.fileExists(atPath: recorder.file.path)
        }
    }

    func choose() {
        let panel = NSOpenPanel()
        panel.title = "Choose a video"
        if panel.runModal() == .OK, let file = panel.url { writeFile(file) }
    }

    func writeFile(_ file: URL) {
        guard phase == .rest else { return }
        write(file, .file, file.lastPathComponent, ifEmpty: "No words were found in this video.") { true }
    }

    private func write(_ file: URL, _ from: Source, _ name: String?, ifEmpty: String, prepare: @escaping () async throws -> Bool) {
        let job = SpeechJob(), what = name ?? "What was just played"
        self.job = job
        begin(.writing, from)
        hint = "Getting the sound: " + what
        Task {
            defer {
                if from == .speech { try? FileManager.default.removeItem(at: file) } // our own recording, never the user's file
                rest()
            }
            do {
                var text: String? = ""
                if try await prepare() {
                    text = try await job.run(file) { [weak self] step in
                        guard let self, self.job === job else { return }
                        if let shape = step.shape { withAnimation(.easeOut(duration: 0.5)) { self.wave = shape } }
                        if let progress = step.progress { withAnimation { self.progress = progress } }
                        if step.shape != nil || step.progress != nil { self.hint = "\(Int((self.progress * 100).rounded()))% written: " + what }
                    }
                }
                guard let text else { return }
                if text.isEmpty { showToast("No speech heard", ifEmpty, from); return }
                let shown = roman ? try await reader.roman(text) : text
                spoken = (keep(from, shown, name), text, shown)
            } catch { warn(error) }
        }
    }

    func cancel() { job?.cancel() }

    private func begin(_ phase: Phase, _ source: Source) {
        timer?.invalidate()
        self.phase = phase
        self.source = source
        since = Date()
        progress = 0
    }

    private func rest() {
        timer?.invalidate()
        recorder = nil
        starting = nil
        job = nil
        phase = .rest
        progress = 0
        hint = "The sound of your video shows up here"
        withAnimation(.easeOut(duration: 0.5)) { wave = Self.still }
    }

    /// Remembers the choice and rewrites the last speech in it. Older text stays as it is.
    private func scriptChanged() {
        UserDefaults.standard.set(roman ? "Roman" : "Hindi", forKey: "Script")
        guard let last = spoken else { return }
        let roman = self.roman
        Task {
            do {
                let text = roman ? try await reader.roman(last.hindi) : last.hindi
                // Removed, edited by hand, or switched again meanwhile.
                guard roman == self.roman, let i = items.firstIndex(where: { $0.id == last.id }), items[i].text == last.shown, text != last.shown else { return }
                items[i].text = text
                spoken = (last.id, last.hindi, text)
                copy(text)
            } catch { warn(error) }
        }
    }

    // The list

    @discardableResult private func keep(_ from: Source, _ text: String, _ file: String?) -> UUID {
        let entry = Entry(from: from, text: text, file: file)
        items.insert(entry, at: 0)
        removed = nil
        copy(text)
        showToast("Copied", text, from)
        return entry.id
    }

    func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        status = NSPasteboard.general.setString(text, forType: .string) ? "Copied. Paste with ⌘ V" : "Could not copy, try again"
    }

    func copyAll() { copy(items.reversed().map { $0.text.trimmingCharacters(in: .whitespacesAndNewlines) }.joined(separator: "\n\n")) }

    func remove(_ entries: [Entry]) {
        removed = items
        items.removeAll { item in entries.contains { $0.id == item.id } }
        status = entries.count == 1 ? "1 text removed" : "\(entries.count) texts removed"
    }

    func undo() {
        if let removed { items = removed }
        removed = nil
        status = ""
    }

    // Messages

    func show() {
        NSApp.activate(ignoringOtherApps: true)
        window?.deminiaturize(nil)
        window?.makeKeyAndOrderFront(nil)
    }

    private func warn(_ error: Error) {
        let alert = NSAlert()
        alert.messageText = "Alfaaz"
        alert.informativeText = error.localizedDescription
        NSApp.activate(ignoringOtherApps: true)
        alert.runModal()
    }

    /// Both the picture of the screen and the sound of other apps need the Screen Recording permission.
    private func allowed() -> Bool {
        if CGPreflightScreenCaptureAccess() { return true }
        CGRequestScreenCaptureAccess()
        let alert = NSAlert()
        alert.messageText = "Alfaaz needs the Screen Recording permission"
        alert.informativeText = "It is used to read text on the screen and to hear the video. Nothing leaves this Mac.\n\nTurn on Alfaaz in the settings, then quit Alfaaz and open it again."
        alert.addButton(withTitle: "Open Settings")
        alert.addButton(withTitle: "Not now")
        NSApp.activate(ignoringOtherApps: true)
        if alert.runModal() == .alertFirstButtonReturn {
            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture")!)
        }
        return false
    }

    private func showToast(_ title: String, _ body: String, _ from: Source) {
        toast?.close()
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        let view = NSHostingView(rootView: Toast(title: title, text: body, colour: from.colour) { [weak self, weak panel] in panel?.close(); self?.show() })
        panel.contentView = view
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.level = .statusBar
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.setContentSize(view.fittingSize)
        let area = NSScreen.main?.visibleFrame ?? .zero
        panel.setFrameOrigin(NSPoint(x: area.midX - panel.frame.width / 2, y: area.minY + 40))
        panel.orderFrontRegardless()
        toast = panel
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { panel.close() }
    }

    func drop() {
        job?.cancel()
        reader.stop()
        if let recorder { try? FileManager.default.removeItem(at: recorder.file) }
    }
}

// MARK: - Window

struct Glass: NSViewRepresentable {
    func makeNSView(context: Context) -> NSVisualEffectView {
        let view = NSVisualEffectView()
        view.material = .underWindowBackground
        view.blendingMode = .behindWindow
        return view
    }
    func updateNSView(_ view: NSVisualEffectView, context: Context) {}
}

struct Card: ViewModifier {
    @Environment(\.colorScheme) var scheme
    func body(content: Content) -> some View {
        content
            .background(scheme == .dark ? Color(red: 0.114, green: 0.165, blue: 0.18) : .white, in: RoundedRectangle(cornerRadius: 12))
            .overlay(RoundedRectangle(cornerRadius: 12).stroke(.primary.opacity(0.12)))
    }
}

struct Toast: View {
    let title: String, text: String, colour: Color
    let open: () -> Void
    var body: some View {
        HStack(spacing: 14) {
            Capsule().fill(colour).frame(width: 4)
            VStack(alignment: .leading, spacing: 3) {
                Text(title).font(.system(size: 14, weight: .semibold))
                Text(text).font(.system(size: 13)).opacity(0.8).lineLimit(4)
            }
            Spacer(minLength: 0)
        }
        .foregroundStyle(.white)
        .padding(14)
        .frame(width: 400)
        .fixedSize(horizontal: false, vertical: true)
        .background(Color(red: 0.055, green: 0.09, blue: 0.098), in: RoundedRectangle(cornerRadius: 14))
        .overlay(RoundedRectangle(cornerRadius: 14).stroke(.white.opacity(0.14)))
        .onTapGesture(perform: open)
    }
}

struct ActionButton: View {
    let icon: String, title: String, hint: String, colour: Color
    let action: () -> Void
    var body: some View {
        Button(action: action) {
            HStack(spacing: 12) {
                Image(systemName: icon).font(.system(size: 16, weight: .semibold)).foregroundStyle(.black.opacity(0.85))
                    .frame(width: 38, height: 38).background(colour, in: RoundedRectangle(cornerRadius: 10))
                VStack(alignment: .leading, spacing: 2) {
                    Text(title).font(.system(size: 14, weight: .semibold))
                    Text(hint).font(.system(size: 12)).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
            }
            .padding(10)
            .contentShape(Rectangle())
            .modifier(Card())
        }
        .buttonStyle(.plain)
    }
}

struct Stage: View {
    @ObservedObject var app: Alfaaz

    private var state: String {
        switch app.phase {
        case .rest: return "Ready"
        case .listening: return "Listening"
        case .writing: return "Writing"
        }
    }

    private func bar(_ i: Int) -> some View {
        let place: Double = (Double(i) + 0.5) / Double(Alfaaz.bars)
        let lit: Bool = app.phase == .listening || place <= app.progress
        let colour: Color = lit ? app.source.colour : Color.white.opacity(0.2)
        let level: Float = min(1, pow(app.wave[i], 0.7))
        let height: CGFloat = max(3, CGFloat(level) * 84)
        return Capsule().fill(colour).frame(maxWidth: .infinity).frame(height: height)
    }

    var body: some View {
        VStack(spacing: 14) {
            HStack(spacing: 8) {
                Circle().fill(app.phase == .rest ? Color.gray : app.source.colour).frame(width: 8, height: 8)
                Text(state).fontWeight(.semibold)
                Spacer()
                if app.phase != .rest { Text(app.since, style: .timer).monospacedDigit().opacity(0.7) }
            }
            HStack(spacing: 2) {
                ForEach(0..<Alfaaz.bars, id: \.self) { i in bar(i) }
            }
            .frame(height: 84)
            .accessibilityHidden(true)
            Text(app.hint).font(.system(size: 12)).opacity(0.7).lineLimit(1).truncationMode(.middle).frame(maxWidth: .infinity, alignment: .leading)
        }
        .foregroundStyle(.white)
        .padding(16)
        .background(Color(red: 0.055, green: 0.09, blue: 0.098), in: RoundedRectangle(cornerRadius: 16))
    }
}

struct MainView: View {
    @ObservedObject var app: Alfaaz

    var body: some View {
        HStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 10) {
                Text("Alfaaz").font(.system(size: 26, weight: .bold))
                Text("Copy what a video shows or says.").foregroundStyle(.secondary).padding(.bottom, 4)
                Stage(app: app)
                ActionButton(icon: "text.viewfinder", title: "Select text on screen", hint: app.grabHint, colour: Source.screen.colour) { app.grab() }
                if app.phase == .writing {
                    ActionButton(icon: "xmark", title: "Cancel", hint: "Nothing will be copied", colour: app.source.colour) { app.cancel() }
                } else {
                    ActionButton(icon: app.phase == .listening ? "stop.fill" : "speaker.wave.2.fill", title: app.phase == .listening ? "Stop and copy" : "Copy speech",
                                 hint: app.speechHint, colour: Source.speech.colour) { app.listen() }
                }
                ActionButton(icon: "film", title: "Choose video file", hint: "Or drop it on this window", colour: Source.file.colour) { app.choose() }
                    .disabled(app.phase != .rest).opacity(app.phase == .rest ? 1 : 0.4)
                Spacer(minLength: 0)
                Text("Write spoken Hindi in").font(.system(size: 12)).foregroundStyle(.secondary)
                Picker("Write spoken Hindi in", selection: $app.roman) {
                    Text("Roman").tag(true)
                    Text("देवनागरी").tag(false)
                }
                .pickerStyle(.segmented).labelsHidden()
            }
            .padding(EdgeInsets(top: 40, leading: 20, bottom: 20, trailing: 20))
            .frame(width: 350)
            Divider()
            list
        }
        .frame(minWidth: 820, minHeight: 640)
        .background(Glass())
        .ignoresSafeArea()
        .dropDestination(for: URL.self) { files, _ in
            guard app.phase == .rest, let file = files.first, file.isFileURL else { return false }
            app.writeFile(file)
            return true
        }
    }

    var list: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Copied text").font(.system(size: 17, weight: .semibold))
                Text(app.status).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1)
                Spacer()
                if app.removed != nil { Button("Undo") { app.undo() } }
                Button("Copy all") { app.copyAll() }.disabled(app.items.isEmpty)
                Button("Clear") { app.remove(app.items) }.disabled(app.items.isEmpty)
            }
            if app.items.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "text.quote").font(.system(size: 34)).foregroundStyle(.secondary)
                    Text("Nothing copied yet").font(.system(size: 15, weight: .semibold))
                    Text("Play a video, on YouTube or this Mac. Each copy is kept here.").foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView {
                    LazyVStack(spacing: 10) { ForEach($app.items) { $entry in row($entry) } }
                }
            }
        }
        .padding(EdgeInsets(top: 40, leading: 20, bottom: 20, trailing: 20))
    }

    func row(_ entry: Binding<Entry>) -> some View {
        let item = entry.wrappedValue
        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Circle().fill(item.from.colour).frame(width: 8, height: 8)
                Text(item.from.rawValue).font(.system(size: 12, weight: .semibold))
                Text(item.about).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1)
                Spacer()
                Button { app.copy(item.text) } label: { Image(systemName: "doc.on.doc") }.help("Copy").accessibilityLabel("Copy")
                Button { app.remove([item]) } label: { Image(systemName: "trash") }.help("Remove").accessibilityLabel("Remove")
            }
            .buttonStyle(.borderless)
            TextField("Text", text: entry.text, axis: .vertical).textFieldStyle(.plain).font(.system(size: 14)).labelsHidden()
        }
        .padding(14)
        .modifier(Card())
    }
}

// MARK: - App

@MainActor enum Hotkeys {
    private static var actions: [UInt32: @MainActor () -> Void] = [:]

    /// Control + Option + key, in any app. False if another app has it.
    static func add(_ number: UInt32, _ key: Int, _ action: @escaping @MainActor () -> Void) -> Bool {
        if actions.isEmpty {
            var kind = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
            InstallEventHandler(GetApplicationEventTarget(), { _, event, _ in
                var id = EventHotKeyID()
                GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID), nil, MemoryLayout<EventHotKeyID>.size, nil, &id)
                let pressed = id.id
                DispatchQueue.main.async { Hotkeys.actions[pressed]?() }
                return noErr
            }, 1, &kind, nil, nil)
        }
        actions[number] = action
        var made: EventHotKeyRef?
        return RegisterEventHotKey(UInt32(key), UInt32(controlKey | optionKey), EventHotKeyID(signature: 0x414C_465A, id: number), GetApplicationEventTarget(), 0, &made) == noErr
    }
}

@MainActor final class Delegate: NSObject, NSApplicationDelegate {
    let app = Alfaaz()
    var window: NSWindow!
    var tray: NSStatusItem!

    func applicationDidFinishLaunching(_ note: Notification) {
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 980, height: 680), styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView], backing: .buffered, defer: false)
        window.title = "Alfaaz"
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.isReleasedWhenClosed = false // closing only hides it, so the shortcuts keep working
        window.contentView = NSHostingView(rootView: MainView(app: app))
        window.center()
        app.window = window

        if !Hotkeys.add(1, kVK_ANSI_X, { [app] in app.grab() }) { app.grabHint = "⌃ ⌥ X is used by another app" }
        if !Hotkeys.add(2, kVK_ANSI_S, { [app] in app.listen() }) { app.speechHint = "⌃ ⌥ S is used by another app" }

        tray = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        tray.button?.image = NSImage(systemSymbolName: "text.quote", accessibilityDescription: "Alfaaz")
        tray.menu = menu("", [("Select text on screen", #selector(grab), ""), ("Start or stop copying speech", #selector(listen), ""), ("Open", #selector(open), ""), ("Quit Alfaaz", #selector(quit), "")], target: self)

        // Without these menus Command + C, V, Z, W and Q do nothing.
        let bar = NSMenu()
        for part in [menu("Alfaaz", [("Quit Alfaaz", #selector(quit), "q")], target: self),
                     menu("Edit", [("Undo", Selector(("undo:")), "z"), ("Cut", #selector(NSText.cut(_:)), "x"), ("Copy", #selector(NSText.copy(_:)), "c"),
                                   ("Paste", #selector(NSText.paste(_:)), "v"), ("Select All", #selector(NSText.selectAll(_:)), "a")], target: nil),
                     menu("Window", [("Close", #selector(NSWindow.performClose(_:)), "w"), ("Minimize", #selector(NSWindow.performMiniaturize(_:)), "m")], target: nil)] {
            let item = NSMenuItem()
            item.submenu = part
            bar.addItem(item)
        }
        NSApp.mainMenu = bar
        app.reader.warmUp()
        app.show()
    }

    private func menu(_ title: String, _ entries: [(String, Selector, String)], target: AnyObject?) -> NSMenu {
        let menu = NSMenu(title: title)
        for (name, action, key) in entries { menu.addItem(withTitle: name, action: action, keyEquivalent: key).target = target }
        return menu
    }

    @objc func grab() { app.grab() }
    @objc func listen() { app.listen() }
    @objc func open() { app.show() }
    @objc func quit() { NSApp.terminate(nil) }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool { app.show(); return true }
    func applicationWillTerminate(_ note: Notification) { app.drop() }
}

@main enum Main {
    @MainActor static let delegate = Delegate()

    @MainActor static func main() {
        signal(SIGPIPE, SIG_IGN) // a helper that ended must give an error, not end the app
        NSApplication.shared.delegate = delegate
        NSApp.setActivationPolicy(.regular)
        NSApp.run()
    }
}
