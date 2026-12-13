import Foundation
import CoreServices

/// Copied files on the wire (PROTOCOL.md §6.2): each file is one format
/// whose mime carries its name and whose bytes are its contents.
///
/// Pure, and mirrored in C# (FileFormats.cs) against the same test vectors:
/// the name crosses between three operating systems with three ideas of
/// what a file name may contain, and the receiving end is the one that has
/// to be safe about it.
enum FileFormats {
    static let prefix = "application/x-clipsync-file;name="

    /// Most files one item may carry. A receiver ignores any beyond this.
    static let maxFiles = 64

    /// Longest name a receiver will write, in UTF-8 bytes.
    static let maxNameBytes = 200

    static func isFile(_ mime: String) -> Bool { mime.hasPrefix(prefix) }

    /// The mime for a file called `fileName`: the name percent-encoded as
    /// UTF-8, leaving only A–Z a–z 0–9 . _ - bare.
    static func mime(fileName: String) -> String {
        var out = prefix
        for b in fileName.utf8 {
            let bare = (b >= 0x30 && b <= 0x39) || (b >= 0x41 && b <= 0x5A) || (b >= 0x61 && b <= 0x7A)
                || b == 0x2E || b == 0x5F || b == 0x2D
            if bare { out.unicodeScalars.append(Unicode.Scalar(b)) }
            else { out += String(format: "%%%02X", b) }
        }
        return out
    }

    /// The name a file format asks for, decoded but NOT yet made safe; nil
    /// if the mime is not a well-formed file mime. Always pass the result
    /// through `sanitize` before it goes near a path.
    static func rawName(_ mime: String) -> String? {
        guard isFile(mime) else { return nil }
        let enc = Array(mime.utf8.dropFirst(prefix.utf8.count))
        var bytes: [UInt8] = []
        var i = 0
        func hex(_ c: UInt8) -> UInt8? {
            switch c {
            case 0x30 ... 0x39: return c - 0x30
            case 0x41 ... 0x46: return c - 0x41 + 10
            case 0x61 ... 0x66: return c - 0x61 + 10
            default: return nil
            }
        }
        while i < enc.count {
            if enc[i] == 0x25 {
                guard i + 2 < enc.count, let hi = hex(enc[i + 1]), let lo = hex(enc[i + 2]) else { return nil }
                bytes.append(hi << 4 | lo)
                i += 3
            } else if enc[i] < 0x80 {
                bytes.append(enc[i]); i += 1
            } else {
                return nil
            }
        }
        return String(validatingUTF8: bytes.map { CChar(bitPattern: $0) } + [0]).flatMap {
            // validatingUTF8 stops at an embedded NUL; a name with one is not
            // well formed for our purposes.
            $0.utf8.count == bytes.count ? $0 : nil
        }
    }

    private static let reserved: Set<String> = [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ]

    private static func trimEnd(_ s: String) -> String {
        var scalars = Array(s.unicodeScalars)
        while let last = scalars.last, last == "." || last == " " { scalars.removeLast() }
        var out = String.UnicodeScalarView(); out.append(contentsOf: scalars)
        return String(out)
    }

    /// A name that is safe to create inside a directory on any of the three
    /// platforms, whatever the sender asked for. The same rules everywhere,
    /// so a file lands under the same name on each. See FileFormats.cs for
    /// the list; the two are kept in step by shared test vectors.
    static func sanitize(_ input: String?) -> String {
        var scalars = Array((input ?? "").unicodeScalars)
        if let cut = scalars.lastIndex(where: { $0 == "/" || $0 == "\\" }) {
            scalars = Array(scalars[(cut + 1)...])
        }
        var kept = String.UnicodeScalarView()
        for s in scalars {
            if s.properties.generalCategory == .control { continue }
            if "<>:\"/\\|?*".unicodeScalars.contains(s) { kept.append("_") } else { kept.append(s) }
        }
        var name = trimEnd(String(kept))
        while name.unicodeScalars.first == " " { name = String(name.unicodeScalars.dropFirst()) }
        if name.unicodeScalars.first == "." { name = "_" + String(name.unicodeScalars.dropFirst()) }
        if name.isEmpty { return "file" }

        let all = Array(name.unicodeScalars)
        let stemScalars = all.firstIndex(of: ".").map { Array(all[..<$0]) } ?? all
        var stem = String.UnicodeScalarView(); stem.append(contentsOf: stemScalars)
        if reserved.contains(String(stem).uppercased()) { name = "_" + name }

        if name.utf8.count > maxNameBytes {
            let s = Array(name.unicodeScalars)
            var ext = ""
            if let dot = s.lastIndex(of: "."), dot > 0 {
                var e = String.UnicodeScalarView(); e.append(contentsOf: s[dot...])
                if String(e).utf8.count <= 20 { ext = String(e) }
            }
            let room = maxNameBytes - ext.utf8.count
            var keep = String.UnicodeScalarView()
            var used = 0
            for scalar in s.dropLast(ext.unicodeScalars.count) {
                let n = String(scalar).utf8.count
                if used + n > room { break }
                keep.append(scalar); used += n
            }
            name = trimEnd(String(keep)) + ext
        }
        return name
    }

    /// `name` if nothing in the directory has it, else "stem 2.ext",
    /// "stem 3.ext" … A received file never overwrites anything.
    static func uniqueName(_ name: String, exists: (String) -> Bool) -> String {
        if !exists(name) { return name }
        let s = Array(name.unicodeScalars)
        var stem = name, ext = ""
        if let dot = s.lastIndex(of: "."), dot > 0 {
            var a = String.UnicodeScalarView(); a.append(contentsOf: s[..<dot])
            var b = String.UnicodeScalarView(); b.append(contentsOf: s[dot...])
            stem = String(a); ext = String(b)
        }
        var n = 2
        while true {
            let candidate = "\(stem) \(n)\(ext)"
            if !exists(candidate) { return candidate }
            n += 1
        }
    }
}

extension ClipboardItem {
    var hasFiles: Bool { formats.contains { FileFormats.isFile($0.mime) } }

    /// The item as a peer without the `file` capability should receive it.
    func withoutFiles() -> ClipboardItem {
        guard hasFiles else { return self }
        var copy = self
        copy.formats = formats.filter { !FileFormats.isFile($0.mime) }
        return copy
    }
}

/// Reading copied files into an item, and writing received ones to disk.
/// The Swift counterpart of FileTransfer in FileFormats.cs.
enum FileTransfer {
    struct Skipped: Equatable { let name: String; let reason: String }

    /// File formats for the copied `urls`, in order, within `maxBytes` in
    /// total and `FileFormats.maxFiles` in number. Only regular files are
    /// carried: a folder is skipped, as is anything that cannot be read.
    /// Sizes are checked before anything is read, so copying a 20 GB file
    /// costs a stat, not 20 GB.
    static func read(_ urls: [URL], maxBytes: UInt64) -> (formats: [ClipFormat], skipped: [Skipped]) {
        var formats: [ClipFormat] = []
        var skipped: [Skipped] = []
        var total: UInt64 = 0
        for url in urls {
            let name = url.lastPathComponent
            if formats.count >= FileFormats.maxFiles { skipped.append(.init(name: name, reason: "too many files")); continue }
            guard let values = try? url.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
                  values.isRegularFile == true, let size = values.fileSize else {
                skipped.append(.init(name: name, reason: "not a regular file")); continue
            }
            if total + UInt64(size) > maxBytes {
                skipped.append(.init(name: name, reason: "over the size limit")); continue
            }
            guard let data = try? Data(contentsOf: url, options: .mappedIfSafe) else {
                skipped.append(.init(name: name, reason: "could not be read")); continue
            }
            total += UInt64(data.count)
            formats.append(ClipFormat(mime: FileFormats.mime(fileName: name), size: UInt64(data.count),
                                      payload: .inline(data)))
        }
        return (formats, skipped)
    }

    /// Write every file format of `item` into `directory` and return the
    /// URLs, in order. Names come off the wire, so each goes through
    /// `sanitize`, and nothing already there is overwritten.
    static func save(_ item: ClipboardItem, to directory: URL, quarantine: Bool = true) -> [URL] {
        let fm = FileManager.default
        try? fm.createDirectory(at: directory, withIntermediateDirectories: true)
        var saved: [URL] = []
        for f in item.formats {
            if saved.count >= FileFormats.maxFiles { break }
            guard case .inline(let data) = f.payload, let raw = FileFormats.rawName(f.mime) else { continue }
            let name = FileFormats.uniqueName(FileFormats.sanitize(raw)) {
                fm.fileExists(atPath: directory.appendingPathComponent($0).path)
            }
            let url = directory.appendingPathComponent(name)
            // .withoutOverwriting: if something took the name since the
            // check, fail rather than replace it.
            guard (try? data.write(to: url, options: .withoutOverwriting)) != nil else { continue }
            if quarantine {
                // Mark it as having come from another machine, as a browser
                // or AirDrop does, so Gatekeeper looks at it before it runs.
                var values = URLResourceValues()
                values.quarantineProperties = [
                    kLSQuarantineTypeKey as String: kLSQuarantineTypeOtherDownload as String,
                    kLSQuarantineAgentNameKey as String: "ClipSync",
                ]
                var marked = url
                try? marked.setResourceValues(values)
            }
            saved.append(url)
        }
        return saved
    }
}
