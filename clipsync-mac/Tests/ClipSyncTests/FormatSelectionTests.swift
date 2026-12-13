import XCTest
@testable import ClipSync

final class FormatSelectionTests: XCTestCase {
    private func select(_ types: [String], includePrivate: Bool = true,
                        data: [String: Data] = [:],
                        tiffToPng: @escaping (Data) -> Data? = { _ in Data("png".utf8) },
                        reads: inout [String]) -> [ClipFormat] {
        var seen: [String] = []
        let out = FormatSelection.select(
            types: types, includePrivate: includePrivate,
            read: { seen.append($0); return data[$0] ?? Data($0.utf8) },
            tiffToPng: tiffToPng)
        reads = seen
        return out
    }

    func testTiffBesidePngIsNeitherSentNorRead() {
        var reads: [String] = []
        let f = select(["public.png", "public.tiff"], reads: &reads)
        XCTAssertEqual(f.map(\.mime), ["image/png"])
        XCTAssertEqual(reads, ["public.png"], "the TIFF must not even be rendered")
    }

    func testLoneTiffIsSentAsPng() {
        var reads: [String] = []
        let f = select(["public.tiff"], reads: &reads)
        XCTAssertEqual(f.map(\.mime), ["image/png"])
        guard case .inline(let d) = f[0].payload else { return XCTFail() }
        XCTAssertEqual(d, Data("png".utf8))
        XCTAssertEqual(f[0].size, 3)
    }

    func testTiffThatWillNotConvertIsSentAsItIs() {
        var reads: [String] = []
        let f = select(["public.tiff"], tiffToPng: { _ in nil }, reads: &reads)
        XCTAssertEqual(f.map(\.mime), ["image/tiff"])
    }

    func testPrivateTypesAreSkippedUnreadWhenNoRecipientTakesThem() {
        var reads: [String] = []
        let f = select(["public.utf8-plain-text", "com.apple.webarchive"], includePrivate: false, reads: &reads)
        XCTAssertEqual(f.map(\.mime), ["text/plain;charset=utf-8"])
        XCTAssertEqual(reads, ["public.utf8-plain-text"])
    }

    func testPrivateTypesAreKeptForMacPeers() {
        var reads: [String] = []
        let f = select(["public.utf8-plain-text", "com.apple.webarchive"], reads: &reads)
        XCTAssertEqual(f.map(\.mime), ["text/plain;charset=utf-8", "application/x-uti;com.apple.webarchive"])
    }

    func testFileUrlsAndControlTypesNeverBecomeFormats() {
        var reads: [String] = []
        let f = select(["public.file-url", FormatSelection.markerType,
                        "org.nspasteboard.ConcealedType", "public.html"], reads: &reads)
        XCTAssertEqual(f.map(\.mime), ["text/html"])
    }

    func testRepeatedTypeIsTakenOnce() {
        var reads: [String] = []
        let f = select(["public.utf8-plain-text", "public.plain-text", "public.utf8-plain-text"], reads: &reads)
        XCTAssertEqual(f.count, 1)
    }

    func testConcealedAndOwnWriteDetection() {
        XCTAssertTrue(FormatSelection.isConcealed(["public.utf8-plain-text", "org.nspasteboard.ConcealedType"]))
        XCTAssertTrue(FormatSelection.isConcealed(["org.nspasteboard.TransientType"]))
        XCTAssertFalse(FormatSelection.isConcealed(["public.utf8-plain-text"]))
        XCTAssertTrue(FormatSelection.isOwnWrite(["public.png", FormatSelection.markerType]))
        XCTAssertFalse(FormatSelection.isOwnWrite(["public.png"]))
    }

    func testPeerWithoutUtiCapabilityGetsNoPrivateFormats() {
        let item = ClipboardItem(seq: 1, originDid: Data(count: 32), tsMs: 0, formats: [
            ClipFormat(mime: "text/plain;charset=utf-8", size: 1, payload: .inline(Data([1]))),
            ClipFormat(mime: "application/x-uti;com.apple.webarchive", size: 1, payload: .inline(Data([2]))),
        ], hint: nil)
        XCTAssertEqual(item.withoutPrivateFormats().formats.map(\.mime), ["text/plain;charset=utf-8"])
    }

    func testAPeerCannotPlantControlTypes() {
        XCTAssertNil(mime_to_uti("application/x-uti;" + FormatSelection.markerType))
        XCTAssertNil(mime_to_uti("application/x-uti;org.nspasteboard.ConcealedType"))
        XCTAssertNil(mime_to_uti("application/x-file-url"))
        XCTAssertNil(mime_to_uti("application/octet-stream"))
        XCTAssertEqual(mime_to_uti("application/x-uti;com.apple.webarchive"), "com.apple.webarchive")
        XCTAssertEqual(mime_to_uti("image/png"), "public.png")
    }
}

final class MessageTypeTests: XCTestCase {
    /// An unknown type must be ignored, not read as a known one.
    func testATypeAbove255IsNotTruncatedIntoAKnownOne() {
        XCTAssertNil(Codec.messageType(.map(["t": .unsignedInt(257)])))   // 257 & 0xff == Hello
        XCTAssertEqual(Codec.messageType(.map(["t": .unsignedInt(1)])), .hello)
        XCTAssertNil(Codec.messageType(.map(["t": .unsignedInt(199)])))
    }
}
