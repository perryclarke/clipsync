import AppKit
import Foundation
import Crypto

/// Polls NSPasteboard.changeCount (the only reliable API) and emits a
/// ClipboardItem whenever the local user copies something.
final class PasteboardWatcher {
    var onLocalCopy: ((ClipboardItem) -> Void)?

    /// Whether anyone would be sent a copy made right now. When nobody
    /// would, the pasteboard is not read at all: reading makes the owning
    /// app render every type, which for a large image is real work done for
    /// no one.
    var hasRecipients: (() -> Bool)?
    /// Whether any of those recipients can use Mac-private types.
    var recipientsTakePrivateTypes: (() -> Bool)?
    /// Whether any of them would save a copied file.
    var recipientsTakeFiles: (() -> Bool)?

    private let pasteboard = NSPasteboard.general
    private weak var writer: PasteboardWriter?
    private let identity: Identity
    private let foreground: ForegroundRing
    private let settings: AppSettings
    private var lastChangeCount: Int = 0
    private var lastTick = Date()
    private var timer: Timer?
    private var nextSeq: UInt64 = 1

    /// NSPasteboard has no change notification, so this is a poll. Half a
    /// second is below what anyone notices between copying here and pasting
    /// on another machine, and the tolerance lets the system fold the wakeup
    /// into others it was making anyway.
    private static let pollInterval: TimeInterval = 0.5
    private static let pollTolerance: TimeInterval = 0.1

    init(identity: Identity, writer: PasteboardWriter,
         foreground: ForegroundRing, settings: AppSettings) {
        self.identity = identity
        self.writer = writer
        self.foreground = foreground
        self.settings = settings
        self.lastChangeCount = pasteboard.changeCount
    }

    func start() {
        // macOS 26 gates programmatic pasteboard reads per app. Log the
        // stance once at startup: if reads are denied, every copy would
        // otherwise vanish with no line saying why.
        if #available(macOS 15.4, *) {
            Log.write("PasteboardWatcher: pasteboard access behavior = %d",
                  pasteboard.accessBehavior.rawValue)
        }
        lastTick = Date()
        // .common, not the default mode: a default-mode timer stalls while
        // a menu or popover is tracking, so a copy made from a context menu
        // (or while our own popover is open) would sit unprocessed — and
        // rapid copies would coalesce into one once the menu closed.
        let t = Timer(timeInterval: Self.pollInterval, repeats: true) { [weak self] _ in
            self?.tick()
        }
        t.tolerance = Self.pollTolerance
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    func stop() { timer?.invalidate(); timer = nil }

    private func tick() {
        // The copy is only known to have happened somewhere in the window
        // since the previous tick, so that window — not "now" — is what
        // the suppression decision is asked about.
        let now = Date()
        let windowStart = lastTick
        lastTick = now

        let current = pasteboard.changeCount
        guard current != lastChangeCount else { return }
        lastChangeCount = current

        consider(change: current, windowStart: windowStart, windowEnd: now, manual: false)
    }

    /// Send what is on the pasteboard now, because the user asked: the
    /// Send Clipboard Now command. It overrides the two things that are
    /// about *not being asked* — automatic sending being off, and the copy
    /// having come from an excluded app — and nothing else.
    func sendNow() {
        let now = Date()
        consider(change: pasteboard.changeCount, windowStart: now, windowEnd: now, manual: true)
    }

    private func consider(change current: Int, windowStart: Date, windowEnd now: Date, manual: Bool) {
        let policy = settings.content

        // Every exit below logs. "No line" must never be the evidence for
        // anything, because it is indistinguishable from the change never
        // reaching this method.
        let types = (pasteboard.pasteboardItems ?? []).flatMap { $0.types.map(\.rawValue) }

        // Our own write of a remote item, recognised by the marker type the
        // writer adds. Checked before anything is read: it is the common
        // case on a receiving machine, and it needs no bytes and no hash.
        if FormatSelection.isOwnWrite(types) && !manual {
            Log.write("PasteboardWatcher: change #%d is our own write, not sending", current)
            return
        }
        let concealed = FormatSelection.isConcealed(types)
        if concealed && !policy.syncPrivate {
            Log.write("PasteboardWatcher: change #%d is marked concealed or transient, not sending", current)
            return
        }
        if !policy.autoSend && !manual {
            Log.write("PasteboardWatcher: change #%d held, automatic sending is off", current)
            return
        }
        if hasRecipients?() == false {
            Log.write("PasteboardWatcher: change #%d has nobody to go to, not reading it", current)
            return
        }

        guard var item = snapshot(policy: policy) else {
            // A change with nothing readable is worth one line: without it,
            // a denied pasteboard read is indistinguishable from no copy
            // ever happening.
            Log.write("PasteboardWatcher: change #%d had no readable formats", current)
            return
        }

        // Second line of loop suppression, for a write of ours that came
        // back without its marker (a clipboard manager re-publishing it).
        item.sensitive = concealed
        if !manual, writer?.consumeRecentWrite(matching: item.canonicalHash) == true {
            Log.write("PasteboardWatcher: change #%d matches a recent write of ours, not sending", current)
            return
        }

        // Suppress transmission only — the item is already in the local
        // clipboard and clipboard history, and deliberately stays there.
        let decision = SuppressionPolicy.decide(ring: foreground, settings: settings,
                                                windowStart: windowStart, windowEnd: now)
        if decision.suppress && !manual {
            Log.write("PasteboardWatcher: suppressed item from %@ (%d formats)",
                  decision.source?.displayName ?? "?", item.formats.count)
            return
        }
        Log.write("PasteboardWatcher: sending item (%d formats%@%@)", item.formats.count,
              item.sensitive ? ", marked private" : "", manual ? ", on request" : "")

        onLocalCopy?(item)
    }

    private func snapshot(policy: ContentPolicy) -> ClipboardItem? {
        guard let items = pasteboard.pasteboardItems, !items.isEmpty else { return nil }

        // Copied files: their contents travel, and nothing else on the
        // pasteboard does (Finder also offers the names as text and the
        // icons as images, which would only replace the files on the far
        // clipboard).
        let fileURLs = items.compactMap { $0.string(forType: .fileURL) }
            .compactMap { URL(string: $0) }.filter(\.isFileURL)
        if !fileURLs.isEmpty {
            guard !policy.textOnly, recipientsTakeFiles?() ?? true else {
                Log.write("PasteboardWatcher: copied files not read (text only, or no peer takes files)")
                return nil
            }
            let (formats, skipped) = FileTransfer.read(fileURLs, maxBytes: policy.maxItemBytes)
            // Never the names: a file name is content.
            for s in skipped { Log.write("PasteboardWatcher: a copied file was not sent (%@)", s.reason) }
            guard !formats.isEmpty else { return nil }
            defer { nextSeq &+= 1 }
            return ClipboardItem(seq: nextSeq, originDid: identity.did,
                                 tsMs: UInt64(Date().timeIntervalSince1970 * 1000),
                                 formats: formats, hint: nil)
        }

        // Types in pasteboard order across items, each remembering the item
        // that holds it so the read goes to the right one.
        var owners: [String: NSPasteboardItem] = [:]
        var types: [String] = []
        for pbItem in items {
            for type in pbItem.types {
                types.append(type.rawValue)
                if owners[type.rawValue] == nil { owners[type.rawValue] = pbItem }
            }
        }
        let formats = FormatSelection.select(
            types: types,
            textOnly: policy.textOnly,
            includePrivate: recipientsTakePrivateTypes?() ?? true,
            read: { owners[$0]?.data(forType: NSPasteboard.PasteboardType($0)) },
            tiffToPng: { NSBitmapImageRep(data: $0)?.representation(using: .png, properties: [:]) })
        guard !formats.isEmpty else { return nil }

        let item = ClipboardItem(
            seq: nextSeq,
            originDid: identity.did,
            tsMs: UInt64(Date().timeIntervalSince1970 * 1000),
            formats: formats,
            hint: nil
        )
        nextSeq &+= 1
        return item
    }
}

/// Minimal UTI → MIME mapping. Covers the common clipboard types; unknown
/// UTIs are passed through as `application/x-uti;<name>` so the receiver
/// can round-trip them if it's the same OS.
func uti_to_mime(_ uti: String) -> String {
    switch uti {
    case "public.utf8-plain-text", "public.plain-text": return "text/plain;charset=utf-8"
    case "public.rtf":      return "text/rtf"
    case "public.html":     return "text/html"
    case "public.png":      return "image/png"
    case "public.jpeg":     return "image/jpeg"
    case "public.tiff":     return "image/tiff"
    case "public.file-url": return "application/x-file-url"
    default:                return "application/x-uti;" + uti
    }
}

/// The pasteboard type for a wire mime, or nil when there is none worth
/// writing.
func mime_to_uti(_ mime: String) -> String? {
    switch mime {
    case "text/plain;charset=utf-8", "text/plain": return "public.utf8-plain-text"
    case "text/rtf":    return "public.rtf"
    case "text/html":   return "public.html"
    case "image/png":   return "public.png"
    case "image/jpeg":  return "public.jpeg"
    case "image/tiff":  return "public.tiff"
    default:
        if mime.hasPrefix(FormatSelection.privatePrefix) {
            let uti = String(mime.dropFirst(FormatSelection.privatePrefix.count))
            // Never let a peer plant our own control types.
            if uti == FormatSelection.markerType || FormatSelection.concealedTypes.contains(uti) { return nil }
            return uti.isEmpty ? nil : uti
        }
        return nil
    }
}
