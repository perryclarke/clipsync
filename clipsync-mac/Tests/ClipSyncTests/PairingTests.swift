import XCTest
@testable import ClipSync

final class PairingTests: XCTestCase {
    private func fill(_ b: UInt8) -> Data { Data(repeating: b, count: 32) }

    /// Fixed vectors, repeated in the .NET suite (PairingVectors.cs) and
    /// computed independently of both. If the two implementations ever
    /// disagree, the codes two users compare would never match, and nothing
    /// but these tests would say why.
    func testCommitAndCodeMatchTheSharedVectors() {
        let low = fill(0x11), high = fill(0x22), nc = fill(0xAA), nr = fill(0xBB)
        let commit = Pairing.commit(committerNonce: nc, lowDid: low, highDid: high)
        XCTAssertEqual(commit.map { String(format: "%02x", $0) }.joined(),
                       "956fcc4d487b9128e5de99506cdfef138bd68826a53006fdc51520a402f780b2")
        XCTAssertEqual(Pairing.code(lowDid: low, highDid: high, committerNonce: nc, responderNonce: nr),
                       "636710")
    }

    func testCodeIsSixDigitsAndDisplaysInTwoGroups() {
        let code = Pairing.code(lowDid: fill(1), highDid: fill(2), committerNonce: fill(3), responderNonce: fill(4))
        XCTAssertEqual(code.count, 6)
        XCTAssertTrue(code.allSatisfy(\.isNumber))
        XCTAssertEqual(Pairing.display("483921"), "483 921")
    }

    func testTheLowerDidCommits() {
        XCTAssertTrue(Pairing.isCommitter(localDidHex: "0a", peerDidHex: "0b"))
        XCTAssertFalse(Pairing.isCommitter(localDidHex: "0b", peerDidHex: "0a"))
    }

    func testAttemptsRunOutAndAFreshTrustRestoresThem() {
        let did = UUID().uuidString.lowercased()
        for _ in 0 ..< PairingAttempts.max { XCTAssertTrue(PairingAttempts.tryBegin(did)) }
        XCTAssertFalse(PairingAttempts.tryBegin(did))
        PairingAttempts.reset(did)
        XCTAssertTrue(PairingAttempts.tryBegin(did))
    }

    func testPairFramesRoundTrip() throws {
        let nonce = fill(0x5A)
        for (type, key) in [(MessageType.pairCommit, "commit"), (.pairNonce, "nonce"), (.pairReveal, "nonce")] {
            let cbor = try Codec.decodeFrame(Codec.encodePair(type, value: nonce).dropFirst(4))
            XCTAssertEqual(Codec.messageType(cbor), type)
            XCTAssertEqual(Codec.decodePairValue(cbor, key: key), nonce)
        }
        let confirm = try Codec.decodeFrame(Codec.encodePair(.pairConfirm).dropFirst(4))
        XCTAssertEqual(Codec.messageType(confirm), .pairConfirm)
        XCTAssertNil(Codec.decodePairValue(confirm, key: "nonce"))
    }

    func testAShortNonceIsRefused() throws {
        let cbor = try Codec.decodeFrame(Codec.encodePair(.pairNonce, value: Data(count: 8)).dropFirst(4))
        XCTAssertNil(Codec.decodePairValue(cbor, key: "nonce"))
    }

    func testHelloCarriesWhetherThePeerIsConfirmed() throws {
        for paired in [true, false] {
            let cbor = try Codec.decodeFrame(
                Codec.encodeHello(did: fill(1), name: "x", caps: ["pair"], ver: "1.0.0", paired: paired).dropFirst(4))
            XCTAssertEqual(Codec.decodeHelloPaired(cbor), paired)
        }
        XCTAssertNil(Codec.decodeHelloPaired(.map(["t": .unsignedInt(1)])), "a 0.8 Hello does not say")
    }

    // MARK: Trust store

    private func tempStore() -> TrustStore {
        TrustStore(url: FileManager.default.temporaryDirectory
            .appendingPathComponent("clipsync-trust-\(UUID().uuidString).plist"), entries: [:])
    }

    func testTrustIsUnconfirmedUntilConfirmed() {
        let s = tempStore()
        s.add(didHex: "AB", name: "x")
        XCTAssertTrue(s.contains(hex: "ab"), "it may connect, to exchange the code")
        XCTAssertFalse(s.isConfirmed(hex: "ab"))
        s.confirm(didHex: "ab")
        XCTAssertTrue(s.isConfirmed(hex: "ab"))
    }

    /// An entry written by 0.8 has no `unconfirmed` key, and stays trusted.
    func testAnEntryFromBeforePairingReadsAsConfirmed() throws {
        let legacy = TrustStore(url: URL(fileURLWithPath: "/dev/null"),
                                entries: ["ab": .init(didHex: "ab", name: "old", addedAt: Date(), unconfirmed: nil)])
        XCTAssertTrue(legacy.isConfirmed(hex: "ab"))
        XCTAssertFalse(legacy.isConfirmed(hex: "cd"), "an unknown device is not confirmed")
    }
}
