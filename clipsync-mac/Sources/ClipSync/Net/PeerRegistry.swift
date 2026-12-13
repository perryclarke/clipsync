import Foundation
import Network

struct Peer: Identifiable, Equatable {
    var id: String { didHex }
    let didHex: String
    let name: String
    let state: State
    /// App version a connected peer reported in its Hello; nil for peers
    /// that aren't connected or predate the field.
    var version: String? = nil
    /// This device actually tried to connect and was turned away at the
    /// handshake, as opposed to merely being seen advertising. Only a peer
    /// that knocked is waiting on an answer from *this* user — on a shared
    /// network, badging for every stranger's ClipSync would mean a badge
    /// that never clears and means nothing.
    var knocked: Bool = false
    /// Set while `state` is `.confirming`. The code is nil until the
    /// exchange has produced one.
    var pairingCode: String? = nil
    var pairing: PairPhase = .none
    /// The one condition the menu-bar badge reports: this device is waiting
    /// on an answer only this user can give.
    var needsAnswer: Bool {
        (state == .pending && knocked) || (state == .confirming && pairing == .awaitingUser)
    }
    /// First 8 hex chars of the SPKI fingerprint — shown in the TOFU
    /// pair UI so the user can eyeball-verify it matches on both sides.
    var fingerprintShort: String { String(didHex.prefix(8)) }
    /// looking: a trusted peer seen advertised but not yet connected, with
    /// no evidence it is unreachable — the honest label between discovery
    /// and the first Hello. Calling that window "offline" would report a
    /// guess as a fact for however long the connect takes.
    ///
    /// confirming: connected, but the two devices have not both confirmed
    /// the pairing code, so nothing is synced yet (PROTOCOL.md §7).
    enum State: Equatable { case online, pending, looking, offline, confirming }

    func with(state: State) -> Peer {
        Peer(didHex: didHex, name: name, state: state, version: version, knocked: knocked,
             pairingCode: pairingCode, pairing: pairing)
    }
}

final class PeerRegistry {
    var onRemoteItem: ((ClipboardItem) -> Void)?
    /// The sender's cap on an item's size (Settings → Content), read at each
    /// broadcast. Nil means the protocol's own limit.
    var maxItemBytes: (() -> UInt64)?
    var onChange: (([Peer]) -> Void)?
    /// Fired when the user clicks Trust on a pending peer. Discovery
    /// wires this up to persist to the trust store and kick off a
    /// real mTLS connect using the saved endpoint.
    /// The endpoint is nil for a peer only ever seen knocking on the
    /// listener: there is nothing to dial, and nothing that needs dialling.
    var onTrustRequested: ((String, String, NWEndpoint?) -> Void)?
    /// Our own DID hex, used to break ties when both sides connect at once.
    var localDidHex: String = ""

    private var connections: [String: PeerConnection] = [:]       // didHex → live mTLS conn
    private var pending: [String: (peer: Peer, endpoint: NWEndpoint?)] = [:]
    /// Trusted peers seen advertised but not yet connected, shown as
    /// "Looking…". Keyed by didHex.
    private var looking: [String: Peer] = [:]
    /// When each was first seen this session; "Looking…" lapses to
    /// "Offline" LookingWindow after that if nothing connects.
    private var firstSeen: [String: Date] = [:]
    /// Peers whose connect attempt reached every advertised address and
    /// failed — evidence they are off. Cleared when a connection comes up.
    private var unreachable: Set<String> = []
    /// Peers that have knocked: tried to connect and been refused at the
    /// handshake. Kept beside `pending` rather than in it, so a later
    /// discovery replacing the entry with the advertised name doesn't lose
    /// the fact that this one is waiting on an answer.
    private var knocked: Set<String> = []
    /// When each knock-only row (no advertisement behind it) last knocked,
    /// so they can be capped and aged out.
    private var knockedAt: [String: Date] = [:]

    private static let lookingWindow: TimeInterval = 30
    /// Untrusted rows are created by whoever is on the network: an mDNS
    /// advertisement or a TCP connection with any certificate is enough.
    /// Bounded so a hostile or merely crowded network cannot grow the list
    /// (and this process) without limit.
    static let maxPending = 32
    static let maxKnockOnly = 8
    static let knockLifetime: TimeInterval = 15 * 60

    // All state above is touched only on the main queue (Discovery runs
    // there and every connection callback is dispatched there), so no lock.

    func adopt(_ pc: PeerConnection) {
        pc.onItem = { [weak self, weak pc] item in
            guard let self, let pc, let did = pc.peerDid else { return }
            let hex = did.map { String(format: "%02x", $0) }.joined()
            // Pause is both directions: a device you have paused neither
            // gets your copies nor changes your clipboard.
            if let gate = self.shouldSyncWith, !gate(hex) {
                Log.write("Receive: not applying item from %@ (paused)", String(hex.prefix(8)))
                return
            }
            Log.write("Receive: applying item from %@", String(hex.prefix(8)))
            self.onRemoteItem?(item)
        }
        pc.onReady = { [weak self] in self?.registerReady(pc) }
        pc.onPairingChanged = { [weak self] in self?.emit() }
        pc.onUntrusted = { [weak self] hex in self?.forget(didHex: hex) }
        pc.onClose = { [weak self] in self?.unregister(pc) }
    }

    private func registerReady(_ pc: PeerConnection) {
        guard let did = pc.peerDid else { return }
        let hex = did.map { String(format: "%02x", $0) }.joined()
        if let existing = connections[hex], existing !== pc {
            // Simultaneous connect from both sides. Both ends must keep the
            // *same* connection, so tie-break deterministically: keep the
            // one where the lower-DID device is the TLS client.
            let keepClient = localDidHex < hex
            if (pc.role == .client) == keepClient {
                connections[hex] = pc
                existing.close()
            } else {
                pc.close()
                return
            }
        } else {
            connections[hex] = pc
        }
        pending.removeValue(forKey: hex)
        // A live link is the strongest evidence of reachability, and settles
        // anything the peer was waiting to be asked.
        unreachable.remove(hex)
        knocked.remove(hex)
        emit()
    }

    private func unregister(_ pc: PeerConnection) {
        if let did = pc.peerDid {
            let hex = did.map { String(format: "%02x", $0) }.joined()
            // Only remove if this pc is still the registered connection —
            // a replaced duplicate must not evict its successor.
            if connections[hex] === pc {
                connections.removeValue(forKey: hex)
            }
        }
        emit()
    }

    func isConnected(didHex: String) -> Bool { connections[didHex] != nil }

    /// Whether a copy made now would be sent to anyone.
    var hasRecipients: Bool {
        connections.contains { $0.value.syncAllowed && (shouldSyncWith?($0.key) ?? true) }
    }

    /// Whether any of those recipients can use Mac-private types.
    var recipientsTakePrivateTypes: Bool {
        connections.contains {
            $0.value.syncAllowed && (shouldSyncWith?($0.key) ?? true) && $0.value.peerCaps.contains("uti")
        }
    }

    /// Whether any recipient would save a copied file. When none would, the
    /// watcher does not read the files at all.
    var recipientsTakeFiles: Bool {
        connections.contains {
            $0.value.syncAllowed && (shouldSyncWith?($0.key) ?? true) && $0.value.peerCaps.contains("file")
        }
    }

    func notePending(name: String, didHex: String?, endpoint: NWEndpoint) {
        guard let didHex, connections[didHex] == nil else { return }
        let peer = Peer(didHex: didHex, name: String(name.prefix(64)), state: .pending)
        if let existing = pending[didHex] {
            // Seen again, as it is on every reconnect tick. Only a change is
            // worth a redraw.
            if existing.peer == peer && existing.endpoint == endpoint { return }
        } else if pending.count >= Self.maxPending {
            return
        }
        pending[didHex] = (peer, endpoint)
        knockedAt.removeValue(forKey: didHex)      // it has an advertisement now
        emit()
    }

    /// Drop untrusted rows whose advertisement has gone, so a device that
    /// left the network leaves the list. Rows that exist only because the
    /// device knocked have no advertisement to lose; those age out instead.
    func prunePending(advertised: Set<String>, now: Date = Date()) {
        var changed = false
        for (hex, entry) in pending {
            if entry.endpoint != nil {
                if !advertised.contains(hex) { pending.removeValue(forKey: hex); knocked.remove(hex); changed = true }
            } else if let at = knockedAt[hex], now.timeIntervalSince(at) > Self.knockLifetime {
                pending.removeValue(forKey: hex); knocked.remove(hex); knockedAt.removeValue(forKey: hex)
                changed = true
            }
        }
        for hex in looking.keys where !advertised.contains(hex) && connections[hex] == nil {
            // A trusted peer that stopped advertising is simply off.
            if unreachable.insert(hex).inserted { changed = true }
        }
        if changed { emit() }
    }

    /// An incoming connection presented a certificate we don't trust, so the
    /// handshake was refused. Show the device anyway, with the Trust button
    /// every other pending peer gets: discovery is how a peer normally
    /// becomes pending, and mDNS can be blocked in one direction, in which
    /// case a device could knock forever with nothing in the UI to let the
    /// user let it in. Named by its fingerprint — only the certificate is
    /// known here, and the advertised name may never arrive. A later
    /// `notePending` from discovery replaces that with the real name.
    func noteRefused(didHex: String) {
        let key = didHex.lowercased()
        guard connections[key] == nil else { return }
        // Record the knock even when the peer is already listed from
        // discovery: the row may exist, but that it is *waiting on us* is
        // what the menu-bar badge keys off, and only this says so.
        if pending[key] == nil {
            // A knock-only row. Anyone can cause one with a throwaway
            // certificate, so keep few, and let a newcomer displace the
            // stalest rather than be locked out by a flood.
            if knockedAt.count >= Self.maxKnockOnly,
               let oldest = knockedAt.min(by: { $0.value < $1.value })?.key {
                pending.removeValue(forKey: oldest)
                knocked.remove(oldest)
                knockedAt.removeValue(forKey: oldest)
            }
            pending[key] = (Peer(didHex: key, name: String(key.prefix(8)), state: .pending), nil)
            knockedAt[key] = Date()
            knocked.insert(key)
            emit()
            return
        }
        if pending[key]?.endpoint == nil { knockedAt[key] = Date() }
        if knocked.insert(key).inserted { emit() }
    }

    /// A trusted peer has been discovered but is not yet connected. Show it
    /// as "Looking…" rather than omitting it, so a peer that exists but
    /// hasn't linked up is visible. Called each time it is seen advertised.
    func noteLooking(name: String, didHex: String) {
        let key = didHex.lowercased()
        guard connections[key] == nil else { return }
        looking[key] = Peer(didHex: key, name: name, state: .looking)
        if firstSeen[key] == nil {
            firstSeen[key] = Date()
            // Nothing else re-emits when the window lapses, so schedule the
            // flip to Offline; harmless if a connection arrives meanwhile.
            DispatchQueue.main.asyncAfter(deadline: .now() + Self.lookingWindow) { [weak self] in
                self?.emit()
            }
        }
        emit()
    }

    /// A connect attempt tried every advertised address and never reached
    /// the peer: real evidence it is off, so stop saying "Looking…".
    func markUnreachable(didHex: String) {
        let key = didHex.lowercased()
        guard connections[key] == nil else { return }
        if unreachable.insert(key).inserted { emit() }
    }

    /// State to display for a discovered, not-connected trusted peer:
    /// "Looking…" until either a connect fails outright or the window
    /// lapses, then "Offline". After that first window the state is known,
    /// so a peer that drops later reads "Offline" at once.
    private func resolveState(_ key: String, _ peer: Peer) -> Peer.State {
        guard peer.state == .looking else { return peer.state }
        if unreachable.contains(key) { return .offline }
        if let seen = firstSeen[key], Date().timeIntervalSince(seen) < Self.lookingWindow {
            return .looking
        }
        return .offline
    }

    /// Called from the menu-bar "Trust" button.
    func trust(didHex: String) {
        guard let entry = pending[didHex] else { return }
        // The user has answered, so the badge has nothing left to ask about.
        // Clear it now rather than when the link comes up: the connect can
        // take a while, and a badge still asking after you said yes is worse
        // than one that clears a moment early.
        if knocked.remove(didHex.lowercased()) != nil { emit() }
        // A fresh click of Trust is a fresh allowance of pairing attempts.
        PairingAttempts.reset(didHex)
        onTrustRequested?(didHex, entry.peer.name, entry.endpoint)
    }

    /// The user says the code on this peer's row matches the other device.
    func confirmPairing(didHex: String) { connections[didHex.lowercased()]?.confirmPairing() }

    /// The user says it does not, or backed out.
    func cancelPairing(didHex: String) { connections[didHex.lowercased()]?.cancelPairing() }

    /// Consulted for each peer before sending to it and before applying
    /// anything from it. Nil means sync with everyone. Keeping the decision
    /// outside means the registry never learns what a pause is, and the
    /// global and per-peer cases both arrive through one predicate.
    var shouldSyncWith: ((String) -> Bool)?

    /// Drop the live connection to a peer, if any, and return it to the
    /// untrusted list. The caller has already removed it from the trust
    /// store, so it cannot reconnect until trusted again.
    func forget(didHex: String) {
        let key = didHex.lowercased()
        let name = connections[key]?.peerName ?? looking[key]?.name
        connections.removeValue(forKey: key)?.close()
        looking.removeValue(forKey: key)
        firstSeen.removeValue(forKey: key)
        unreachable.remove(key)
        Log.write("PeerRegistry: forgot %@ (%@)", String(key.prefix(8)), name ?? "?")
        emit()
    }

    func broadcast(_ item: ClipboardItem) {
        for (hex, pc) in connections {
            // Both branches log. A skip needs saying, or a user watches
            // nothing arrive with no way to tell a pause from a broken
            // link; and a send needs saying too, or the absence of a skip
            // line is indistinguishable from the item never reaching this
            // method.
            guard pc.syncAllowed else {
                Log.write("Broadcast: not sending to %@ (pairing not confirmed)", String(hex.prefix(8)))
                continue
            }
            if let gate = shouldSyncWith, !gate(hex) {
                Log.write("Broadcast: not sending to %@ (paused)", String(hex.prefix(8)))
                continue
            }
            Log.write("Broadcast: sending to %@", String(hex.prefix(8)))
            pc.send(item: item, maxItemBytes: maxItemBytes?() ?? StreamPlanner.maxItemBytes)
        }
    }

    private func emit() {
        var list: [Peer] = []
        var shown = Set<String>()
        for (hex, pc) in connections {
            if pc.syncAllowed {
                list.append(Peer(didHex: hex, name: pc.peerName ?? "Peer", state: .online,
                                 version: pc.peerVersion))
            } else {
                list.append(Peer(didHex: hex, name: pc.peerName ?? "Peer", state: .confirming,
                                 version: pc.peerVersion, pairingCode: pc.pairingCode,
                                 pairing: pc.pairing))
            }
            shown.insert(hex)
        }
        for (hex, entry) in pending where !shown.contains(hex) {
            var peer = entry.peer
            peer.knocked = knocked.contains(hex)
            list.append(peer)
            shown.insert(hex)
        }
        for (hex, peer) in looking where !shown.contains(hex) {
            list.append(peer.with(state: resolveState(hex, peer)))
            shown.insert(hex)
        }
        onChange?(list)
    }
}
