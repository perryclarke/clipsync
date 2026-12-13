import Foundation
import Crypto
import Security

/// Where a connection stands on PROTOCOL.md §7 pairing.
enum PairPhase: Equatable {
    /// Not pairing: either both sides have confirmed each other, or the
    /// link is not allowed to sync for another reason (see needsUpdate).
    case none
    /// Nonces are being exchanged; there is no code to show yet.
    case exchanging
    /// The code is on screen and this user has not answered.
    case awaitingUser
    /// This user confirmed; the other has not yet.
    case awaitingPeer
    /// The peer is trusted here but unconfirmed, and runs a version with
    /// no pairing. It has to be updated before the two can be paired.
    case needsUpdate
}

/// The arithmetic of pairing (PROTOCOL.md §7), apart from the connection
/// that carries it so it can be tested against fixed vectors: the .NET
/// clients compute the same values, and a disagreement between the two
/// would show as codes that never match.
enum Pairing {
    static let nonceBytes = 32

    /// The device whose did hex sorts lower commits first.
    static func isCommitter(localDidHex: String, peerDidHex: String) -> Bool {
        localDidHex < peerDidHex
    }

    static func newNonce() -> Data {
        var bytes = [UInt8](repeating: 0, count: nonceBytes)
        let status = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        precondition(status == errSecSuccess, "no secure random bytes")
        return Data(bytes)
    }

    /// SHA-256(label ‖ committerNonce ‖ lowDid ‖ highDid).
    static func commit(committerNonce: Data, lowDid: Data, highDid: Data) -> Data {
        var h = SHA256()
        h.update(data: Data("clipsync-pair-commit-v1".utf8))
        h.update(data: committerNonce)
        h.update(data: lowDid)
        h.update(data: highDid)
        return Data(h.finalize())
    }

    /// The six digits both users compare: the first four bytes of
    /// SHA-256(label ‖ lowDid ‖ highDid ‖ committerNonce ‖ responderNonce),
    /// big-endian, modulo 1,000,000, zero-padded.
    static func code(lowDid: Data, highDid: Data, committerNonce: Data, responderNonce: Data) -> String {
        var h = SHA256()
        h.update(data: Data("clipsync-pair-code-v1".utf8))
        h.update(data: lowDid)
        h.update(data: highDid)
        h.update(data: committerNonce)
        h.update(data: responderNonce)
        let d = Array(h.finalize())
        let n = (UInt32(d[0]) << 24) | (UInt32(d[1]) << 16) | (UInt32(d[2]) << 8) | UInt32(d[3])
        return String(format: "%06u", n % 1_000_000)
    }

    /// "483921" as it is shown: "483 921".
    static func display(_ code: String) -> String {
        code.count == 6 ? "\(code.prefix(3)) \(code.suffix(3))" : code
    }

    /// Constant-time comparison.
    static func sameBytes(_ a: Data, _ b: Data) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for (x, y) in zip(a, b) { diff |= x ^ y }
        return diff == 0
    }
}

/// How many pairing exchanges a peer may start per click of Trust.
///
/// The code is six digits, so one exchange gives an impostor a one in a
/// million chance of a match. That only holds if it cannot simply try
/// again: an impostor that reconnected and re-ran the exchange until its
/// code happened to equal the one on the real device's screen would get
/// there eventually. So attempts are counted, and when they run out the
/// peer goes back to untrusted and needs a new click.
///
/// Main queue only, like everything else in the connection layer.
enum PairingAttempts {
    static let max = 3
    private static var used: [String: Int] = [:]

    static func tryBegin(_ didHex: String) -> Bool {
        let n = used[didHex] ?? 0
        guard n < max else { return false }
        used[didHex] = n + 1
        return true
    }

    static func reset(_ didHex: String) { used.removeValue(forKey: didHex.lowercased()) }
}
