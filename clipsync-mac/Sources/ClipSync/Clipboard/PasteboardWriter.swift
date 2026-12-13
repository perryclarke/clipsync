import AppKit
import Foundation

/// Applies a remote ClipboardItem to the local NSPasteboard. Writing
/// automatically adds the item to macOS 15's Clipboard History.
///
/// A dedupe ring remembers the canonical hashes we just wrote so that
/// the watcher's next tick does not re-broadcast the item we just
/// received.
final class PasteboardWriter {
    private let pasteboard = NSPasteboard.general
    private var recentWrites: [(hash: Data, expiry: Date)] = []
    private let lock = NSLock()

    func apply(_ item: ClipboardItem) {
        let pbItem = NSPasteboardItem()
        var written = 0
        for f in item.formats {
            guard case .inline(let data) = f.payload else { continue }
            // A file path from another machine names nothing here, and a
            // mime with no pasteboard type would only land as opaque
            // `public.data` that nothing can paste.
            guard f.mime != "application/x-file-url",
                  let uti = mime_to_uti(f.mime) else {
                Log.write("PasteboardWriter: skipping %@", f.mime)
                continue
            }
            pbItem.setData(data, forType: NSPasteboard.PasteboardType(uti))
            written += 1
        }
        guard written > 0 else {
            Log.write("PasteboardWriter: nothing writable in item seq=%llu", item.seq)
            return
        }
        // The marker is how the watcher knows this change is ours without
        // reading it back. The hash stays as a fallback for a clipboard
        // manager that re-publishes the item without the marker.
        pbItem.setData(Data(), forType: NSPasteboard.PasteboardType(FormatSelection.markerType))
        if item.sensitive {
            // Passed on as it was marked where it was copied, so clipboard
            // history and other clipboard tools here leave it alone too.
            pbItem.setData(Data(), forType: NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType"))
        }
        lock.lock()
        recentWrites.append((item.canonicalHash, Date().addingTimeInterval(5)))
        lock.unlock()
        pasteboard.clearContents()
        pasteboard.writeObjects([pbItem])
        Log.write("PasteboardWriter: applied item seq=%llu (%d formats)", item.seq, written)
    }

    func consumeRecentWrite(matching hash: Data) -> Bool {
        lock.lock(); defer { lock.unlock() }
        let now = Date()
        recentWrites.removeAll { $0.expiry < now }
        if let idx = recentWrites.firstIndex(where: { $0.hash == hash }) {
            recentWrites.remove(at: idx)
            return true
        }
        return false
    }
}
