// Cities: Skylines II launcher for the native arm64 Mac port.
// Built by the cs2-mac-kit setup.sh, which writes KitConfig.swift (where the built game lives).
// Flow: find the game folder (it may be on an external drive) -> verify app -> start game -> follow player.log -> step aside.
import AppKit

// MARK: - Configuration

enum Cfg {
    static let root       = KitConfig.root                       // folder holding the built app and run logs
    static let drive      = KitConfig.root                       // must exist (external drive connected)
    static let driveName  = (KitConfig.root as NSString).lastPathComponent
    static let image      = ""                                   // no disk image in a kit build
    static let mount      = KitConfig.root
    static let app        = KitConfig.root + "/CS2Mac.app"
    static let binary     = app + "/Contents/MacOS/UnityPlayer"
    static let runs       = KitConfig.root + "/runs"
    static let keepRuns   = 8                       // launcher-* run folders kept on the drive
    static let env: [String: String] = [
        "CS2_NO_OVERRIDES": "1",
        "CS2_DRIVER_KEEPSIZE": "1",
        "CS2_DRIVER_KEEPTILED": "1",
        "CS2_DRIVER_NOSHOT": "1",
        "CS2_DRIVER_FPS": "120",
        "CS2_DRIVER_SAVEFIX": "1",   // registers the SaveGamePanel preview target; without it Save throws a NullReferenceException (note 200)
    ]
    static let args = ["-ApplePersistenceIgnoreState", "YES",
                       "-screen-fullscreen", "1",
                       "-screen-width", String(Int((NSScreen.main?.frame.width ?? 1728) * (NSScreen.main?.backingScaleFactor ?? 2))),
                       "-screen-height", String(Int((NSScreen.main?.frame.height ?? 1117) * (NSScreen.main?.backingScaleFactor ?? 2)))]
}

// Loading milestones as the game writes them to player.log. They can arrive in any order (the UI reports
// app.ready before the page's load event); the game counts as ready once all of `readyNeedles` were seen.
let milestones: [(needle: String, label: String, progress: Double)] = [
    ("Initialize engine version",              "Starting the engine…",            0.42),
    ("Initializing Metal device",              "Preparing Metal graphics…",        0.48),
    ("[DRIVER] boot",                          "Loading game systems…",            0.56),
    ("Library_Initialize",                     "Loading interface…",               0.74),
    ("page finished loading",                  "Building the main menu…",          0.88),
    ("app.ready.update payload=[true]",        "Starting the game…",               0.94),
]
let readyNeedles: Set<String> = ["page finished loading", "app.ready.update payload=[true]"]

// MARK: - Shell helper

@discardableResult
func sh(_ path: String, _ args: [String]) -> (code: Int32, out: String) {
    let p = Process(); p.executableURL = URL(fileURLWithPath: path); p.arguments = args
    let pipe = Pipe(); p.standardOutput = pipe; p.standardError = pipe
    do { try p.run() } catch { return (-1, "\(error)") }
    let data = pipe.fileHandleForReading.readDataToEndOfFile(); p.waitUntilExit()
    return (p.terminationStatus, String(decoding: data, as: UTF8.self))
}

// MARK: - Splash window

final class SplashView: NSView {
    let bg = NSImageView(), shade = NSView(), logo = NSImageView()
    let status = NSTextField(labelWithString: "Getting ready…")
    let detail = NSTextField(labelWithString: "")
    let bar = ProgressBar()
    let errorBox = NSStackView()
    let errIcon = NSImageView(), errTitle = NSTextField(labelWithString: ""), errBody = NSTextField(wrappingLabelWithString: "")
    let primary = NSButton(), secondary = NSButton(), close = NSButton(), hide = NSButton()

    // drag the window from anywhere except the buttons
    override func hitTest(_ p: NSPoint) -> NSView? {
        let v = super.hitTest(p)
        return v is NSControl && !(v is NSImageView) && !(v is NSTextField) ? v : (v == nil ? nil : self)
    }
    override func mouseDown(with e: NSEvent) { window?.performDrag(with: e) }

    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true; layer?.cornerRadius = 14; layer?.masksToBounds = true
        layer?.backgroundColor = NSColor.black.cgColor

        bg.image = Bundle.main.image(forResource: "Background")
        bg.imageScaling = .scaleProportionallyUpOrDown; bg.frame = bounds; bg.autoresizingMask = [.width, .height]
        addSubview(bg)

        shade.wantsLayer = true; shade.frame = bounds; shade.autoresizingMask = [.width, .height]
        let g = CAGradientLayer(); g.frame = bounds
        g.colors = [NSColor.black.withAlphaComponent(0.88).cgColor, NSColor.black.withAlphaComponent(0.25).cgColor,
                    NSColor.black.withAlphaComponent(0.05).cgColor]
        g.locations = [0, 0.45, 1]; g.startPoint = CGPoint(x: 0.5, y: 0); g.endPoint = CGPoint(x: 0.5, y: 1)
        shade.layer?.addSublayer(g); addSubview(shade)

        // vertical white game logo, top-left
        logo.image = Bundle.main.image(forResource: "GameLogo")
        logo.imageScaling = .scaleProportionallyUpOrDown
        logo.frame = NSRect(x: 44, y: bounds.height - 40 - 170, width: 100, height: 170)
        logo.shadow = { let s = NSShadow(); s.shadowColor = .black.withAlphaComponent(0.6); s.shadowBlurRadius = 12; return s }()
        addSubview(logo)

        status.font = .systemFont(ofSize: 17, weight: .semibold); status.textColor = .white
        status.frame = NSRect(x: 44, y: 70, width: bounds.width - 88, height: 24); addSubview(status)
        detail.font = .monospacedDigitSystemFont(ofSize: 11.5, weight: .regular)
        detail.textColor = .white.withAlphaComponent(0.6); detail.lineBreakMode = .byTruncatingMiddle
        detail.frame = NSRect(x: 44, y: 24, width: bounds.width - 88, height: 16); addSubview(detail)
        bar.frame = NSRect(x: 44, y: 52, width: bounds.width - 88, height: 6); addSubview(bar)

        close.title = ""; close.bezelStyle = .regularSquare; close.isBordered = false
        close.image = NSImage(systemSymbolName: "xmark.circle.fill", accessibilityDescription: "Close")
        close.contentTintColor = .white.withAlphaComponent(0.7)
        close.symbolConfiguration = .init(pointSize: 18, weight: .regular)
        close.frame = NSRect(x: bounds.width - 40, y: bounds.height - 40, width: 26, height: 26)
        close.target = NSApp; close.action = #selector(NSApplication.terminate(_:)); addSubview(close)
        close.toolTip = "Quit the launcher (a game that is already starting keeps running)"

        hide.title = ""; hide.bezelStyle = .regularSquare; hide.isBordered = false
        hide.image = NSImage(systemSymbolName: "minus.circle.fill", accessibilityDescription: "Hide")
        hide.contentTintColor = .white.withAlphaComponent(0.7)
        hide.symbolConfiguration = .init(pointSize: 18, weight: .regular)
        hide.frame = NSRect(x: bounds.width - 70, y: bounds.height - 40, width: 26, height: 26)
        hide.toolTip = "Hide — the game keeps loading; click the Dock icon to bring this back"
        addSubview(hide)

        // error panel (hidden until needed)
        errIcon.symbolConfiguration = .init(pointSize: 44, weight: .regular)
        errIcon.contentTintColor = NSColor(srgbRed: 1, green: 0.42, blue: 0.38, alpha: 1)
        errTitle.font = .systemFont(ofSize: 22, weight: .bold); errTitle.textColor = .white
        errBody.font = .systemFont(ofSize: 13.5); errBody.textColor = .white.withAlphaComponent(0.85)
        errBody.preferredMaxLayoutWidth = 520; errBody.alignment = .center
        for b in [primary, secondary] { b.bezelStyle = .rounded; b.controlSize = .large }
        primary.keyEquivalent = "\r"; secondary.keyEquivalent = "\u{1b}"
        let buttons = NSStackView(views: [secondary, primary]); buttons.spacing = 12
        errorBox.orientation = .vertical; errorBox.alignment = .centerX; errorBox.spacing = 12
        errorBox.setViews([errIcon, errTitle, errBody, buttons], in: .center)
        errorBox.setCustomSpacing(22, after: errBody)
        errorBox.wantsLayer = true; errorBox.isHidden = true
        errorBox.translatesAutoresizingMaskIntoConstraints = false
        addSubview(errorBox)
        NSLayoutConstraint.activate([errorBox.centerXAnchor.constraint(equalTo: centerXAnchor),
                                     errorBox.centerYAnchor.constraint(equalTo: centerYAnchor, constant: -10)])
    }
    required init?(coder: NSCoder) { fatalError() }

    func showError(symbol: String, title: String, body: String,
                   primary p: (String, () -> Void), secondary s: (String, () -> Void)?) {
        errIcon.image = NSImage(systemSymbolName: symbol, accessibilityDescription: title)
        errTitle.stringValue = title; errBody.stringValue = body
        primaryAction = p.1; primary.title = p.0; primary.target = self; primary.action = #selector(tapPrimary)
        secondaryAction = s?.1; secondary.title = s?.0 ?? ""; secondary.isHidden = s == nil
        secondary.target = self; secondary.action = #selector(tapSecondary)
        NSAnimationContext.runAnimationGroup { c in
            c.duration = 0.25
            for v in [status, detail, bar, logo] as [NSView] { v.animator().alphaValue = 0 }
            shade.animator().alphaValue = 1
        }
        bg.animator().alphaValue = 0.35
        errorBox.alphaValue = 0; errorBox.isHidden = false; errorBox.animator().alphaValue = 1
        NSSound(named: "Funk")?.play()
    }
    func hideError() {
        errorBox.isHidden = true; bg.alphaValue = 1
        for v in [status, detail, bar, logo] as [NSView] { v.alphaValue = 1 }
    }
    private var primaryAction: (() -> Void)?, secondaryAction: (() -> Void)?
    @objc private func tapPrimary() { primaryAction?() }
    @objc private func tapSecondary() { secondaryAction?() }
}

/// Thin rounded progress bar with a smooth fill and a moving sheen while busy.
final class ProgressBar: NSView {
    private let track = CALayer(), fill = CAGradientLayer(), sheen = CAGradientLayer()
    private(set) var value: Double = 0
    override init(frame: NSRect) {
        super.init(frame: frame); wantsLayer = true
        track.backgroundColor = NSColor.white.withAlphaComponent(0.18).cgColor
        fill.colors = [NSColor(srgbRed: 0.24, green: 0.40, blue: 1, alpha: 1).cgColor,
                       NSColor(srgbRed: 0.10, green: 0.82, blue: 1, alpha: 1).cgColor]
        fill.startPoint = CGPoint(x: 0, y: 0.5); fill.endPoint = CGPoint(x: 1, y: 0.5)
        sheen.colors = [NSColor.white.withAlphaComponent(0).cgColor, NSColor.white.withAlphaComponent(0.55).cgColor,
                        NSColor.white.withAlphaComponent(0).cgColor]
        sheen.startPoint = CGPoint(x: 0, y: 0.5); sheen.endPoint = CGPoint(x: 1, y: 0.5)
        for l in [track, fill] { l.cornerRadius = 3; l.masksToBounds = true; layer?.addSublayer(l) }
        fill.addSublayer(sheen)
    }
    required init?(coder: NSCoder) { fatalError() }
    override func layout() {
        super.layout(); track.frame = bounds; apply(animated: false)
    }
    func set(_ v: Double, animated: Bool = true) { value = max(value, min(1, v)); apply(animated: animated) }
    private func apply(animated: Bool) {
        CATransaction.begin(); CATransaction.setAnimationDuration(animated ? 0.6 : 0)
        CATransaction.setAnimationTimingFunction(CAMediaTimingFunction(name: .easeOut))
        fill.frame = NSRect(x: 0, y: 0, width: bounds.width * value, height: bounds.height)
        CATransaction.commit()
        sheen.frame = NSRect(x: -120, y: 0, width: 120, height: bounds.height)
        if sheen.animation(forKey: "run") == nil {
            let a = CABasicAnimation(keyPath: "position.x"); a.fromValue = -60; a.toValue = bounds.width + 60
            a.duration = 1.6; a.repeatCount = .infinity; sheen.add(a, forKey: "run")
        }
    }
}

// MARK: - Launcher

final class SplashWindow: NSWindow {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { true }
}

final class Launcher: NSObject, NSApplicationDelegate {
    var window: NSWindow!
    var view: SplashView!
    var game: Process?
    var runDir = ""
    var logHandle: FileHandle?, logTail = "", seen = Set<String>()
    var pollTimer: Timer?, creepTimer: Timer?
    var launchedAt = Date(), sawReady = false
    // keeps App Nap from throttling the log timers while the game (fullscreen) covers the splash
    var activity: NSObjectProtocol?
    let work = DispatchQueue(label: "launcher.work")

    func applicationDidFinishLaunching(_ n: Notification) {
        let size = NSSize(width: 880, height: 495)
        window = SplashWindow(contentRect: NSRect(origin: .zero, size: size), styleMask: [.borderless],
                          backing: .buffered, defer: false)
        window.isOpaque = false; window.backgroundColor = .clear; window.hasShadow = true
        window.isMovableByWindowBackground = true; window.level = .normal
        view = SplashView(frame: NSRect(origin: .zero, size: size))
        window.contentView = view; window.center()
        view.hide.target = self; view.hide.action = #selector(hideSplash)
        window.alphaValue = 0; window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        window.animator().alphaValue = 1

        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(volumesChanged),
            name: NSWorkspace.didMountNotification, object: nil)
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(volumesChanged),
            name: NSWorkspace.didUnmountNotification, object: nil)
        start()
    }
    func applicationShouldTerminateAfterLastWindowClosed(_ s: NSApplication) -> Bool { game == nil }

    // MARK: steps

    func step(_ text: String, _ detail: String = "", _ p: Double) {
        DispatchQueue.main.async {
            self.view.status.stringValue = text; self.view.detail.stringValue = detail; self.view.bar.set(p)
        }
    }

    var waitingForDrive = false
    @objc func volumesChanged(_ n: Notification) {
        if waitingForDrive && FileManager.default.fileExists(atPath: Cfg.binary) {
            waitingForDrive = false; view.hideError(); start()
        }
        // drive pulled while the game is loading or running
        if game != nil, !FileManager.default.fileExists(atPath: Cfg.drive) {
            driveLostDuringPlay = true
        }
    }
    var driveLostDuringPlay = false

    func start() {
        if let running = runningGame() {
            step("Cities: Skylines II is already running", "", 1)
            running.activate()
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { NSApp.terminate(nil) }
            return
        }
        if activity == nil {
            activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiatedAllowingIdleSystemSleep, .latencyCritical],
                                                             reason: "Following Cities: Skylines II while it loads")
        }
        step("Looking for the game drive…", Cfg.drive, 0.05)
        work.async { self.prepare() }
    }

    func prepare() {
        let fm = FileManager.default
        guard fm.fileExists(atPath: Cfg.drive) else { return fail(.noDrive) }
        step("Game drive found", "“\(Cfg.driveName)” connected", 0.12)

        if !Cfg.image.isEmpty, !fm.fileExists(atPath: Cfg.binary) {
            step("Mounting game image…", "native71.sparseimage", 0.16)
            // after a drive drop the image can stay attached but unmounted: force-detach it first
            let info = sh("/usr/bin/hdiutil", ["info"]).out
            if let dev = staleDevice(info) {
                step("Cleaning up a stale mount…", dev, 0.18)
                sh("/usr/bin/hdiutil", ["detach", "-force", dev])
            }
            let r = sh("/usr/bin/hdiutil", ["attach", "-nobrowse", "-noautoopen", Cfg.image])
            guard r.code == 0, fm.fileExists(atPath: Cfg.binary) else {
                return fail(.mount(r.out.trimmingCharacters(in: .whitespacesAndNewlines)))
            }
        }
        step("Game image mounted", Cfg.mount, 0.26)

        step("Verifying game files…", "CS2ARM.app", 0.29)
        // AppleDouble files break the code signature on this volume; remove them, then re-sign only if needed
        if sh("/usr/bin/codesign", ["-v", Cfg.app]).code != 0 {
            step("Repairing app signature…", "ad-hoc", 0.31)
            sh("/usr/bin/find", [Cfg.mount, "-name", "._*", "-delete"])
            sh("/usr/bin/codesign", ["-f", "-s", "-", "--deep", Cfg.app])
        }
        step("Starting Cities: Skylines II…", "", 0.36)
        DispatchQueue.main.async { self.launch() }
    }

    func staleDevice(_ info: String) -> String? {
        // hdiutil info: blocks separated by "=====", each with image-path and /dev/diskN lines
        for block in info.components(separatedBy: "================================================") {
            guard block.contains(Cfg.image) else { continue }
            if block.contains(Cfg.mount) { return nil }
            // the first /dev/disk line of the block is the whole image device
            return block.split(separator: "\n").first { $0.hasPrefix("/dev/disk") }
                .map { String($0.split(separator: "\t")[0]).trimmingCharacters(in: .whitespaces) }
        }
        return nil
    }

    @objc func hideSplash() { window.orderOut(nil) }

    // clicking the app again: while loading, show the splash again; once the game runs, bring the game forward
    func applicationShouldHandleReopen(_ s: NSApplication, hasVisibleWindows: Bool) -> Bool {
        if sawReady, let pid = game?.processIdentifier { NSRunningApplication(processIdentifier: pid)?.activate() }
        else { window.makeKeyAndOrderFront(nil) }
        return false
    }

    func launch() {
        let stamp = { let f = DateFormatter(); f.dateFormat = "MMdd-HHmmss"; return f.string(from: Date()) }()
        runDir = Cfg.runs + "/launcher-" + stamp
        try? FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        pruneOldRuns()
        let logPath = runDir + "/player.log"
        FileManager.default.createFile(atPath: logPath, contents: nil)

        let p = Process()
        p.executableURL = URL(fileURLWithPath: Cfg.binary)
        p.arguments = Cfg.args + ["-logFile", logPath]
        var env = ProcessInfo.processInfo.environment
        Cfg.env.forEach { env[$0] = $1 }
        env["CS2_DRIVER_OUT"] = runDir
        p.environment = env
        p.currentDirectoryURL = URL(fileURLWithPath: Cfg.root)
        FileManager.default.createFile(atPath: runDir + "/stderr.log", contents: nil)
        if let err = FileHandle(forWritingAtPath: runDir + "/stderr.log") { p.standardOutput = err; p.standardError = err }
        p.standardInput = FileHandle.nullDevice
        p.terminationHandler = { proc in DispatchQueue.main.async { self.gameExited(proc.terminationStatus) } }
        do { try p.run() } catch { return fail(.launch("\(error.localizedDescription)")) }
        game = p; launchedAt = Date()
        step("Starting Cities: Skylines II…", "process \(p.processIdentifier)", 0.38)

        logHandle = FileHandle(forReadingAtPath: logPath)
        pollTimer = Timer.scheduledTimer(withTimeInterval: 0.25, repeats: true) { [weak self] _ in self?.pollLog() }
        // between milestones the bar creeps toward the next one, so it never looks frozen
        creepTimer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            guard let self, !self.sawReady else { return }
            let next = milestones.filter { !self.seen.contains($0.needle) && $0.progress > self.view.bar.value }.map(\.progress).min() ?? 1
            let cur = self.view.bar.value
            self.view.bar.set(cur + (next - 0.02 - cur) * 0.04)
            let secs = Int(Date().timeIntervalSince(self.launchedAt))
            self.view.detail.stringValue = "\(secs) s · log: \(self.runDir.replacingOccurrences(of: Cfg.root + "/", with: ""))"
            // fallback: the game has shown its own window for 3 minutes -> it is up, whatever the log says
            if secs > 180, self.gameHasWindow() { self.ready() }
        }
    }

    func pollLog() {
        guard let h = logHandle else { return }
        let data = h.readDataToEndOfFile()
        guard !data.isEmpty else { return }
        // search the new text plus a short tail of the old one (a needle can straddle two reads)
        let text = logTail + String(decoding: data, as: UTF8.self)
        logTail = String(text.suffix(200))
        var best: (label: String, progress: Double)?
        for m in milestones where !seen.contains(m.needle) && text.contains(m.needle) {
            seen.insert(m.needle)
            if best == nil || m.progress > best!.progress { best = (m.label, m.progress) }
        }
        if let b = best, b.progress >= view.bar.value { view.status.stringValue = b.label; view.bar.set(b.progress) }
        if readyNeedles.isSubset(of: seen) { view.bar.set(1); ready() }
    }

    func gameHasWindow() -> Bool {
        guard let pid = game?.processIdentifier,
              let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[String: Any]] else { return false }
        return list.contains { ($0[kCGWindowOwnerPID as String] as? Int32) == pid && (($0[kCGWindowBounds as String] as? [String: Double])?["Width"] ?? 0) > 400 }
    }

    func ready() {
        guard !sawReady else { return }
        sawReady = true
        if let a = activity { ProcessInfo.processInfo.endActivity(a); activity = nil }
        pollTimer?.invalidate(); creepTimer?.invalidate(); logHandle = nil
        view.status.stringValue = "Enjoy your city"
        // bring the game forward, fade out, and keep watching from the background (no Dock icon)
        if let pid = game?.processIdentifier { NSRunningApplication(processIdentifier: pid)?.activate() }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.8) {
            NSAnimationContext.runAnimationGroup({ $0.duration = 0.5; self.window.animator().alphaValue = 0 }) {
                self.window.orderOut(nil); NSApp.setActivationPolicy(.accessory)
            }
        }
    }

    func gameExited(_ status: Int32) {
        pollTimer?.invalidate(); creepTimer?.invalidate(); game = nil
        if sawReady && !driveLostDuringPlay { NSApp.terminate(nil); return }
        NSApp.setActivationPolicy(.regular)
        window.alphaValue = 1; window.makeKeyAndOrderFront(nil); NSApp.activate(ignoringOtherApps: true)
        fail(driveLostDuringPlay ? .driveLost : .crashed(status))
    }

    func runningGame() -> NSRunningApplication? {
        NSWorkspace.shared.runningApplications.first { $0.executableURL?.path == Cfg.binary }
    }

    func pruneOldRuns() {
        let fm = FileManager.default
        let old = ((try? fm.contentsOfDirectory(atPath: Cfg.runs)) ?? [])
            .filter { $0.hasPrefix("launcher-") }.sorted().dropLast(Cfg.keepRuns)
        old.forEach { try? fm.removeItem(atPath: Cfg.runs + "/" + $0) }
    }

    // MARK: errors

    enum Failure { case noDrive, noImage, mount(String), launch(String), crashed(Int32), driveLost }

    func fail(_ f: Failure) {
        DispatchQueue.main.async {
            let quit: (String, () -> Void) = ("Quit", { NSApp.terminate(nil) })
            let retry: (String, () -> Void) = ("Try Again", { self.view.hideError(); self.start() })
            let log: (String, () -> Void) = ("Show Log", {
                NSWorkspace.shared.selectFile(self.runDir + "/player.log", inFileViewerRootedAtPath: "") })
            switch f {
            case .noDrive:
                self.waitingForDrive = true
                self.view.showError(symbol: "externaldrive.badge.xmark", title: "Game drive not connected",
                    body: "Cities: Skylines II lives on the external drive “\(Cfg.driveName)”, which isn't connected.\nPlug it in — the game will start by itself as soon as the drive appears.",
                    primary: retry, secondary: quit)
            case .noImage:
                self.waitingForDrive = true
                self.view.showError(symbol: "questionmark.folder", title: "Game files not found",
                    body: "The drive “\(Cfg.driveName)” is connected, but the game image is missing:\n\(Cfg.image)",
                    primary: retry, secondary: quit)
            case .mount(let why):
                self.view.showError(symbol: "externaldrive.badge.exclamationmark", title: "Couldn't mount the game",
                    body: "macOS refused to attach the game image.\n\(why.isEmpty ? "No details given." : why)",
                    primary: retry, secondary: quit)
            case .launch(let why):
                self.view.showError(symbol: "exclamationmark.triangle", title: "Couldn't start the game",
                    body: why, primary: retry, secondary: quit)
            case .crashed(let code):
                self.view.showError(symbol: "exclamationmark.triangle", title: "The game closed while loading",
                    body: "Cities: Skylines II stopped before reaching the main menu (exit code \(code)).\nThe log is saved on the drive.",
                    primary: retry, secondary: log)
            case .driveLost:
                self.view.showError(symbol: "externaldrive.badge.xmark", title: "Game drive disconnected",
                    body: "The drive “\(Cfg.driveName)” went away while the game was running, so the game had to stop.\nReconnect it and start again.",
                    primary: retry, secondary: quit)
            }
        }
    }
}

let app = NSApplication.shared
let delegate = Launcher()
app.delegate = delegate
app.setActivationPolicy(.regular)
app.run()
