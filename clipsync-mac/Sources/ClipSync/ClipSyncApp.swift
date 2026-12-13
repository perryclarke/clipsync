import SwiftUI
import AppKit
import ServiceManagement

@main
struct ClipSyncApp: App {
    @StateObject private var coordinator = AppCoordinator()

    init() {
        NSApplication.shared.setActivationPolicy(.accessory)
    }

    var body: some Scene {
        MenuBarExtra {
            MenuBarView()
                .environmentObject(coordinator)
        } label: {
            // The status item is where a paused device — or one with a peer
            // waiting to be trusted — says so without the user having to go
            // looking. The macOS analogue of the Windows tray-icon badge.
            Image(nsImage: StatusIcon.make(badge: coordinator.statusBadge))
                .accessibilityLabel(coordinator.statusDescription)
        }
        .menuBarExtraStyle(.window)
    }
}

@MainActor
final class AppCoordinator: ObservableObject {
    let identity: Identity
    let trustStore: TrustStore
    let watcher: PasteboardWatcher
    let writer: PasteboardWriter
    let discovery: Discovery
    let peers: PeerRegistry
    let settings: AppSettings
    let foreground: ForegroundTracker
    let syncPause: SyncPause

    @Published var peerList: [Peer] = []
    /// Mirrors of SyncPause / AppSettings state, republished so SwiftUI
    /// redraws. The senders of truth stay in those objects.
    @Published var globalPaused = false
    @Published var pausedPeers: Set<String> = []
    @Published var excludedApps: [AppIdentity] = []
    @Published var hiddenPeers: [HiddenPeer] = []

    /// The peer list with hidden devices filtered out — what the popover
    /// shows. Hiding is a display preference only (see AppSettings.hide).
    var visiblePeers: [Peer] {
        let hidden = Set(hiddenPeers.map(\.didHex))
        return peerList.filter { !hidden.contains($0.didHex.lowercased()) }
    }

    /// A device that has tried to connect is waiting to be trusted. This is
    /// the one state that needs the user to act, so it outranks the pause
    /// badge in the menu bar — a pause is something they chose and the
    /// popover spells out anyway, while a peer knocking is otherwise
    /// invisible until they go looking. A peer merely *seen* advertising
    /// does not count: on a shared network that would badge the menu bar
    /// for every stranger's ClipSync, with nothing the user wants to do
    /// about it. Those still get a row and a Trust button.
    var needsAttention: Bool {
        visiblePeers.contains { $0.needsAnswer }
    }

    var statusBadge: StatusIcon.Badge {
        if needsAttention { return .attention }
        return globalPaused ? .paused : .syncing
    }

    var statusDescription: String {
        switch statusBadge {
        case .attention: return "ClipSync, a device is asking to be trusted"
        case .paused: return "ClipSync, paused"
        case .syncing: return "ClipSync"
        }
    }

    init() {
        // `--reset` forgets all trusted peers so the user must re-approve
        // connections. Run this first — before Identity.loadOrCreate(), which
        // can block on a keychain prompt — so the reset fires immediately at
        // launch and before the store is loaded into memory below. This
        // mirrors Windows, where reset runs before Application.Start.
        // Before anything else logs, so `--debug` catches the whole launch.
        // Matches Windows' Program.Main, which enables logging first too.
        if CommandLine.arguments.contains("--debug")
            || CommandLine.arguments.contains("-d") {
            Log.enableForThisRun()
            Log.write("Log: debug logging enabled via command line")
        }
        if CommandLine.arguments.contains("--reset") {
            TrustStore.reset()
        }
        self.identity = Identity.loadOrCreate()
        self.trustStore = TrustStore.load()
        self.settings = AppSettings.load()
        self.foreground = ForegroundTracker()
        self.syncPause = SyncPause(settings: settings)
        self.peers = PeerRegistry()
        self.writer = PasteboardWriter()
        self.watcher = PasteboardWatcher(identity: identity, writer: writer,
                                         foreground: foreground.ring, settings: settings)
        self.discovery = Discovery(identity: identity, trustStore: trustStore, peers: peers)

        watcher.hasRecipients = { [peers] in peers.hasRecipients }
        watcher.recipientsTakePrivateTypes = { [peers] in peers.recipientsTakePrivateTypes }
        watcher.recipientsTakeFiles = { [peers] in peers.recipientsTakeFiles }
        watcher.onLocalCopy = { [weak self] item in
            self?.peers.broadcast(item)
        }
        peers.onRemoteItem = { [weak self] item in
            self?.writer.apply(item)
        }
        peers.onChange = { [weak self] list in
            Task { @MainActor in
                self?.peerList = list
                // Pairing completing or being cancelled changes the trust
                // store from under the list in Settings.
                self?.refreshTrustedDevices()
            }
        }

        // The send gate: one predicate covering the global pause and the
        // per-peer mutes. The registry never learns what a pause is.
        peers.shouldSyncWith = { [syncPause] didHex in syncPause.shouldSync(with: didHex) }
        peers.maxItemBytes = { [settings] in settings.content.maxItemBytes }
        syncPause.onChange = { [weak self] in
            Task { @MainActor in self?.refreshPauseState() }
        }

        refreshPauseState()
        excludedApps = settings.excluded
        hiddenPeers = settings.hidden
        content = settings.content
        trustedDevices = trustStore.all().sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
        debugLogging = Log.isEnabled

        SendNowHotKey.shared.install { [weak self] in
            Log.write("hot key: send clipboard now")
            self?.sendClipboardNow()
        }

        foreground.start()
        watcher.start()
        discovery.start()
    }

    func trust(didHex: String) {
        peers.trust(didHex: didHex)
        refreshTrustedDevices()
    }

    func confirmPairing(_ didHex: String) {
        peers.confirmPairing(didHex: didHex)
    }

    func cancelPairing(_ didHex: String) {
        peers.cancelPairing(didHex: didHex)
        refreshTrustedDevices()
    }

    // MARK: Trusted devices

    @Published var trustedDevices: [TrustStore.Entry] = []

    private func refreshTrustedDevices() {
        trustedDevices = trustStore.all()
            .sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
    }

    /// Stop trusting one device. It is disconnected and goes back to being
    /// an untrusted row; the other device is not told, and simply finds its
    /// connections refused.
    func forgetDevice(_ didHex: String) {
        Log.write("forget device %@", String(didHex.prefix(8)))
        trustStore.remove(didHex: didHex)
        peers.forget(didHex: didHex)
        refreshTrustedDevices()
    }

    // MARK: Content

    @Published var content = ContentPolicy()

    func setContent(_ policy: ContentPolicy) {
        settings.content = policy
        content = settings.content
    }

    /// The Send Clipboard Now command.
    func sendClipboardNow() { watcher.sendNow() }

    // MARK: Pause / resume

    func setGlobalPause(_ paused: Bool) { syncPause.globalPaused = paused }

    func setPeerPaused(_ didHex: String, paused: Bool) {
        syncPause.setMuted(didHex, muted: paused)
    }

    func isPeerPaused(_ didHex: String) -> Bool { pausedPeers.contains(didHex.lowercased()) }

    private func refreshPauseState() {
        globalPaused = syncPause.globalPaused
        pausedPeers = Set(syncPause.mutedPeers)
    }

    // MARK: Excluded apps

    func addExclusion(_ app: AppIdentity) {
        settings.add(app)
        excludedApps = settings.excluded
    }

    func removeExclusion(_ app: AppIdentity) {
        settings.remove(app)
        excludedApps = settings.excluded
    }

    // MARK: Hidden devices

    func hidePeer(_ didHex: String, name: String) {
        settings.hide(didHex, name: name)
        hiddenPeers = settings.hidden
    }

    func unhidePeer(_ didHex: String) {
        settings.unhide(didHex)
        hiddenPeers = settings.hidden
    }

    // MARK: Open at login

    /// SMAppService needs a real app bundle; under a bare `swift run`
    /// registration fails, so the settings toggle disables itself.
    var canOpenAtLogin: Bool { Bundle.main.bundleIdentifier != nil }

    var opensAtLogin: Bool { SMAppService.mainApp.status == .enabled }

    func setOpensAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() }
            else { try SMAppService.mainApp.unregister() }
        } catch {
            Log.write("open-at-login %@ failed: %@", on ? "register" : "unregister",
                  String(describing: error))
        }
    }

    // MARK: Debug logging

    /// Mirrors of Log's state, republished so the Debug section redraws.
    /// The source of truth stays in Log (and its marker file).
    @Published var debugLogging = false

    var logFileURL: URL { Log.fileURL }
    var logFileExists: Bool { FileManager.default.fileExists(atPath: Log.fileURL.path) }

    func setDebugLogging(_ on: Bool) {
        Log.setEnabled(on)
        debugLogging = Log.isEnabled
    }

    func openLogFile() {
        guard logFileExists else { return }
        NSWorkspace.shared.open(Log.fileURL)
    }

    // MARK: Start over

    /// Forget every trusted device and preference, then relaunch as
    /// first-run. Identity is deliberately kept, and peers are not told;
    /// both sides re-trust to reconnect. Relaunching rather than
    /// un-picking live state: discovery, the registry and every open
    /// connection were built on the trust just erased, and a fresh
    /// process is the one way to be sure nothing remembers it.
    func startOver() {
        Log.write("start over: clearing trust and settings, relaunching")
        trustStore.clear()
        settings.resetAll()

        let config = NSWorkspace.OpenConfiguration()
        config.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL,
                                           configuration: config) { _, _ in }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) {
            NSApp.terminate(nil)
        }
    }
}
