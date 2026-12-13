import XCTest
@testable import ClipSync

final class ContentPolicyTests: XCTestCase {
    private func tempURL() -> URL {
        FileManager.default.temporaryDirectory
            .appendingPathComponent("clipsync-content-\(UUID().uuidString).json")
    }

    func testDefaultsAreAutomaticEverythingUpTo25MB() {
        let s = AppSettings.load(url: tempURL())
        XCTAssertEqual(s.content, ContentPolicy(textOnly: false, maxItemMB: 25, syncPrivate: false, autoSend: true))
        XCTAssertEqual(s.content.maxItemBytes, 25 * 1024 * 1024)
    }

    func testPolicySurvivesARoundTrip() {
        let url = tempURL()
        let s = AppSettings.load(url: url)
        s.content = ContentPolicy(textOnly: true, maxItemMB: 100, syncPrivate: true, autoSend: false)
        XCTAssertEqual(AppSettings.load(url: url).content,
                       ContentPolicy(textOnly: true, maxItemMB: 100, syncPrivate: true, autoSend: false))
    }

    /// A file written by 0.8, or by a client that knows none of these keys.
    func testAFileWithoutTheKeysLoadsAsDefaults() throws {
        let url = tempURL()
        try Data(#"{"version":1,"pausedPeers":["AA"]}"#.utf8).write(to: url)
        let s = AppSettings.load(url: url)
        XCTAssertEqual(s.content, ContentPolicy())
        XCTAssertEqual(s.pausedPeers, ["aa"])
    }

    func testAHandEditedSizeSnapsToAnOfferedOne() throws {
        let url = tempURL()
        try Data(#"{"maxItemMB":5000}"#.utf8).write(to: url)
        XCTAssertEqual(AppSettings.load(url: url).content.maxItemMB, 100, "never above the wire cap")
        try Data(#"{"maxItemMB":0}"#.utf8).write(to: url)
        XCTAssertEqual(AppSettings.load(url: url).content.maxItemMB, 1)
    }

    func testStartOverResetsThePolicy() {
        let s = AppSettings.load(url: tempURL())
        s.content = ContentPolicy(textOnly: true, maxItemMB: 1, syncPrivate: true, autoSend: false)
        s.resetAll()
        XCTAssertEqual(s.content, ContentPolicy())
    }

    func testTextOnlySendsPlainTextAndNothingElse() {
        var reads: [String] = []
        let f = FormatSelection.select(
            types: ["public.utf8-plain-text", "public.html", "public.rtf", "public.png", "com.apple.webarchive"],
            textOnly: true, includePrivate: true,
            read: { reads.append($0); return Data($0.utf8) }, tiffToPng: { _ in nil })
        XCTAssertEqual(f.map(\.mime), ["text/plain;charset=utf-8"])
        XCTAssertEqual(reads, ["public.utf8-plain-text"])
    }

    func testTheSizeCapIsTheSendersToChoose() {
        let mib = Data(count: 1024 * 1024)
        let item = ClipboardItem(seq: 1, originDid: Data(count: 32), tsMs: 0, formats: [
            ClipFormat(mime: "text/plain;charset=utf-8", size: 5, payload: .inline(Data("hello".utf8))),
            ClipFormat(mime: "image/png", size: UInt64(2 * mib.count), payload: .inline(mib + mib)),
        ], hint: nil)
        var id: UInt64 = 0
        let plan = StreamPlanner.plan(item, peerStreams: true, maxItemBytes: 1024 * 1024) { id += 1; return id }
        XCTAssertEqual(plan.wireItem?.formats.map(\.mime), ["text/plain;charset=utf-8"])
        XCTAssertEqual(plan.dropped.map(\.mime), ["image/png"])
    }

    func testSensitiveFlagRoundTripsAndIsAbsentWhenFalse() throws {
        var item = ClipboardItem(seq: 1, originDid: Data(count: 32), tsMs: 0, formats: [
            ClipFormat(mime: "text/plain;charset=utf-8", size: 1, payload: .inline(Data([0x61]))),
        ], hint: nil)
        func roundTrip(_ i: ClipboardItem) throws -> ClipboardItem {
            let frame = Codec.encodeClipboardItem(i)
            return try XCTUnwrap(Codec.decodeClipboardItem(try Codec.decodeFrame(frame.dropFirst(4))))
        }
        XCTAssertFalse(try roundTrip(item).sensitive)
        item.sensitive = true
        XCTAssertTrue(try roundTrip(item).sensitive)
    }
}
