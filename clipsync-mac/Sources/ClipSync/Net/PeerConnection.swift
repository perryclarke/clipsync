import Foundation
import Crypto
import Network
import Security

enum PeerRole { case client, server }

final class PeerConnection {
    let connection: NWConnection
    let role: PeerRole
    private let identity: Identity
    private let trustStore: TrustStore

    var onReady: (() -> Void)?
    var onItem: ((ClipboardItem) -> Void)?
    var onClose: (() -> Void)?
    var onLog: ((String) -> Void)?

    /// The peer's authoritative identity: the SHA-256 of the SPKI of the
    /// certificate it actually presented in the mTLS handshake, which the
    /// verify block already pinned against the trust store. Derived from
    /// the connection's own negotiated TLS metadata at `.ready`, NOT from
    /// the `did` a peer claims in its Hello — a trusted-but-malicious peer
    /// could otherwise assert any did and dodge a per-peer mute, since the
    /// registry and SyncPause key off this value.
    private(set) var peerDid: Data?
    private(set) var peerName: String?
    /// App version the peer reported in its Hello; nil from a peer too
    /// old to send one.
    private(set) var peerVersion: String?
    /// Capabilities the peer advertised in its Hello. "stream" means it
    /// reassembles FileChunk/FileEnd; without it, formats over the inline
    /// limit are dropped rather than streamed (StreamPlanner).
    private(set) var peerCaps: Set<String> = []
    var peerStreams: Bool { peerCaps.contains("stream") }

    /// `uti`: this peer can use Mac-private pasteboard types, so it is sent
    /// them. Only Macs advertise it.
    static let localCaps = ["text", "image", "rich", "stream", "uti"]

    /// Per-connection stream_id source for formats we stream out.
    private var nextStreamId: UInt64 = 1
    /// Bumped by every `send(item:)`. A stream in progress checks it between
    /// chunks and stops when a newer item has been sent: the clipboard has
    /// moved on, and finishing the old transfer would only spend the link
    /// and then overwrite the newer item on the far side.
    private var sendGeneration: UInt64 = 0
    /// Reassembly of streamed items the peer sends us. Touched only on
    /// the connection's queue (receive handler and keepalive timer).
    private let assembler = StreamAssembler()

    private var keepaliveTimer: Timer?
    private var lastReceive = Date()
    /// Whether the TLS handshake ever completed. Lets a caller tell a
    /// connect attempt that never reached the peer (→ unreachable) from a
    /// live link that later dropped.
    private(set) var becameReady = false
    /// The TCP connect worked and the handshake was then refused: the peer
    /// is up and simply has not trusted us yet. Distinct from unreachable,
    /// because it is worth retrying promptly rather than backing off.
    private(set) var refusedByPeer = false

    /// One ping per 30 s is the only traffic an idle link carries. The
    /// timeout allows three to go missing. A 0.8 peer pings every 20 s and
    /// times out at 75 s, which these still satisfy.
    private static let pingInterval: TimeInterval = 30
    private static let idleTimeout: TimeInterval = 100
    private static let readyTimeout: TimeInterval = 15

    init(connection: NWConnection, identity: Identity, trustStore: TrustStore, role: PeerRole) {
        self.connection = connection
        self.identity = identity
        self.trustStore = trustStore
        self.role = role
    }

    func start() {
        connection.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            self.onLog?("conn \(self.role) state \(state)")
            switch state {
            case .ready:
                self.becameReady = true
                self.lastReceive = Date()
                // Bind the peer's identity to its verified certificate
                // before any Hello is read, so the claimed did can never
                // be the identity we act on. Fail closed: if the cert
                // can't be read (should be impossible after a successful
                // pinned handshake), drop the connection rather than fall
                // back to a self-asserted did.
                guard self.capturePeerDid() else {
                    self.onLog?("conn \(self.role): no verified peer cert, closing")
                    self.connection.cancel()
                    return
                }
                self.sendHello()
                self.readLoop()
                self.startKeepalive()
            case .failed(let error), .waiting(let error):
                if case .tls = error { self.refusedByPeer = true }
                if case .waiting = state { break }
                fallthrough
            case .cancelled:
                self.keepaliveTimer?.invalidate()
                self.keepaliveTimer = nil
                self.onClose?()
            default: break
            }
        }
        connection.start(queue: .main)

        // Give up on connections that never become ready (stale address,
        // peer asleep) so discovery can retry with a fresh endpoint.
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.readyTimeout) { [weak self] in
            guard let self, !self.becameReady else { return }
            self.onLog?("conn \(self.role) timed out before ready")
            self.connection.cancel()
        }
    }

    func send(_ frame: Data) {
        connection.send(content: frame, completion: .contentProcessed { _ in })
    }

    /// Put a locally built (all-inline) item on the wire: small formats
    /// inline, large ones as FileChunk/FileEnd streams after the item
    /// frame, per StreamPlanner. PROTOCOL.md §6.5, §10.
    ///
    /// Chunks are paced by the connection: each is encoded and handed over
    /// only when the previous one has been taken, so a large item costs one
    /// chunk of extra memory per peer rather than a second copy of itself,
    /// and a slow peer holds nothing but its place in the item.
    func send(item: ClipboardItem) {
        sendGeneration &+= 1
        let generation = sendGeneration
        let item = peerCaps.contains("uti") ? item : item.withoutPrivateFormats()
        guard !item.formats.isEmpty else {
            onLog?("nothing in the item this peer can use, not sending")
            return
        }
        let plan = StreamPlanner.plan(item, peerStreams: peerStreams) {
            defer { nextStreamId += 1 }
            return nextStreamId
        }
        for d in plan.dropped {
            onLog?(String(format: "dropping %@ (%.1f MB): %@", d.mime, Double(d.size) / 1048576, d.reason))
        }
        guard let wire = plan.wireItem else {
            onLog?("nothing of the item fits, not sending")
            return
        }
        send(Codec.encodeClipboardItem(wire))
        pump(plan.streams, index: 0, offset: 0, generation: generation)
    }

    private func pump(_ streams: [StreamPlanner.OutStream], index: Int, offset: Int, generation: UInt64) {
        guard index < streams.count else { return }
        guard generation == sendGeneration else {
            onLog?("abandoning stream \(streams[index].streamId): a newer item has been sent")
            return
        }
        let st = streams[index]
        if offset == 0 {
            onLog?(String(format: "streaming %.1f MB as stream %llu", Double(st.data.count) / 1048576, st.streamId))
        }
        if offset >= st.data.count {
            send(Codec.encodeFileEnd(streamId: st.streamId, totalSize: UInt64(st.data.count),
                                     sha256: Data(SHA256.hash(data: st.data))))
            pump(streams, index: index + 1, offset: 0, generation: generation)
            return
        }
        let n = min(StreamPlanner.chunkBytes, st.data.count - offset)
        let start = st.data.startIndex + offset
        let frame = Codec.encodeFileChunk(streamId: st.streamId, offset: UInt64(offset),
                                          data: st.data[start ..< start + n])
        connection.send(content: frame, completion: .contentProcessed { [weak self] error in
            guard error == nil else { return }
            self?.pump(streams, index: index, offset: offset + n, generation: generation)
        })
    }

    /// Read the peer's leaf certificate from this connection's own
    /// negotiated TLS metadata and set `peerDid` to its SPKI hash. Uses
    /// per-connection metadata rather than the shared verify block, whose
    /// closure the server reuses across every incoming connection. Returns
    /// false if no peer certificate is available.
    private func capturePeerDid() -> Bool {
        guard let tls = connection.metadata(definition: NWProtocolTLS.definition)
                as? NWProtocolTLS.Metadata else { return false }
        var leaf: SecCertificate?
        let ok = sec_protocol_metadata_access_peer_certificate_chain(
            tls.securityProtocolMetadata
        ) { cert in
            if leaf == nil { leaf = sec_certificate_copy_ref(cert).takeRetainedValue() }
        }
        guard ok, let leaf, let did = TrustStore.spkiSha256(of: leaf) else { return false }
        peerDid = did
        return true
    }

    private func sendHello() {
        let f = Codec.encodeHello(did: identity.did, name: Host.current().localizedName ?? "Mac",
                                  caps: Self.localCaps, ver: AppVersion.current)
        send(f)
    }

    /// App-level keepalive: detects dead links (sleep, AP roam) that TCP
    /// alone takes minutes to notice, so the registry stays accurate and
    /// the reconnect path can kick in.
    private func startKeepalive() {
        keepaliveTimer?.invalidate()
        keepaliveTimer = Timer.scheduledTimer(withTimeInterval: Self.pingInterval, repeats: true) { [weak self] _ in
            guard let self else { return }
            if self.assembler.dropStale(now: Date()) {
                self.onLog?("dropped a streamed item with no progress for 30 s")
            }
            if Date().timeIntervalSince(self.lastReceive) > Self.idleTimeout {
                self.onLog?("keepalive timeout, closing \(self.peerName ?? "?")")
                self.close()
                return
            }
            self.send(Codec.encodePing())
        }
    }

    // MARK: - Framed read loop

    private var inbox = Data()

    private func readLoop() {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self] data, _, finished, error in
            guard let self else { return }
            if let data {
                self.lastReceive = Date()
                self.inbox.append(data)
                self.drain()
            }
            if error != nil || finished { self.connection.cancel(); return }
            self.readLoop()
        }
    }

    private func drain() {
        while inbox.count >= 4 {
            let len = inbox.prefix(4).withUnsafeBytes { raw -> UInt32 in
                raw.load(as: UInt32.self).bigEndian
            }
            if Int(len) > Codec.maxFrameSize {
                connection.cancel(); return
            }
            guard inbox.count >= 4 + Int(len) else { return }
            let payload = inbox.subdata(in: 4 ..< 4 + Int(len))
            inbox.removeSubrange(0 ..< 4 + Int(len))
            handle(payload)
        }
    }

    private func handle(_ payload: Data) {
        guard let cbor = try? Codec.decodeFrame(payload),
              let type = Codec.messageType(cbor) else { return }
        switch type {
        case .hello:
            // `peerDid` is already bound to the verified cert (see
            // capturePeerDid); the Hello's `did` is informational only.
            // A mismatch means the peer claimed an identity that isn't its
            // certificate — a spoof attempt or a bug — so log it, but the
            // identity we act on stays the cert-derived one either way.
            if case let .map(m) = cbor,
               case let .byteString(claimed)? = m["did"],
               let verified = self.peerDid, Data(claimed) != verified {
                onLog?("hello did mismatch: claimed \(Data(claimed).prefix(4).map { String(format: "%02x", $0) }.joined()) != cert \(verified.prefix(4).map { String(format: "%02x", $0) }.joined())")
            }
            // PROTOCOL.md §6.1: a peer speaking another protocol version is
            // not one whose frames we can interpret. Close rather than guess.
            guard case let .map(hm) = cbor, case .unsignedInt(Codec.protocolVersion)? = hm["v"] else {
                onLog?("hello with an unsupported protocol version, closing")
                close()
                return
            }
            if case let .map(m) = cbor,
               case let .utf8String(n)? = m["name"] { self.peerName = String(n.prefix(64)) }
            peerCaps = Codec.decodeHelloCaps(cbor)
            peerVersion = Codec.decodeHelloVersion(cbor)
            onLog?("hello from \(peerName ?? "?") \(peerVersion ?? "?") \(peerDid?.prefix(4).map { String(format: "%02x", $0) }.joined() ?? "?")")
            onReady?()
        case .clipboardItem:
            guard let item = Codec.decodeClipboardItem(cbor) else { return }
            if !StreamAssembler.needsAssembly(item) { onItem?(item); return }
            let r = assembler.park(item, now: Date())
            if let why = r.reason { onLog?("park streamed item: \(r.outcome) (\(why))") }
        case .fileChunk:
            guard let ch = Codec.decodeFileChunk(cbor) else { return }
            let r = assembler.chunk(streamId: ch.streamId, offset: ch.offset, data: ch.data, now: Date())
            if r.outcome != .ok { onLog?("chunk: \(r.outcome) (\(r.reason ?? ""))") }
        case .fileEnd:
            guard let e = Codec.decodeFileEnd(cbor) else { return }
            let r = assembler.end(streamId: e.streamId, totalSize: e.totalSize, sha256: e.sha256, now: Date())
            if r.outcome != .ok { onLog?("end: \(r.outcome) (\(r.reason ?? ""))") }
            if let done = assembler.takeCompleted() {
                onLog?("streamed item complete (\(done.formats.count) formats)")
                onItem?(done)
            }
        case .ping:
            send(Codec.encodePong())
        case .pong:
            break
        default:
            break
        }
    }

    func close() {
        keepaliveTimer?.invalidate()
        keepaliveTimer = nil
        connection.cancel()
    }
}
