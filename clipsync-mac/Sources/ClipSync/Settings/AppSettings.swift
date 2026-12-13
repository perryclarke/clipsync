import Foundation

/// A discovered-but-untrusted device the user chose not to see in the
/// peer list. The name is whatever it advertised when hidden, kept so
/// the settings list can say more than a hash.
struct HiddenPeer: Equatable {
    let didHex: String
    let name: String
}

/// What this device sends, and when. Shared schema with the other two
/// clients: `textOnly`, `maxItemMB`, `syncPrivate`, `autoSend` at the top
/// level of settings.json, every one optional.
struct ContentPolicy: Equatable {
    /// Send plain text and nothing else.
    var textOnly = false
    /// Largest item this device will send. One of `sizes`.
    var maxItemMB = ContentPolicy.defaultSizeMB
    /// Send copies their owner marked private (a password manager's), flagged
    /// so the receiver keeps them out of its clipboard history. Off: such a
    /// copy is not sent at all.
    var syncPrivate = false
    /// Send every copy as it is made. Off: nothing goes until Send Clipboard
    /// Now.
    var autoSend = true

    static let sizes = [1, 10, 25, 100]
    static let defaultSizeMB = 25

    var maxItemBytes: UInt64 { UInt64(maxItemMB) * 1024 * 1024 }

    /// A hand-edited value snaps to the nearest offered size, so the picker
    /// always has a selection and the wire cap (100) is never exceeded.
    static func nearestSize(_ mb: Int?) -> Int {
        guard let mb else { return defaultSizeMB }
        return sizes.min(by: { abs($0 - mb) < abs($1 - mb) }) ?? defaultSizeMB
    }
}

/// User preferences, stored as plain JSON at
/// `~/Library/Application Support/ClipSync/settings.json`, alongside
/// `trust.plist`. Same schema as the Windows side (`excludedApps` +
/// `pausedPeers`); macOS entries are `kind: "bundle"` keyed by bundle
/// identifier, and Windows' `exe`/`package` entries are ignored on load
/// rather than treated as errors.
///
/// Not a secret and deliberately hand-editable. A corrupt file degrades
/// to defaults rather than throwing, matching TrustStore.load(). Writes
/// are atomic (write-then-move) so a crash mid-write cannot leave a torn
/// file that silently vanishes the user's exclusions on next launch.
final class AppSettings {
    private static let currentVersion = 1

    private let url: URL
    private var excludedList: [AppIdentity]
    private var pausedList: [String]        // lowercase DID hex, de-duplicated
    private var hiddenList: [HiddenPeer]    // lowercase DID hex, de-duplicated
    private var contentValue: ContentPolicy
    private let lock = NSLock()

    private init(url: URL, excluded: [AppIdentity], pausedPeers: [String],
                 hiddenPeers: [HiddenPeer], content: ContentPolicy) {
        self.url = url
        self.excludedList = excluded
        self.pausedList = pausedPeers
        self.hiddenList = hiddenPeers
        self.contentValue = content
    }

    static func defaultURL() -> URL {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory,
                                                  in: .userDomainMask).first!
        return appSupport
            .appendingPathComponent("ClipSync", isDirectory: true)
            .appendingPathComponent("settings.json")
    }

    static func load() -> AppSettings { load(url: defaultURL()) }

    static func load(url: URL) -> AppSettings {
        var excluded: [AppIdentity] = []
        var paused: [String] = []
        var hidden: [HiddenPeer] = []
        var content = ContentPolicy()
        if FileManager.default.fileExists(atPath: url.path) {
            do {
                let data = try Data(contentsOf: url)
                let model = try JSONDecoder().decode(FileModel.self, from: data)
                for e in model.excludedApps ?? [] {
                    // Unknown kinds (Windows' "exe"/"package", or anything a
                    // future version invents) are skipped, not errors.
                    guard e.kind?.lowercased() == AppIdentity.Kind.bundle.rawValue,
                          let key = e.key,
                          let id = AppIdentity(kind: .bundle, key: key,
                                               displayName: e.name ?? key, path: e.path)
                    else { continue }
                    if !excluded.contains(id) { excluded.append(id) }
                }
                for did in model.pausedPeers ?? [] {
                    // Normalise to lowercase, drop blanks, de-duplicate. An
                    // entry naming a peer this device has never met is kept
                    // deliberately, so pausing a machine, forgetting it and
                    // meeting it again does not silently un-pause it.
                    guard let key = AppSettings.normaliseDid(did) else { continue }
                    if !paused.contains(key) { paused.append(key) }
                }
                for h in model.hiddenPeers ?? [] {
                    guard let key = AppSettings.normaliseDid(h.did) else { continue }
                    guard !hidden.contains(where: { $0.didHex == key }) else { continue }
                    let name = h.name?.trimmingCharacters(in: .whitespacesAndNewlines)
                    hidden.append(HiddenPeer(didHex: key,
                                             name: (name?.isEmpty == false ? name! : String(key.prefix(8)))))
                }
                content = ContentPolicy(textOnly: model.textOnly ?? false,
                                        maxItemMB: ContentPolicy.nearestSize(model.maxItemMB),
                                        syncPrivate: model.syncPrivate ?? false,
                                        autoSend: model.autoSend ?? true)
            } catch {
                // Corrupt or unreadable: start empty rather than crashing.
                Log.write("AppSettings: could not read %@: %@; using defaults",
                      url.path, String(describing: error))
                excluded = []
                paused = []
                hidden = []
                content = ContentPolicy()
            }
        }
        return AppSettings(url: url, excluded: excluded, pausedPeers: paused, hiddenPeers: hidden,
                           content: content)
    }

    // MARK: Excluded apps

    var excluded: [AppIdentity] {
        lock.lock(); defer { lock.unlock() }
        return excludedList
    }

    func isExcluded(_ app: AppIdentity) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return excludedList.contains(app)
    }

    func add(_ app: AppIdentity) {
        lock.lock(); defer { lock.unlock() }
        guard !excludedList.contains(app) else { return }
        excludedList.append(app)
        persistLocked()
    }

    func remove(_ app: AppIdentity) {
        lock.lock(); defer { lock.unlock() }
        let before = excludedList.count
        excludedList.removeAll { $0 == app }
        guard excludedList.count != before else { return }
        persistLocked()
    }

    // MARK: Paused peers

    /// Peers this device does not send to, by lowercase DID hex.
    ///
    /// Only the per-peer pause lives here. A global pause is deliberately
    /// not persisted: it means "not right now", and a restart that
    /// silently left syncing off would be a bad surprise.
    var pausedPeers: [String] {
        lock.lock(); defer { lock.unlock() }
        return pausedList
    }

    func isPeerPaused(_ didHex: String) -> Bool {
        guard let key = AppSettings.normaliseDid(didHex) else { return false }
        lock.lock(); defer { lock.unlock() }
        return pausedList.contains(key)
    }

    func setPeerPaused(_ didHex: String, paused: Bool) {
        guard let key = AppSettings.normaliseDid(didHex) else { return }
        lock.lock(); defer { lock.unlock() }
        if paused {
            guard !pausedList.contains(key) else { return }
            pausedList.append(key)
        } else {
            let before = pausedList.count
            pausedList.removeAll { $0 == key }
            guard pausedList.count != before else { return }
        }
        persistLocked()
    }

    // MARK: Hidden devices

    /// Untrusted devices the user has hidden from the peer list, so an
    /// office full of strangers' machines doesn't fill the popover. Hiding
    /// is a display preference only: it does not touch trust, discovery or
    /// connections; the popover just filters these DIDs out.
    var hidden: [HiddenPeer] {
        lock.lock(); defer { lock.unlock() }
        return hiddenList
    }

    func isHidden(_ didHex: String) -> Bool {
        guard let key = AppSettings.normaliseDid(didHex) else { return false }
        lock.lock(); defer { lock.unlock() }
        return hiddenList.contains { $0.didHex == key }
    }

    func hide(_ didHex: String, name: String) {
        guard let key = AppSettings.normaliseDid(didHex) else { return }
        lock.lock(); defer { lock.unlock() }
        guard !hiddenList.contains(where: { $0.didHex == key }) else { return }
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        hiddenList.append(HiddenPeer(didHex: key,
                                     name: trimmed.isEmpty ? String(key.prefix(8)) : trimmed))
        persistLocked()
    }

    func unhide(_ didHex: String) {
        guard let key = AppSettings.normaliseDid(didHex) else { return }
        lock.lock(); defer { lock.unlock() }
        let before = hiddenList.count
        hiddenList.removeAll { $0.didHex == key }
        guard hiddenList.count != before else { return }
        persistLocked()
    }

    // MARK: Content

    /// What is sent and how. Read on every copy, so it is one value behind
    /// one lock rather than four accessors.
    var content: ContentPolicy {
        get { lock.lock(); defer { lock.unlock() }; return contentValue }
        set {
            lock.lock(); defer { lock.unlock() }
            guard contentValue != newValue else { return }
            contentValue = newValue
            persistLocked()
        }
    }

    /// Forget every preference at once — excluded apps, per-peer pauses and
    /// hidden devices — returning the file to its first-run state. Trust
    /// lives in TrustStore and is the caller's to clear alongside this.
    func resetAll() {
        lock.lock(); defer { lock.unlock() }
        excludedList.removeAll()
        pausedList.removeAll()
        hiddenList.removeAll()
        contentValue = ContentPolicy()
        persistLocked()
    }

    /// DIDs compare lowercase; a blank one is not a peer.
    static func normaliseDid(_ didHex: String?) -> String? {
        guard let didHex else { return nil }
        let trimmed = didHex.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return trimmed.isEmpty ? nil : trimmed
    }

    // MARK: Persistence

    /// Caller holds `lock`. Writes the whole model — both features share
    /// this file, and writing everything each time is what guarantees
    /// neither clobbers the other.
    private func persistLocked() {
        let model = FileModel(
            version: AppSettings.currentVersion,
            excludedApps: excludedList.map {
                FileModel.Entry(kind: $0.kind.rawValue, key: $0.key,
                                name: $0.displayName, path: $0.path)
            },
            pausedPeers: pausedList,
            hiddenPeers: hiddenList.map { FileModel.HiddenEntry(did: $0.didHex, name: $0.name) },
            textOnly: contentValue.textOnly,
            maxItemMB: contentValue.maxItemMB,
            syncPrivate: contentValue.syncPrivate,
            autoSend: contentValue.autoSend
        )
        do {
            let dir = url.deletingLastPathComponent()
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try encoder.encode(model)
            // .atomic is write-to-temp-then-rename, the same guarantee the
            // Windows side gets from File.Move.
            try data.write(to: url, options: .atomic)
        } catch {
            // In-memory state keeps working for this session.
            Log.write("AppSettings: could not write %@: %@", url.path, String(describing: error))
        }
    }

    /// The on-disk shape, shared with Windows. Field names are camelCase
    /// to match; everything optional so a partial or foreign file decodes.
    private struct FileModel: Codable {
        var version: Int?       // optional on decode: a file missing it still loads
        var excludedApps: [Entry]?
        var pausedPeers: [String]?
        var hiddenPeers: [HiddenEntry]?
        var textOnly: Bool?
        var maxItemMB: Int?
        var syncPrivate: Bool?
        var autoSend: Bool?

        init(version: Int, excludedApps: [Entry], pausedPeers: [String],
             hiddenPeers: [HiddenEntry], textOnly: Bool, maxItemMB: Int,
             syncPrivate: Bool, autoSend: Bool) {
            self.version = version
            self.excludedApps = excludedApps
            self.pausedPeers = pausedPeers
            self.hiddenPeers = hiddenPeers
            self.textOnly = textOnly
            self.maxItemMB = maxItemMB
            self.syncPrivate = syncPrivate
            self.autoSend = autoSend
        }

        struct Entry: Codable {
            var kind: String?
            var key: String?
            var name: String?
            var path: String?
        }

        struct HiddenEntry: Codable {
            var did: String?
            var name: String?
        }
    }
}
