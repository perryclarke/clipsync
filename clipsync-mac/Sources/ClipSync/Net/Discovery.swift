import Foundation
import Network

/// mDNS advertise + browse for `_clipsync._tcp`, and handing
/// connections off to PeerConnection.
final class Discovery {
    private let identity: Identity
    private let trustStore: TrustStore
    private let peers: PeerRegistry

    private var listener: NWListener?
    private var browser: NWBrowser?
    private var reconnectTimer: Timer?
    /// Peers we currently have an in-flight connect attempt to, so the
    /// browse handler and the reconnect timer don't double-dial.
    private var connecting: Set<String> = []
    /// Consecutive connect attempts that never reached each peer, and when
    /// the next is due. A trusted machine that is switched off would
    /// otherwise be dialled every tick for as long as it stayed advertised
    /// in a stale cache. Cleared by a connection or by fresh evidence from
    /// the browser.
    private var failures: [String: Int] = [:]
    private var notBefore: [String: Date] = [:]

    private static let reconnectInterval: TimeInterval = 30
    private static let maxBackoff: TimeInterval = 300

    /// Fired for every diagnostic event so the UI (and NSLog) can
    /// surface what discovery is actually doing.
    var onLog: ((String) -> Void)?

    init(identity: Identity, trustStore: TrustStore, peers: PeerRegistry) {
        self.identity = identity
        self.trustStore = trustStore
        self.peers = peers
    }

    func start() {
        peers.localDidHex = identity.didHex
        peers.onTrustRequested = { [weak self] didHex, name, endpoint in
            guard let self else { return }
            self.log("trust \(name) \(didHex.prefix(8))")
            self.trustStore.add(didHex: didHex, name: name)
            // No endpoint when the peer was only ever seen knocking on the
            // listener. Nothing to dial — and nothing to do, because it is
            // still redialling us and the handshake will now pass.
            guard let endpoint else { return }
            self.connect(to: endpoint, didHex: didHex)
        }
        startListener()
        startBrowser()

        // Re-process the current browse results periodically: a connect
        // that failed (or a link that dropped) is otherwise never retried,
        // because browseResultsChanged only fires when the set changes.
        let t = Timer(timeInterval: Self.reconnectInterval, repeats: true) { [weak self] _ in
            self?.reconnectTick()
        }
        t.tolerance = 10
        RunLoop.main.add(t, forMode: .common)
        reconnectTimer = t
    }

    private func log(_ s: String) {
        Log.write("%@", s)
        onLog?(s)
    }

    private func reconnectTick() {
        guard let results = browser?.browseResults else { return }
        peers.prunePending(advertised: advertisedDids(results))
        for result in results {
            handleResult(result, fresh: false)
        }
    }

    private func advertisedDids(_ results: Set<NWBrowser.Result>) -> Set<String> {
        var out = Set<String>()
        for r in results {
            if case let .bonjour(txt) = r.metadata, let did = txt["did"] { out.insert(did.lowercased()) }
        }
        return out
    }

    private func startListener() {
        // A refused handshake is the one failure the user can actually fix,
        // so register the device as pending rather than letting it bounce off
        // the listener unseen.
        let tlsOptions = TLS.makeServerOptions(identity: identity, trustStore: trustStore,
                                               onRefuse: { [weak self] didHex in
            self?.peers.noteRefused(didHex: didHex)
        })
        let params = NWParameters(tls: tlsOptions)
        // Keep ClipSync on the real LAN: VPN tunnels (utun*) report as
        // `.other`. Advertising/listening over a tunnel makes us reachable
        // only through the VPN, which peers on the physical subnet can't use.
        params.prohibitedInterfaceTypes = [.other]
        // Keep in step with PeerConnection.localCaps; the authoritative
        // capability negotiation is the Hello, but the TXT record shouldn't
        // advertise a stale, narrower set.
        let txtDict: [String: String] = [
            "v": "1",
            "did": identity.didHex,
            "name": Host.current().localizedName ?? "Mac",
            "caps": PeerConnection.localCaps.joined(separator: ","),
            "pend": trustStore.isEmpty ? "1" : "0"
        ]
        let txt = NWTXTRecord(txtDict)

        do {
            let l = try NWListener(using: params)
            l.service = NWListener.Service(
                name: Host.current().localizedName,
                type: "_clipsync._tcp",
                domain: nil,
                txtRecord: txt
            )
            l.stateUpdateHandler = { [weak self] state in
                self?.log("listener state: \(state)")
            }
            l.serviceRegistrationUpdateHandler = { [weak self] change in
                self?.log("service registration: \(change)")
            }
            l.newConnectionHandler = { [weak self] conn in
                guard let self else { return }
                self.log("incoming connection from \(conn.endpoint)")
                let pc = PeerConnection(connection: conn, identity: self.identity,
                                        trustStore: self.trustStore, role: .server)
                pc.onLog = { [weak self] in self?.log($0) }
                self.peers.adopt(pc)
                pc.start()
            }
            l.start(queue: .main)
            self.listener = l
            log("listener started on port \(l.port?.rawValue ?? 0)")
        } catch {
            log("listener failed: \(error)")
        }
    }

    private func startBrowser() {
        let params = NWParameters()
        // Don't discover peers over VPN tunnels — see startListener().
        params.prohibitedInterfaceTypes = [.other]
        let b = NWBrowser(for: .bonjourWithTXTRecord(type: "_clipsync._tcp", domain: nil), using: params)
        b.stateUpdateHandler = { [weak self] state in
            self?.log("browser state: \(state)")
        }
        b.browseResultsChangedHandler = { [weak self] results, _ in
            guard let self else { return }
            self.log("browse results: \(results.count)")
            self.peers.prunePending(advertised: self.advertisedDids(results))
            for result in results {
                // The set changed, which is news: whatever we concluded
                // about a peer being unreachable is out of date.
                self.handleResult(result, fresh: true)
            }
        }
        b.start(queue: .main)
        self.browser = b
        log("browser started")
    }

    private func handleResult(_ result: NWBrowser.Result, fresh: Bool) {
        let endpoint = result.endpoint
        var serviceName = "?"
        if case let .service(name, _, _, _) = endpoint { serviceName = name }

        var didHex: String? = nil
        var peerName = serviceName
        if case let .bonjour(txt) = result.metadata {
            // PROTOCOL.md §3: ignore records whose `v` is not understood.
            guard txt["v"] == String(Codec.protocolVersion) else { return }
            didHex = txt["did"]?.lowercased()
            if let n = txt["name"] { peerName = n }
        }

        guard let peerDid = didHex, peerDid.count == 64,
              peerDid.allSatisfy({ $0.isHexDigit }) else { return }
        if peerDid == identity.didHex { return }    // self

        if trustStore.contains(hex: peerDid) {
            if !peers.isConnected(didHex: peerDid) {
                // Show it as "Looking…" the moment it's seen, before the
                // connect resolves, so a known peer isn't invisible while
                // it links up.
                peers.noteLooking(name: peerName, didHex: peerDid)
                if fresh {
                    failures.removeValue(forKey: peerDid)
                    notBefore.removeValue(forKey: peerDid)
                } else if let due = notBefore[peerDid], Date() < due {
                    return
                }
                connect(to: endpoint, didHex: peerDid)
            }
        } else {
            peers.notePending(name: peerName, didHex: peerDid, endpoint: endpoint)
        }
    }

    private func backOff(_ didHex: String) {
        let n = (failures[didHex] ?? 0) + 1
        failures[didHex] = n
        // 30 s, 60 s, 120 s … capped at five minutes.
        let delay = min(Self.maxBackoff, Self.reconnectInterval * pow(2, Double(n - 1)))
        notBefore[didHex] = Date().addingTimeInterval(delay)
        log("\(didHex.prefix(8)) unreachable \(n)×, next attempt in \(Int(delay)) s")
    }

    private func connect(to endpoint: NWEndpoint, didHex: String) {
        guard !connecting.contains(didHex) else { return }
        connecting.insert(didHex)
        log("connecting to \(endpoint)")
        let tlsOptions = TLS.makeClientOptions(identity: identity, trustStore: trustStore)
        let params = NWParameters(tls: tlsOptions)
        // Dial the peer over the LAN, never the VPN tunnel — otherwise the
        // outbound connection binds to utun* and times out even though the
        // peer's LAN address is directly reachable.
        params.prohibitedInterfaceTypes = [.other]
        let conn = NWConnection(to: endpoint, using: params)
        let pc = PeerConnection(connection: conn, identity: identity,
                                trustStore: trustStore, role: .client)
        pc.onLog = { [weak self] in self?.log($0) }
        peers.adopt(pc)
        // Wrap the registry's callbacks so the in-flight marker is cleared
        // whether the attempt succeeds or dies.
        let registryReady = pc.onReady
        pc.onReady = { [weak self] in
            self?.connecting.remove(didHex)
            self?.failures.removeValue(forKey: didHex)
            self?.notBefore.removeValue(forKey: didHex)
            registryReady?()
        }
        let registryClose = pc.onClose
        pc.onClose = { [weak self] in
            self?.connecting.remove(didHex)
            // A connection that closed without ever completing its TLS
            // handshake never reached the peer — evidence it is off, so the
            // registry stops showing "Looking…". A live link that later
            // drops (becameReady == true) is a normal disconnect, not this.
            // The peer may have connected to us while this attempt was still
            // trying: then the attempt failing says nothing about it.
            if !pc.becameReady, self?.peers.isConnected(didHex: didHex) == false {
                if pc.refusedByPeer {
                    // It answered and said no: it is up, and waiting on its
                    // user to trust us. Keep knocking at the plain interval
                    // so the link forms soon after they do.
                    self?.log("\(didHex.prefix(8)) is up but has not trusted this device yet")
                } else {
                    self?.peers.markUnreachable(didHex: didHex)
                    self?.backOff(didHex)
                }
            }
            registryClose?()
        }
        pc.start()
    }
}
