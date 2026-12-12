import XCTest
import Network
@testable import ClipSync

/// Untrusted rows are created by whoever is on the network, so they are
/// bounded and they go away.
final class PeerRegistryBoundsTests: XCTestCase {
    private func did(_ n: Int) -> String { String(format: "%064x", n) }
    private let endpoint = NWEndpoint.hostPort(host: "::1", port: 9)

    func testKnockOnlyRowsAreCappedAndTheStalestIsDisplaced() {
        let r = PeerRegistry()
        var last: [Peer] = []
        r.onChange = { last = $0 }
        for i in 1 ... PeerRegistry.maxKnockOnly + 5 { r.noteRefused(didHex: did(i)) }
        XCTAssertEqual(last.count, PeerRegistry.maxKnockOnly)
        XCTAssertTrue(last.contains { $0.didHex == did(PeerRegistry.maxKnockOnly + 5) }, "the newest knock is shown")
    }

    func testAdvertisedUntrustedRowsAreCapped() {
        let r = PeerRegistry()
        var last: [Peer] = []
        r.onChange = { last = $0 }
        for i in 1 ... PeerRegistry.maxPending + 10 { r.notePending(name: "x", didHex: did(i), endpoint: endpoint) }
        XCTAssertEqual(last.count, PeerRegistry.maxPending)
    }

    func testARowLeavesWhenItsAdvertisementDoes() {
        let r = PeerRegistry()
        var last: [Peer] = []
        r.onChange = { last = $0 }
        r.notePending(name: "a", didHex: did(1), endpoint: endpoint)
        r.notePending(name: "b", didHex: did(2), endpoint: endpoint)
        r.prunePending(advertised: [did(2)])
        XCTAssertEqual(last.map(\.didHex), [did(2)])
    }

    func testAKnockOnlyRowAgesOut() {
        let r = PeerRegistry()
        var last: [Peer] = []
        r.onChange = { last = $0 }
        r.noteRefused(didHex: did(1))
        r.prunePending(advertised: [], now: Date().addingTimeInterval(60))
        XCTAssertEqual(last.count, 1, "still inside its lifetime")
        r.prunePending(advertised: [], now: Date().addingTimeInterval(PeerRegistry.knockLifetime + 1))
        XCTAssertTrue(last.isEmpty)
    }

    func testSeeingTheSamePendingPeerAgainDoesNotRedraw() {
        let r = PeerRegistry()
        var emits = 0
        r.onChange = { _ in emits += 1 }
        r.notePending(name: "a", didHex: did(1), endpoint: endpoint)
        r.notePending(name: "a", didHex: did(1), endpoint: endpoint)
        XCTAssertEqual(emits, 1)
    }
}
