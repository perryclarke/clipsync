using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ClipSync.Net;

/// Knocked: this device actually tried to connect and was turned away at the
/// handshake, as opposed to merely being seen advertising. Only a peer that
/// knocked is waiting on an answer from this user — on a shared network,
/// badging the tray for every stranger's ClipSync would mean a badge that
/// never clears and means nothing.
///
/// PairingCode / Pairing: set while State is Confirming. The code is null
/// until the exchange has produced one.
public sealed record Peer(string DidHex, string Name, PeerState State,
                          string? Version = null, bool Knocked = false,
                          string? PairingCode = null, PairPhase Pairing = PairPhase.None);
/// Looking: a trusted peer we have seen advertised but not yet connected
/// to, and have no evidence is unreachable. It is the honest label between
/// discovery and the first Hello — calling that window "Offline" reported a
/// guess as a fact for however long the connect took.
///
/// Confirming: connected, but the two devices have not both confirmed the
/// pairing code, so nothing is synced yet (PROTOCOL.md §7).
public enum PeerState { Online, Pending, Looking, Offline, Confirming }

public sealed class PeerRegistry
{
    public Action<ClipboardItem>? OnRemoteItem;
    public Action<IReadOnlyList<Peer>>? OnChange;

    private readonly ConcurrentDictionary<string, PeerConnection> _connections = new();
    private readonly ConcurrentDictionary<string, Peer> _discovered = new();
    /// When each trusted peer was first seen this session; Looking expires
    /// LookingWindow after that if nothing has connected.
    private readonly ConcurrentDictionary<string, DateTime> _firstSeen = new();
    /// Peers whose every advertised address refused a connect. Cleared when
    /// a connection does come up.
    private readonly ConcurrentDictionary<string, byte> _unreachable = new();
    /// Peers that have knocked: tried to connect and been refused at the
    /// handshake. Kept beside _discovered rather than in it, so a later
    /// OnDiscovered replacing the entry with the advertised name does not
    /// lose the fact that this one is waiting on an answer.
    private readonly ConcurrentDictionary<string, byte> _knocked = new();
    /// When each knock-only row (no advertisement behind it) last knocked,
    /// so they can be capped and aged out.
    private readonly ConcurrentDictionary<string, DateTime> _knockOnly = new();
    private readonly string _localDidHex;

    private static readonly TimeSpan LookingWindow = TimeSpan.FromSeconds(30);

    /// Untrusted rows are created by whoever is on the network: an mDNS
    /// advertisement or a TCP connection with any certificate is enough.
    /// Bounded so a hostile or merely crowded network cannot grow the list
    /// (and this process) without limit.
    public const int MaxPending = 32;
    public const int MaxKnockOnly = 8;
    public static readonly TimeSpan KnockLifetime = TimeSpan.FromMinutes(15);

    public PeerRegistry(string localDidHex) { _localDidHex = localDidHex; }

    public bool IsConnected(string didHex) => _connections.ContainsKey(didHex.ToLowerInvariant());

    /// Whether a copy made now would be sent to anyone. Lets a watcher skip
    /// reading the clipboard at all when the answer is no.
    public bool HasRecipients
    {
        get
        {
            foreach (var (hex, pc) in _connections)
                if (pc.SyncAllowed && (ShouldSyncWith is not { } gate || gate(hex))) return true;
            return false;
        }
    }

    /// Whether any of those recipients would save a copied file. When none
    /// would, a watcher does not read the files at all.
    public bool RecipientsTakeFiles
    {
        get
        {
            foreach (var (hex, pc) in _connections)
                if (pc.SyncAllowed && pc.PeerCaps.Contains("file")
                    && (ShouldSyncWith is not { } gate || gate(hex))) return true;
            return false;
        }
    }

    private static string Clamp(string s) => s.Length <= 64 ? s : s[..64];

    /// Called by Discovery whenever a service instance is seen on the network.
    public void OnDiscovered(string didHex, string name, bool trusted)
    {
        var key = didHex.ToLowerInvariant();
        var state = trusted ? PeerState.Looking : PeerState.Pending;
        var peer = new Peer(key, Clamp(name), state);
        if (_discovered.TryGetValue(key, out var existing))
        {
            // Seen again, as it is on every mDNS refresh. Only a change is
            // worth a redraw.
            if (existing == peer) return;
        }
        else if (!trusted && _discovered.Count >= MaxPending + MaxKnockOnly)
        {
            return;
        }
        _discovered[key] = peer;
        _knockOnly.TryRemove(key, out _);          // it has an advertisement now
        if (trusted && _firstSeen.TryAdd(key, DateTime.UtcNow))
        {
            // Nothing else re-emits when the window lapses, so schedule the
            // flip to Offline ourselves; harmless if it connected meanwhile.
            _ = Task.Delay(LookingWindow).ContinueWith(_ => Emit());
        }
        Security.Identity.Log($"PeerRegistry.OnDiscovered: {name} did={key} trusted={trusted} state={state}");
        Emit();
    }

    /// An incoming connection presented a certificate we do not trust, so the
    /// handshake was refused. Show the device anyway, with the Trust button
    /// every other pending peer gets: discovery is how a peer normally
    /// becomes pending, and mDNS can be blocked in one direction, in which
    /// case a device could knock forever with nothing in the UI to let the
    /// user let it in. Named by its fingerprint — only the certificate is
    /// known here, and the advertised name may never arrive, so a later
    /// OnDiscovered replaces this entry with the real name.
    public void OnRefusedInbound(string didHex)
    {
        var key = didHex.ToLowerInvariant();
        if (_connections.ContainsKey(key)) return;
        // Record the knock even when the peer is already listed from
        // discovery: the row may exist, but that it is *waiting on us* is what
        // the tray badge keys off, and only this says so.
        var changed = _knocked.TryAdd(key, 0);
        if (!_discovered.ContainsKey(key))
        {
            // A knock-only row. Anyone can cause one with a throwaway
            // certificate, so keep few, and let a newcomer displace the
            // stalest rather than be locked out by a flood.
            while (_knockOnly.Count >= MaxKnockOnly)
            {
                var oldest = _knockOnly.MinBy(kv => kv.Value).Key;
                DropRow(oldest);
            }
            _discovered[key] = new Peer(key, key[..8], PeerState.Pending);
            _knockOnly[key] = DateTime.UtcNow;
            changed = true;
        }
        else if (_knockOnly.ContainsKey(key))
        {
            _knockOnly[key] = DateTime.UtcNow;
        }
        if (!changed) return;
        Security.Identity.Log($"PeerRegistry.OnRefusedInbound: {key[..8]} shown as pending");
        Emit();
    }

    private void DropRow(string key)
    {
        _discovered.TryRemove(key, out _);
        _knocked.TryRemove(key, out _);
        _knockOnly.TryRemove(key, out _);
    }

    /// The peer's advertisement has gone (an mDNS goodbye, or it dropped out
    /// of the browse set). An untrusted row leaves the list with it; a
    /// trusted one stays, as Offline.
    public void OnWithdrawn(string didHex)
    {
        var key = didHex.ToLowerInvariant();
        if (!_discovered.TryGetValue(key, out var peer)) return;
        if (peer.State == PeerState.Pending) DropRow(key);
        else if (!_connections.ContainsKey(key)) _unreachable.TryAdd(key, 0);
        Emit();
    }

    /// Age out knock-only rows: they have no advertisement whose withdrawal
    /// could remove them. Called from the discovery maintenance loop.
    public void ExpireKnocks(DateTime nowUtc)
    {
        var changed = false;
        foreach (var (key, at) in _knockOnly)
        {
            if (nowUtc - at <= KnockLifetime) continue;
            DropRow(key);
            changed = true;
        }
        if (changed) Emit();
    }

    /// The user has answered the question the badge was asking. Called from
    /// the Trust button, before the connect that follows it: that can take a
    /// while, and a badge still asking after you said yes is worse than one
    /// that clears a moment early.
    public void NoteTrusted(string didHex)
    {
        // A fresh click of Trust is a fresh allowance of pairing attempts.
        PairingAttempts.Reset(didHex.ToLowerInvariant());
        if (_knocked.TryRemove(didHex.ToLowerInvariant(), out _)) Emit();
    }

    /// The user says the code on this peer's row matches the other device.
    public void ConfirmPairing(string didHex)
    {
        if (_connections.TryGetValue(didHex.ToLowerInvariant(), out var pc)) pc.ConfirmPairing();
    }

    /// The user says it does not, or backed out.
    public void CancelPairing(string didHex)
    {
        if (_connections.TryGetValue(didHex.ToLowerInvariant(), out var pc)) pc.CancelPairing();
    }

    /// Whether any peer is showing a code this user has not answered: the
    /// state the tray badge reports, alongside a knock.
    public static bool NeedsAnswer(Peer p) =>
        (p.State == PeerState.Pending && p.Knocked)
        || (p.State == PeerState.Confirming && p.Pairing == PairPhase.AwaitingUser);

    private static Peer Connected(string hex, PeerConnection pc) =>
        pc.SyncAllowed
            ? new Peer(hex, pc.PeerName ?? "Peer", PeerState.Online, pc.PeerVersion)
            : new Peer(hex, pc.PeerName ?? "Peer", PeerState.Confirming, pc.PeerVersion,
                       PairingCode: pc.PairingCode, Pairing: pc.Pairing);

    /// Called by Discovery when a connect attempt has tried every address
    /// the peer advertised and failed: that is real evidence, so stop
    /// saying Looking.
    public void MarkUnreachable(string didHex)
    {
        var key = didHex.ToLowerInvariant();
        if (_connections.ContainsKey(key)) return;
        if (_unreachable.TryAdd(key, 0))
        {
            Security.Identity.Log($"PeerRegistry.MarkUnreachable: {key[..8]}");
            Emit();
        }
    }

    /// The state to display for a discovered, not-connected peer.
    private PeerState ResolveState(string key, Peer discovered)
    {
        if (discovered.State != PeerState.Looking) return discovered.State;
        if (_unreachable.ContainsKey(key)) return PeerState.Offline;
        if (_firstSeen.TryGetValue(key, out var seen) && DateTime.UtcNow - seen < LookingWindow)
            return PeerState.Looking;
        return PeerState.Offline;
    }

    public void Adopt(PeerConnection pc)
    {
        pc.OnRefused = OnRefusedInbound;
        pc.OnPairingChanged = Emit;
        pc.OnUntrusted = Forget;
        pc.OnItem = item =>
        {
            if (pc.PeerDid is not { } from) return;
            var fromHex = Convert.ToHexString(from).ToLowerInvariant();
            // Pause is both directions: a device you have paused neither
            // gets your copies nor changes your clipboard.
            if (ShouldSyncWith is { } gate && !gate(fromHex))
            {
                Security.Identity.Log($"Receive: not applying item from {fromHex[..8]} (paused)");
                return;
            }
            Security.Identity.Log($"Receive: applying item from {fromHex[..8]}");
            try { OnRemoteItem?.Invoke(item); }
            catch (Exception ex) { Security.Identity.Log($"OnRemoteItem error: {ex.Message}"); }
        };
        pc.OnReady = () =>
        {
            if (pc.PeerDid is not { } did) return;
            var hex = Convert.ToHexString(did).ToLowerInvariant();
            // A live link is the strongest evidence of reachability, and
            // settles anything the peer was waiting to be asked.
            _unreachable.TryRemove(hex, out _);
            _knocked.TryRemove(hex, out _);
            _knockOnly.TryRemove(hex, out _);
            while (true)
            {
                if (_connections.TryAdd(hex, pc)) break;
                if (!_connections.TryGetValue(hex, out var existing)) continue;
                if (ReferenceEquals(existing, pc)) break;
                // Simultaneous connect from both sides. Both ends must keep
                // the *same* connection, so tie-break deterministically:
                // keep the one where the lower-DID device is the TLS client.
                var keepClient = string.CompareOrdinal(_localDidHex, hex) < 0;
                if ((pc.Role == PeerRole.Client) == keepClient)
                {
                    if (_connections.TryUpdate(hex, pc, existing))
                    {
                        Security.Identity.Log($"PeerRegistry: replacing duplicate connection for {hex}");
                        existing.Close();
                        break;
                    }
                }
                else
                {
                    Security.Identity.Log($"PeerRegistry: dropping duplicate connection for {hex}");
                    pc.Close();
                    return;
                }
            }
            Emit();
        };
        pc.OnClose = () =>
        {
            if (pc.PeerDid is { } did)
            {
                var hex = Convert.ToHexString(did).ToLowerInvariant();
                // Only remove if this pc is still the registered connection —
                // a replaced duplicate must not evict its successor.
                _connections.TryRemove(new KeyValuePair<string, PeerConnection>(hex, pc));
            }
            Emit();
        };
    }

    public IReadOnlyList<Peer> GetAll()
    {
        var list = new List<Peer>();
        var connected = new HashSet<string>();
        foreach (var (hex, pc) in _connections)
        {
            list.Add(Connected(hex, pc));
            connected.Add(hex);
        }
        foreach (var (hex, peer) in _discovered)
        {
            if (!connected.Contains(hex))
                list.Add(peer with { State = ResolveState(hex, peer),
                                     Knocked = _knocked.ContainsKey(hex) });
        }
        return list;
    }

    /// Consulted for each peer before sending to it and before applying
    /// anything from it. Null means sync with everyone. Keeping the decision
    /// outside means the registry does not need to know what a pause is, and
    /// the global and per-peer cases both arrive through one predicate.
    public Func<string, bool>? ShouldSyncWith;

    /// The sender's cap on an item's size (Settings → Content), read at each
    /// broadcast. Null means the protocol's own limit.
    public Func<ulong>? MaxItemBytes;

    /// Drop the live connection to a peer, if any, and return it to the
    /// untrusted list. The caller has already removed it from the trust
    /// store, so it cannot reconnect until trusted again.
    public void Forget(string didHex)
    {
        var key = didHex.ToLowerInvariant();
        if (_connections.TryRemove(key, out var pc)) pc.Close();
        if (_discovered.TryGetValue(key, out var peer))
            _discovered[key] = peer with { State = PeerState.Pending };
        _firstSeen.TryRemove(key, out _);
        _unreachable.TryRemove(key, out _);
        Security.Identity.Log($"PeerRegistry: forgot {key[..Math.Min(8, key.Length)]}");
        Emit();
    }

    public void Broadcast(ClipboardItem item)
    {
        foreach (var (hex, pc) in _connections)
        {
            // Both branches log. A skip needs saying, or a user watches
            // nothing arrive with no way to tell a pause from a broken link;
            // and a send needs saying too, or the absence of a skip line is
            // indistinguishable from the item never reaching this method.
            if (!pc.SyncAllowed)
            {
                Security.Identity.Log($"Broadcast: not sending to {hex[..8]} (pairing not confirmed)");
                continue;
            }
            if (ShouldSyncWith is { } gate && !gate(hex))
            {
                Security.Identity.Log($"Broadcast: not sending to {hex[..8]} (paused)");
                continue;
            }
            Security.Identity.Log($"Broadcast: sending to {hex[..8]}");
            _ = pc.SendItemAsync(item, MaxItemBytes?.Invoke() ?? StreamPlanner.MaxItemBytes);
        }
    }

    private void Emit()
    {
        var list = new List<Peer>();
        var connected = new HashSet<string>();
        foreach (var (hex, pc) in _connections)
        {
            list.Add(Connected(hex, pc));
            connected.Add(hex);
        }
        foreach (var (hex, peer) in _discovered)
        {
            if (!connected.Contains(hex))
                list.Add(peer with { State = ResolveState(hex, peer),
                                     Knocked = _knocked.ContainsKey(hex) });
        }
        Security.Identity.Log($"PeerRegistry.Emit: {list.Count} peers, OnChange={OnChange is not null}");
        OnChange?.Invoke(list);
    }
}
