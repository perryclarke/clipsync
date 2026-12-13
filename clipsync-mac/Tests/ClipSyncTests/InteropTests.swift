import XCTest
import Network
@testable import ClipSync

/// The Swift half of a cross-language check: this connection talks to the
/// shared C# PeerConnection (the one Windows and Linux run) over a real
/// socket, pairs with it, and trades an item with a streamed format in each
/// direction. See InteropTests.cs for how to run the two halves together.
/// Skipped unless CLIPSYNC_INTEROP_DIR is set.
final class InteropTests: XCTestCase {
    static func payload(_ n: Int) -> Data {
        var d = Data(count: n)
        for i in 0 ..< n { d[i] = UInt8(truncatingIfNeeded: i * 7 + 3) }
        return d
    }

    func testPairsAndSyncsWithTheDotNetConnection() throws {
        let env = ProcessInfo.processInfo.environment
        guard let dir = env["CLIPSYNC_INTEROP_DIR"], let myHex = env["CLIPSYNC_INTEROP_SWIFT_DID"] else {
            throw XCTSkip("set CLIPSYNC_INTEROP_DIR and CLIPSYNC_INTEROP_SWIFT_DID, and run the .NET half")
        }
        func until(_ what: String, timeout: TimeInterval = 60, _ condition: () -> Bool) {
            let deadline = Date().addingTimeInterval(timeout)
            while !condition() {
                if Date() > deadline { return XCTFail("timed out waiting for: \(what)") }
                RunLoop.main.run(until: Date().addingTimeInterval(0.02))
            }
        }
        func bytes(_ hex: String) -> Data {
            var d = Data(); var i = hex.startIndex
            while i < hex.endIndex {
                let j = hex.index(i, offsetBy: 2)
                d.append(UInt8(hex[i ..< j], radix: 16)!)
                i = j
            }
            return d
        }

        let info = URL(fileURLWithPath: dir).appendingPathComponent("dotnet.info")
        until("the .NET half to listen") { FileManager.default.fileExists(atPath: info.path) }
        let lines = try String(contentsOf: info, encoding: .utf8).split(separator: "\n")
        let port = try XCTUnwrap(NWEndpoint.Port(String(lines[0])))
        let dotnetHex = String(lines[1])

        let trust = TrustStore(url: URL(fileURLWithPath: dir).appendingPathComponent("swift-trust.plist"), entries: [:])
        trust.add(didHex: dotnetHex, name: "dotnet")
        PairingAttempts.reset(dotnetHex)

        var items: [ClipboardItem] = []
        let pc = PeerConnection(connection: NWConnection(to: .hostPort(host: "127.0.0.1", port: port), using: .tcp),
                                localDid: bytes(myHex), trustStore: trust, role: .client,
                                preverifiedPeerDid: bytes(dotnetHex))
        pc.onLog = { NSLog("interop: %@", $0) }
        pc.onItem = { items.append($0) }
        pc.start()
        defer { pc.close() }

        until("a pairing code") { pc.pairingCode != nil }
        try XCTUnwrap(pc.pairingCode).write(to: URL(fileURLWithPath: dir).appendingPathComponent("swift.code"),
                                            atomically: true, encoding: .utf8)
        pc.confirmPairing()
        until("the .NET side to confirm") { pc.syncAllowed }
        XCTAssertTrue(trust.isConfirmed(hex: dotnetHex))

        let png = Self.payload(200_000)
        var item = ClipboardItem(seq: 3, originDid: bytes(myHex), tsMs: 1, formats: [
            ClipFormat(mime: "text/plain;charset=utf-8", size: 10, payload: .inline(Data("from swift".utf8))),
            ClipFormat(mime: "image/png", size: UInt64(png.count), payload: .inline(png)),
        ], hint: nil)
        item.sensitive = true
        pc.send(item: item)

        until("the .NET item") { !items.isEmpty }
        let got = try XCTUnwrap(items.first)
        let text = try XCTUnwrap(got.formats.first { $0.mime.hasPrefix("text/plain") })
        let image = try XCTUnwrap(got.formats.first { $0.mime == "image/png" })
        guard case .inline(let t) = text.payload, case .inline(let p) = image.payload else {
            return XCTFail("formats did not arrive inline")
        }
        XCTAssertEqual(String(data: t, encoding: .utf8), "from dotnet")
        XCTAssertEqual(p, Self.payload(300_000), "a .NET hand-encoded chunk stream reassembles byte for byte")
        XCTAssertTrue(got.sensitive, "the sensitive flag crossed")
        // Let the .NET side finish reading what we sent.
        RunLoop.main.run(until: Date().addingTimeInterval(1.0))
    }
}
