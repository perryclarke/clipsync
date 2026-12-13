import XCTest
import Network
@testable import ClipSync

/// Two real PeerConnections over loopback TCP, each with its own did and
/// trust store: the pairing exchange end to end, and the rule that nothing
/// syncs until both users have confirmed. TLS is skipped through
/// PeerConnection's test initialiser; each side is told the other's did, as
/// the handshake would have established. The .NET suite runs the same
/// scenarios against the shared C# connection.
final class PairingLoopbackTests: XCTestCase {
    private let didA = Data(repeating: 0x0A, count: 32)       // lower: commits
    private let didB = Data(repeating: 0x0B, count: 32)
    private func hex(_ d: Data) -> String { d.map { String(format: "%02x", $0) }.joined() }

    private func store() -> TrustStore {
        TrustStore(url: FileManager.default.temporaryDirectory
            .appendingPathComponent("clipsync-pairloop-\(UUID().uuidString).plist"), entries: [:])
    }

    private final class Pair {
        var a: PeerConnection!
        var b: PeerConnection!
        var listener: NWListener!
        var itemsAtB: [ClipboardItem] = []
        var untrustedAtB: String?
    }

    /// Spin the main run loop until `condition` holds.
    private func until(_ what: String, _ condition: @escaping () -> Bool) {
        let deadline = Date().addingTimeInterval(10)
        while !condition() {
            if Date() > deadline { return XCTFail("timed out waiting for: \(what)") }
            RunLoop.main.run(until: Date().addingTimeInterval(0.02))
        }
    }

    private func connect(trustA: TrustStore, trustB: TrustStore) throws -> Pair {
        let p = Pair()
        p.listener = try NWListener(using: .tcp)
        p.listener.newConnectionHandler = { [didA, didB] conn in
            let pc = PeerConnection(connection: conn, localDid: didB, trustStore: trustB,
                                    role: .server, preverifiedPeerDid: didA)
            pc.onItem = { p.itemsAtB.append($0) }
            pc.onUntrusted = { p.untrustedAtB = $0 }
            p.b = pc
            pc.start()
        }
        var ready = false
        p.listener.stateUpdateHandler = { if case .ready = $0 { ready = true } }
        p.listener.start(queue: .main)
        until("listener") { ready }
        let port = try XCTUnwrap(p.listener.port)
        p.a = PeerConnection(connection: NWConnection(to: .hostPort(host: "127.0.0.1", port: port), using: .tcp),
                             localDid: didA, trustStore: trustA, role: .client, preverifiedPeerDid: didB)
        p.a.start()
        until("server side") { p.b != nil }
        return p
    }

    private func text(_ s: String) -> ClipboardItem {
        ClipboardItem(seq: 1, originDid: didA, tsMs: 0, formats: [
            ClipFormat(mime: "text/plain;charset=utf-8", size: UInt64(s.utf8.count), payload: .inline(Data(s.utf8))),
        ], hint: nil)
    }

    func testBothSeeTheSameCodeAndNothingSyncsUntilBothConfirm() throws {
        let ta = store(), tb = store()
        ta.add(didHex: hex(didB), name: "B"); tb.add(didHex: hex(didA), name: "A")
        PairingAttempts.reset(hex(didA)); PairingAttempts.reset(hex(didB))
        let p = try connect(trustA: ta, trustB: tb)
        defer { p.a.close(); p.b.close(); p.listener.cancel() }

        until("both codes") { p.a.pairingCode != nil && p.b.pairingCode != nil }
        XCTAssertEqual(p.a.pairingCode, p.b.pairingCode)
        XCTAssertEqual(p.a.pairing, .awaitingUser)
        XCTAssertFalse(p.a.syncAllowed)

        p.a.send(item: text("too early"))            // goes nowhere

        p.a.confirmPairing()
        XCTAssertEqual(p.a.pairing, .awaitingPeer)
        XCTAssertFalse(ta.isConfirmed(hex: hex(didB)), "one confirmation is not a pairing")

        p.b.confirmPairing()
        until("both paired") { p.a.syncAllowed && p.b.syncAllowed }
        XCTAssertTrue(ta.isConfirmed(hex: hex(didB)))
        XCTAssertTrue(tb.isConfirmed(hex: hex(didA)))

        p.a.send(item: text("hello"))
        until("item at B") { !p.itemsAtB.isEmpty }
        XCTAssertEqual(p.itemsAtB.count, 1, "the early item was never delivered")
        guard case .inline(let d) = p.itemsAtB[0].formats[0].payload else { return XCTFail() }
        XCTAssertEqual(String(data: d, encoding: .utf8), "hello")
    }

    func testDevicesAlreadyConfirmedSyncWithoutACode() throws {
        let ta = store(), tb = store()
        ta.add(didHex: hex(didB), name: "B"); ta.confirm(didHex: hex(didB))
        tb.add(didHex: hex(didA), name: "A"); tb.confirm(didHex: hex(didA))
        let p = try connect(trustA: ta, trustB: tb)
        defer { p.a.close(); p.b.close(); p.listener.cancel() }

        until("both allowed") { p.a.syncAllowed && p.b.syncAllowed }
        XCTAssertNil(p.a.pairingCode)
        p.a.send(item: text("straight through"))
        until("item at B") { !p.itemsAtB.isEmpty }
    }

    func testASideThatLostItsConfirmationMakesBothPairAgain() throws {
        let ta = store(), tb = store()
        ta.add(didHex: hex(didB), name: "B"); ta.confirm(didHex: hex(didB))
        tb.add(didHex: hex(didA), name: "A")
        PairingAttempts.reset(hex(didA)); PairingAttempts.reset(hex(didB))
        let p = try connect(trustA: ta, trustB: tb)
        defer { p.a.close(); p.b.close(); p.listener.cancel() }

        until("both codes") { p.a.pairingCode != nil && p.b.pairingCode != nil }
        XCTAssertFalse(p.a.syncAllowed)
        XCTAssertEqual(p.a.pairingCode, p.b.pairingCode)
    }

    func testCancellingUntrustsOnBothSides() throws {
        let ta = store(), tb = store()
        ta.add(didHex: hex(didB), name: "B"); tb.add(didHex: hex(didA), name: "A")
        PairingAttempts.reset(hex(didA)); PairingAttempts.reset(hex(didB))
        let p = try connect(trustA: ta, trustB: tb)
        defer { p.listener.cancel() }

        until("both codes") { p.a.pairingCode != nil && p.b.pairingCode != nil }
        p.a.cancelPairing()
        until("B told") { p.untrustedAtB != nil }
        XCTAssertFalse(ta.contains(hex: hex(didB)))
        XCTAssertFalse(tb.contains(hex: hex(didA)))
    }

    func testAttemptsRunOutAndThePeerIsUntrusted() throws {
        let ta = store(), tb = store()
        ta.add(didHex: hex(didB), name: "B"); tb.add(didHex: hex(didA), name: "A")
        PairingAttempts.reset(hex(didA)); PairingAttempts.reset(hex(didB))
        for _ in 0 ..< PairingAttempts.max {
            let p = try connect(trustA: ta, trustB: tb)
            until("a code") { p.a.pairingCode != nil && p.b.pairingCode != nil }
            p.a.close(); p.b.close(); p.listener.cancel()
        }
        let p = try connect(trustA: ta, trustB: tb)
        defer { p.a.close(); p.b.close(); p.listener.cancel() }
        let (a, b) = (hex(didA), hex(didB))
        until("untrusted") { !ta.contains(hex: b) && !tb.contains(hex: a) }
    }
}
