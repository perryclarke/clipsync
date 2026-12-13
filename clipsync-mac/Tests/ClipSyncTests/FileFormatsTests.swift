import XCTest
@testable import ClipSync

/// The same vectors are in clipsync-linux/ClipSync.Linux.Tests/FileFormatsTests.cs.
/// A file must land under the same, safe name whichever platform receives
/// it; change both lists or neither.
final class FileFormatsTests: XCTestCase {
    private let sanitizeVectors: [(String, String)] = [
        ("report.pdf", "report.pdf"),
        ("../../etc/passwd", "passwd"),
        ("C:\\Users\\x\\evil.exe", "evil.exe"),
        (".bashrc", "_bashrc"),
        ("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt"),
        ("name.\u{0}t\u{7}xt ", "name.txt"),
        ("CON", "_CON"),
        ("nul.txt", "_nul.txt"),
        ("console.txt", "console.txt"),
        ("", "file"),
        ("...", "file"),
        (" . ", "file"),
        ("dir/", "file"),
        ("résumé 履歴書.docx", "résumé 履歴書.docx"),
        ("  spaced out.txt", "spaced out.txt"),
        ("trailing.dot.", "trailing.dot"),
    ]

    private let mimeVectors: [(String, String)] = [
        ("a b.txt", "a%20b.txt"),
        ("résumé.pdf", "r%C3%A9sum%C3%A9.pdf"),
        ("x_y-z.1", "x_y-z.1"),
        ("50%.txt", "50%25.txt"),
    ]

    private let badEncodings = ["%4", "%ZZ", "%FF", "%E2%82", "a%"]

    func testSanitizeMatchesTheSharedVectors() {
        for (input, expected) in sanitizeVectors {
            XCTAssertEqual(FileFormats.sanitize(input), expected, "for \(input.debugDescription)")
        }
    }

    func testASanitizedNameIsAlreadyClean() {
        for (_, expected) in sanitizeVectors {
            XCTAssertEqual(FileFormats.sanitize(expected), expected)
        }
    }

    func testMimeEncodingMatchesTheSharedVectorsAndRoundTrips() {
        for (name, encoded) in mimeVectors {
            XCTAssertEqual(FileFormats.mime(fileName: name), FileFormats.prefix + encoded)
            XCTAssertEqual(FileFormats.rawName(FileFormats.mime(fileName: name)), name)
        }
    }

    func testAMalformedNameIsRefused() {
        for bad in badEncodings { XCTAssertNil(FileFormats.rawName(FileFormats.prefix + bad), bad) }
        XCTAssertNil(FileFormats.rawName("text/plain"))
    }

    func testAnOverlongNameIsCutToTheLimitKeepingItsExtension() {
        let name = FileFormats.sanitize(String(repeating: "é", count: 150) + ".txt")
        XCTAssertEqual(name, String(repeating: "é", count: 98) + ".txt")
        XCTAssertLessThanOrEqual(name.utf8.count, FileFormats.maxNameBytes)
    }

    func testAReceivedFileNeverTakesAnExistingName() {
        let taken: Set<String> = ["a.txt", "a 2.txt", "noext"]
        XCTAssertEqual(FileFormats.uniqueName("a.txt", exists: taken.contains), "a 3.txt")
        XCTAssertEqual(FileFormats.uniqueName("noext", exists: taken.contains), "noext 2")
        XCTAssertEqual(FileFormats.uniqueName("b.txt", exists: taken.contains), "b.txt")
    }

    func testAPeerWithoutTheFileCapabilityGetsNoFiles() {
        let item = ClipboardItem(seq: 1, originDid: Data(count: 32), tsMs: 0, formats: [
            ClipFormat(mime: FileFormats.mime(fileName: "a.txt"), size: 1, payload: .inline(Data([1]))),
        ], hint: nil)
        XCTAssertTrue(item.hasFiles)
        XCTAssertTrue(item.withoutFiles().formats.isEmpty)
    }
}

final class FileTransferTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("clipsync-xfer-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDown() { try? FileManager.default.removeItem(at: dir) }

    private func make(_ name: String, _ size: Int) throws -> URL {
        let u = dir.appendingPathComponent(name)
        try Data(count: size).write(to: u)
        return u
    }

    private func item(_ files: [(String, Data)]) -> ClipboardItem {
        ClipboardItem(seq: 1, originDid: Data(count: 32), tsMs: 0, formats: files.map {
            ClipFormat(mime: FileFormats.prefix + $0.0, size: UInt64($0.1.count), payload: .inline($0.1))
        }, hint: nil)
    }

    func testReadStopsAtTheSizeLimit() throws {
        let urls = [try make("a", 600), try make("big", 600), try make("c", 300)]
        let (formats, skipped) = FileTransfer.read(urls, maxBytes: 1000)
        XCTAssertEqual(formats.map(\.mime), [FileFormats.mime(fileName: "a"), FileFormats.mime(fileName: "c")])
        XCTAssertEqual(skipped, [.init(name: "big", reason: "over the size limit")])
    }

    func testReadSkipsFoldersAndMissingFiles() {
        let (formats, skipped) = FileTransfer.read([dir, dir.appendingPathComponent("nope")], maxBytes: 1000)
        XCTAssertTrue(formats.isEmpty)
        XCTAssertEqual(skipped.count, 2)
    }

    /// The name comes off the wire. Whatever it says, the file lands inside
    /// the directory it was given and nowhere else.
    func testASavedFileCannotLeaveItsDirectory() throws {
        let cases = [("..%2F..%2Fescape.txt", "escape.txt"), ("%2Fetc%2Fpasswd", "passwd"),
                     ("C%3A%5CWindows%5Cx.dll", "x.dll"), (".hidden", "_hidden")]
        for (encoded, expected) in cases {
            let target = dir.appendingPathComponent("in-\(expected)")
            let saved = FileTransfer.save(item([(encoded, Data([9]))]), to: target, quarantine: false)
            XCTAssertEqual(saved.map(\.lastPathComponent), [expected])
            XCTAssertEqual(saved.first?.deletingLastPathComponent().standardizedFileURL.path,
                           target.standardizedFileURL.path)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dir.deletingLastPathComponent()
            .appendingPathComponent("escape.txt").path))
    }

    func testSaveNeverOverwrites() throws {
        let target = dir.appendingPathComponent("in")
        let first = FileTransfer.save(item([("a.txt", Data([1]))]), to: target, quarantine: false)
        let second = FileTransfer.save(item([("a.txt", Data([2]))]), to: target, quarantine: false)
        XCTAssertEqual(first.first?.lastPathComponent, "a.txt")
        XCTAssertEqual(second.first?.lastPathComponent, "a 2.txt")
        XCTAssertEqual(try Data(contentsOf: first[0]), Data([1]))
    }

    func testSaveIgnoresAMalformedNameAndFilesPastTheLimit() {
        let target = dir.appendingPathComponent("in")
        XCTAssertTrue(FileTransfer.save(item([("%ZZ", Data([1]))]), to: target, quarantine: false).isEmpty)
        let many = (0 ..< FileFormats.maxFiles + 5).map { ("f\($0)", Data([1])) }
        XCTAssertEqual(FileTransfer.save(item(many), to: target, quarantine: false).count, FileFormats.maxFiles)
    }

    func testASavedFileIsQuarantined() throws {
        let saved = FileTransfer.save(item([("q.txt", Data([1]))]), to: dir.appendingPathComponent("in"))
        let values = try XCTUnwrap(saved.first).resourceValues(forKeys: [.quarantinePropertiesKey])
        XCTAssertEqual(values.quarantineProperties?[kLSQuarantineAgentNameKey as String] as? String, "ClipSync")
    }
}
