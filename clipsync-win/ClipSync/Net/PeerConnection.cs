using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using PeterO.Cbor;
using ClipSync.Security;

namespace ClipSync.Net;

public enum PeerRole { Client, Server }

/// Wraps a TcpClient in an mTLS SslStream with SPKI pinning, then reads
/// length-prefixed CBOR frames. Symmetric for both roles.
public sealed class PeerConnection
{
    public Action? OnReady;
    public Action<ClipboardItem>? OnItem;
    public Action? OnClose;
    /// The peer presented a certificate we do not trust, so the handshake was
    /// turned away. Carries its did, so the registry can show the device and
    /// offer a Trust button instead of letting it bounce off unseen.
    public Action<string>? OnRefused;
    /// Pairing moved on: a code appeared, the user or the peer confirmed, or
    /// the link became allowed to sync.
    public Action? OnPairingChanged;
    /// Pairing was cancelled, by either side or by running out of attempts.
    /// The peer has been removed from the trust store; carries its did.
    public Action<string>? OnUntrusted;

    /// Whether clipboard items may cross this link. False until both
    /// devices have confirmed each other (PROTOCOL.md §7): a connection to
    /// a peer that is trusted but not yet confirmed exists only so the
    /// pairing code can be exchanged.
    public bool SyncAllowed { get { lock (_pairLock) return _syncAllowed; } }
    public PairPhase Pairing { get { lock (_pairLock) return _phase; } }
    /// The six digits to show, once the exchange has produced them.
    public string? PairingCode { get { lock (_pairLock) return _code; } }

    private readonly object _pairLock = new();
    private bool _syncAllowed;
    private PairPhase _phase = PairPhase.None;
    private string? _code;
    private bool _committer;
    private byte[]? _myNonce, _peerCommit, _peerNonce;
    private bool _localConfirmed, _remoteConfirmed;

    public byte[]? PeerDid { get; private set; }
    public string? PeerName { get; private set; }
    /// App version the peer reported in its Hello; null from a peer too
    /// old to send one.
    public string? PeerVersion { get; private set; }
    /// Capabilities the peer advertised in its Hello. "stream" means it
    /// reassembles FileChunk/FileEnd; without it, formats over the inline
    /// limit are dropped rather than streamed (StreamPlanner).
    public IReadOnlySet<string> PeerCaps => _peerCaps;
    public bool PeerStreams => _peerCaps.Contains("stream");
    public PeerRole Role => _role;

    private readonly TcpClient _tcp;
    private readonly Identity _identity;
    private readonly TrustStore _trust;
    private readonly PeerRole _role;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// The authenticated byte stream: the SslStream in the product. Typed as
    /// Stream for the one test seam below.
    private Stream? _ssl;
    /// Set only by the test constructor: the peer did to assume, with the
    /// TLS handshake skipped. .NET cannot do TLS 1.3 on macOS, where the
    /// tests are also run, and everything above the handshake — framing,
    /// pairing, the sync gate — is the same either way.
    private readonly byte[]? _preverifiedPeerDid;
    private byte[]? _verifiedDid;
    private HashSet<string> _peerCaps = new(StringComparer.Ordinal);
    private DateTime _lastRx = DateTime.UtcNow;
    private volatile bool _closed;

    /// Per-connection stream_id source for formats we stream out.
    private ulong _nextStreamId = 1;
    /// Reassembly of streamed items the peer sends us. Only touched from
    /// the read loop (and the ping loop's stale check), so no lock beyond
    /// the assembler's own single-threaded contract is needed there.
    private readonly StreamAssembler _assembler = new();
    private readonly object _assemblerLock = new();

    /// Bumped by every SendItemAsync. An item waiting for the write lock, or
    /// part-way through streaming, checks it and stops when a newer item has
    /// been queued: the clipboard has moved on, and finishing the old
    /// transfer would only spend the link and then overwrite the newer item
    /// on the far side.
    private long _sendGeneration;

    public static readonly string[] LocalCaps = { "text", "image", "rich", "stream", "pair", "file" };

    /// One ping per 30 s is the only traffic an idle link carries, and the
    /// only keepalive: TCP keepalive on top of it was a second timer doing
    /// the same job. The timeout allows three to go missing. A 0.8 peer
    /// pings every 20 s and times out at 75 s, which these still satisfy.
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(100);
    /// How long one frame (at most 1 MiB) may take to be accepted by the
    /// socket before the peer is taken to be gone. Without it a peer that
    /// stopped reading — asleep, or off the network without a FIN — holds
    /// the write lock until TCP gives up, which on Linux is about a quarter
    /// of an hour, with every later item queued behind it.
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);

    public PeerConnection(TcpClient tcp, Identity identity, TrustStore trust, PeerRole role)
    {
        _tcp = tcp;
        _identity = identity;
        _trust = trust;
        _role = role;
    }

    internal PeerConnection(TcpClient tcp, Identity identity, TrustStore trust, PeerRole role,
                            byte[] preverifiedPeerDid)
        : this(tcp, identity, trust, role)
    {
        _preverifiedPeerDid = preverifiedPeerDid;
    }

    public void Start() => _ = RunAsync();

    public void Close()
    {
        _closed = true;
        try { _ssl?.Dispose(); } catch { }
        try { _tcp.Dispose(); } catch { }
    }

    private async Task RunAsync()
    {
        try
        {
            Identity.Log($"PeerConnection.Run: role={_role}, remote={_tcp.Client.RemoteEndPoint}");
            if (_preverifiedPeerDid is not null)
            {
                _ssl = _tcp.GetStream();
                _verifiedDid = _preverifiedPeerDid;
                PeerDid = _verifiedDid;
                await SendHelloAsync();
                _ = PingLoopAsync();
                await ReadLoopAsync();
                return;
            }

            var ssl = new SslStream(_tcp.GetStream(), leaveInnerStreamOpen: false,
                userCertificateValidationCallback: ValidatePeer);
            _ssl = ssl;

            using var handshakeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (_role == PeerRole.Client)
            {
                var opts = new SslClientAuthenticationOptions
                {
                    TargetHost = "clipsync",
                    ClientCertificates = new X509CertificateCollection { _identity.TlsCertificate },
                    EnabledSslProtocols = SslProtocols.Tls13,
                };
                await ssl.AuthenticateAsClientAsync(opts, handshakeCts.Token);
            }
            else
            {
                var opts = new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identity.TlsCertificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                };
                await ssl.AuthenticateAsServerAsync(opts, handshakeCts.Token);
            }

            // The pinned cert, not the (unauthenticated) Hello message, is
            // the source of truth for who we're talking to. Bind PeerDid
            // here, before any frame is read, so nothing keyed on it (the
            // registry, the per-peer mute) can ever see a self-asserted
            // value; the Hello's did is only checked for agreement below.
            if (ssl.RemoteCertificate is not { } remoteCert)
                throw new AuthenticationException("no peer certificate after handshake");
            var leaf = remoteCert as X509Certificate2 ?? new X509Certificate2(remoteCert);
            _verifiedDid = Identity.ComputeDid(leaf);
            PeerDid = _verifiedDid;

            Identity.Log($"PeerConnection: TLS handshake complete, role={_role}");
            await SendHelloAsync();
            _ = PingLoopAsync();
            await ReadLoopAsync();
        }
        catch (Exception ex)
        {
            Identity.Log($"PeerConnection error ({_role}): {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _closed = true;
            try { _ssl?.Dispose(); _tcp.Dispose(); } catch { }
            OnClose?.Invoke();
        }
    }

    private bool ValidatePeer(object? _, X509Certificate? cert, X509Chain? __, SslPolicyErrors ___)
    {
        if (cert is null)
        {
            Identity.Log("ValidatePeer: cert is null → reject");
            return false;
        }
        var leaf = cert is X509Certificate2 c2 ? c2 : new X509Certificate2(cert);
        var did = Identity.ComputeDid(leaf);
        var hex = Convert.ToHexString(did).ToLowerInvariant();
        var trusted = _trust.Contains(hex);
        Identity.Log($"ValidatePeer: peer did={hex}, trusted={trusted}");
        if (!trusted)
        {
            // Say what the refusal was about. The certificate parsed fine —
            // it just isn't one we have trusted — but what the peer sees is
            // a bare TLS alert, and macOS names it "bad certificate format",
            // which sends whoever reads that log hunting an encoding bug
            // that does not exist.
            Identity.Log($"ValidatePeer: certificate is well-formed but {hex[..8]} is not in the trust store");
            OnRefused?.Invoke(hex);
        }
        return trusted;
    }

    public async Task SendAsync(byte[] frame)
    {
        if (_ssl is null || _closed) return;
        await _writeLock.WaitAsync();
        try
        {
            await WriteFrameAsync(frame);
            await _ssl.FlushAsync();
        }
        catch { Close(); throw; }
        finally { _writeLock.Release(); }
    }

    /// One bounded write. Caller holds the write lock. A cancelled SslStream
    /// write leaves the stream unusable, so every caller closes on failure.
    private async Task WriteFrameAsync(ReadOnlyMemory<byte> bytes)
    {
        using var cts = new CancellationTokenSource(WriteTimeout);
        try { await _ssl!.WriteAsync(bytes, cts.Token); }
        catch (OperationCanceledException)
        {
            Identity.Log($"PeerConnection: write stalled for {WriteTimeout.TotalSeconds:F0} s ({_role}), closing");
            throw;
        }
    }

    /// Put a locally built (all-inline) item on the wire: small formats
    /// inline, large ones as FileChunk/FileEnd streams after the item
    /// frame, per StreamPlanner. The whole sequence goes out under the
    /// write lock so nothing interleaves with it. See PROTOCOL.md §6.5, §10.
    public Task SendItemAsync(ClipboardItem item) => SendItemAsync(item, StreamPlanner.MaxItemBytes);

    public async Task SendItemAsync(ClipboardItem item, ulong maxItemBytes)
    {
        if (_ssl is null || _closed) return;
        if (!SyncAllowed)
        {
            Identity.Log("PeerConnection: not sending, pairing with this peer is not confirmed");
            return;
        }
        var generation = Interlocked.Increment(ref _sendGeneration);

        await _writeLock.WaitAsync();
        try
        {
            if (_closed) return;
            if (Interlocked.Read(ref _sendGeneration) != generation)
            {
                Identity.Log("PeerConnection: item superseded while queued, not sending");
                return;
            }

            // Planned under the write lock, so stream ids go on the wire in
            // the order they were allocated.
            // File contents go only to a peer that will save them.
            if (!_peerCaps.Contains("file")) item = item.WithoutFiles();
            var plan = StreamPlanner.Plan(item, PeerStreams, () => _nextStreamId++, maxItemBytes);
            foreach (var d in plan.Dropped)
                Identity.Log($"PeerConnection: dropping {d.Mime} ({d.Size / (1024.0 * 1024.0):F1} MB): {d.Reason}");
            if (plan.WireItem is null)
            {
                Identity.Log("PeerConnection: nothing of the item fits, not sending");
                return;
            }

            await WriteFrameAsync(Codec.EncodeClipboardItem(plan.WireItem));
            foreach (var st in plan.Streams)
            {
                Identity.Log($"PeerConnection: streaming {st.Data.Length / (1024.0 * 1024.0):F1} MB as stream {st.StreamId}");
                for (var off = 0; off < st.Data.Length; off += StreamPlanner.ChunkBytes)
                {
                    if (Interlocked.Read(ref _sendGeneration) != generation)
                    {
                        Identity.Log($"PeerConnection: abandoning stream {st.StreamId}: a newer item is waiting");
                        await _ssl.FlushAsync();
                        return;
                    }
                    var n = Math.Min(StreamPlanner.ChunkBytes, st.Data.Length - off);
                    // Header and payload as two writes, so the payload goes
                    // from the item's own buffer to the socket uncopied.
                    await WriteFrameAsync(Codec.EncodeFileChunkHeader(st.StreamId, (ulong)off, n));
                    await WriteFrameAsync(st.Data.AsMemory(off, n));
                }
                await WriteFrameAsync(Codec.EncodeFileEnd(st.StreamId, (ulong)st.Data.Length, SHA256.HashData(st.Data)));
            }
            await _ssl.FlushAsync();
        }
        catch (Exception ex)
        {
            Identity.Log($"PeerConnection: send failed ({_role}): {ex.GetType().Name}");
            Close();
        }
        finally { _writeLock.Release(); }
    }

    private async Task SendHelloAsync()
    {
        await SendAsync(Codec.EncodeHello(_identity.Did, Environment.MachineName, LocalCaps,
            Identity.AppVersion, _trust.IsConfirmed(PeerHex)));
    }

    /// App-level keepalive: detects dead links (sleep, AP roam) that TCP
    /// alone can take many minutes to notice, so the registry stays
    /// accurate and the reconnect loop can kick in.
    private async Task PingLoopAsync()
    {
        try
        {
            while (!_closed)
            {
                await Task.Delay(PingInterval);
                if (_closed) return;
                lock (_assemblerLock)
                {
                    if (_assembler.DropStale(DateTime.UtcNow))
                        Identity.Log("PeerConnection: dropped a streamed item with no progress for 30 s");
                }
                if (DateTime.UtcNow - _lastRx > IdleTimeout)
                {
                    Identity.Log($"PeerConnection: keepalive timeout ({_role}), closing");
                    Close();
                    return;
                }
                // Never wait for the write lock here: this loop is what
                // notices a dead peer, and a write stuck on that peer is
                // what would be holding the lock. A write in progress is
                // traffic anyway, so the ping is simply skipped.
                if (!await _writeLock.WaitAsync(0)) continue;
                try
                {
                    await WriteFrameAsync(Codec.EncodePing());
                    await _ssl!.FlushAsync();
                }
                finally { _writeLock.Release(); }
            }
        }
        catch { Close(); }
    }

    private async Task ReadLoopAsync()
    {
        var header = new byte[4];
        while (_ssl is { } s)
        {
            await ReadExactAsync(s, header, 0, 4);
            var len = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (len < 0 || len > Codec.MaxFrameSize) throw new InvalidDataException("oversize");
            var body = new byte[len];
            await ReadExactAsync(s, body, 0, len);
            _lastRx = DateTime.UtcNow;
            var cbor = CBORObject.DecodeFromBytes(body);
            Handle(cbor);
        }
    }

    private static async Task ReadExactAsync(Stream s, byte[] buf, int off, int count)
    {
        while (count > 0)
        {
            var n = await s.ReadAsync(buf.AsMemory(off, count));
            if (n == 0) throw new EndOfStreamException();
            off += n; count -= n;
        }
    }

    private static string Clamp(string s) => s.Length <= 64 ? s : s[..64];

    private void Handle(CBORObject body)
    {
        var t = Codec.TypeOf(body);
        switch (t)
        {
            case MessageType.Hello:
                var claimed = body["did"].GetByteString();
                if (_verifiedDid is null || !claimed.SequenceEqual(_verifiedDid))
                    throw new InvalidDataException("hello DID does not match TLS certificate");
                // PROTOCOL.md §6.1: a peer speaking another protocol version
                // is not one whose frames we can interpret.
                if (!Codec.HelloVersionSupported(body))
                    throw new InvalidDataException("hello with an unsupported protocol version");
                PeerDid = _verifiedDid;
                PeerName = body.ContainsKey("name") ? Clamp(body["name"].AsString()) : null;
                _peerCaps = Codec.DecodeHelloCaps(body);
                PeerVersion = Codec.DecodeHelloVersion(body);
                Identity.Log($"Hello from: name={PeerName}, ver={PeerVersion ?? "?"}, did={Convert.ToHexString(PeerDid).ToLowerInvariant()}");
                BeginPairingIfNeeded(Codec.DecodeHelloPaired(body));
                OnReady?.Invoke();
                break;
            case MessageType.PairCommit:
            case MessageType.PairNonce:
            case MessageType.PairReveal:
            case MessageType.PairConfirm:
            case MessageType.PairCancel:
                HandlePairing(t.Value, body);
                break;
            case MessageType.ClipboardItem:
            case MessageType.FileChunk:
            case MessageType.FileEnd:
                // Nothing a peer sends is acted on until it is confirmed.
                if (!SyncAllowed)
                {
                    Identity.Log($"PeerConnection: ignoring {t} from an unconfirmed peer");
                    break;
                }
                HandleItemFrame(t.Value, body);
                break;
            case MessageType.Ping:
                _ = SendAsync(Codec.EncodePong());
                break;
            case MessageType.Pong:
                break;
        }
    }

    private string PeerHex => Convert.ToHexString(_verifiedDid!).ToLowerInvariant();

    // ---- pairing (PROTOCOL.md §7) -------------------------------------

    private void BeginPairingIfNeeded(bool? peerSaysPaired)
    {
        var hex = PeerHex;
        var localPaired = _trust.IsConfirmed(hex);
        var peerPairs = _peerCaps.Contains("pair");
        bool start;
        lock (_pairLock)
        {
            if (_phase != PairPhase.None || _syncAllowed) return;      // a repeated Hello changes nothing
            if (!peerPairs)
            {
                // A peer from before pairing existed. One already confirmed
                // (trusted under 0.8) keeps working; one that is not cannot
                // be paired until it is updated.
                _syncAllowed = localPaired;
                _phase = localPaired ? PairPhase.None : PairPhase.NeedsUpdate;
                start = false;
            }
            else if (localPaired && peerSaysPaired == true)
            {
                _syncAllowed = true;
                start = false;
            }
            else
            {
                _phase = PairPhase.Exchanging;
                _committer = Net.Pairing.IsCommitter(_identity.DidHex, hex);
                start = true;
            }
        }
        if (!start)
        {
            Identity.Log($"PeerConnection: {hex[..8]} sync allowed={SyncAllowed} phase={Pairing}");
            return;
        }
        if (!PairingAttempts.TryBegin(hex))
        {
            Identity.Log($"PeerConnection: {hex[..8]} used every pairing attempt, no longer trusted");
            Untrust(hex);
            throw new InvalidDataException("pairing attempts exhausted");
        }
        Identity.Log($"PeerConnection: pairing with {hex[..8]}, we {(_committer ? "commit" : "respond")}");
        if (_committer)
        {
            _myNonce = Net.Pairing.NewNonce();
            var (low, high) = OrderedDids();
            _ = SendAsync(Codec.EncodePair(MessageType.PairCommit, Net.Pairing.Commit(_myNonce, low, high)));
        }
    }

    private (byte[] Low, byte[] High) OrderedDids() =>
        Net.Pairing.IsCommitter(_identity.DidHex, PeerHex)
            ? (_identity.Did, _verifiedDid!) : (_verifiedDid!, _identity.Did);

    /// Any pairing frame that arrives out of turn closes the connection:
    /// the exchange is only sound if each step happens once, in order.
    private void HandlePairing(MessageType t, CBORObject body)
    {
        bool changed = false, complete = false;
        byte[]? reply = null;
        var (low, high) = OrderedDids();
        lock (_pairLock)
        {
            switch (t)
            {
                case MessageType.PairCommit:
                    if (_phase != PairPhase.Exchanging || _committer || _peerCommit is not null)
                        throw new InvalidDataException("unexpected PairCommit");
                    _peerCommit = Codec.DecodePairValue(body, "commit") ?? throw new InvalidDataException("bad PairCommit");
                    _myNonce = Net.Pairing.NewNonce();
                    reply = Codec.EncodePair(MessageType.PairNonce, _myNonce);
                    break;
                case MessageType.PairNonce:
                    if (_phase != PairPhase.Exchanging || !_committer || _myNonce is null || _peerNonce is not null)
                        throw new InvalidDataException("unexpected PairNonce");
                    _peerNonce = Codec.DecodePairValue(body, "nonce") ?? throw new InvalidDataException("bad PairNonce");
                    reply = Codec.EncodePair(MessageType.PairReveal, _myNonce);
                    _code = Net.Pairing.Code(low, high, _myNonce, _peerNonce);
                    _phase = PairPhase.AwaitingUser;
                    changed = true;
                    break;
                case MessageType.PairReveal:
                    if (_phase != PairPhase.Exchanging || _committer || _peerCommit is null || _myNonce is null)
                        throw new InvalidDataException("unexpected PairReveal");
                    _peerNonce = Codec.DecodePairValue(body, "nonce") ?? throw new InvalidDataException("bad PairReveal");
                    if (!Net.Pairing.SameBytes(Net.Pairing.Commit(_peerNonce, low, high), _peerCommit))
                        throw new InvalidDataException("PairReveal does not match its commitment");
                    _code = Net.Pairing.Code(low, high, _peerNonce, _myNonce);
                    _phase = PairPhase.AwaitingUser;
                    changed = true;
                    break;
                case MessageType.PairConfirm:
                    if (_code is null || _remoteConfirmed) throw new InvalidDataException("unexpected PairConfirm");
                    _remoteConfirmed = true;
                    complete = _localConfirmed;
                    break;
                case MessageType.PairCancel:
                    break;
            }
        }
        if (t == MessageType.PairCancel)
        {
            Identity.Log($"PeerConnection: {PeerHex[..8]} cancelled pairing");
            Untrust(PeerHex);
            throw new InvalidDataException("pairing cancelled by peer");
        }
        if (reply is not null) _ = SendAsync(reply);
        if (complete) CompletePairing();
        else if (changed)
        {
            Identity.Log($"PeerConnection: pairing code ready for {PeerHex[..8]}");
            OnPairingChanged?.Invoke();
        }
    }

    /// The user says the code matches the one on the other device.
    public void ConfirmPairing()
    {
        bool complete;
        lock (_pairLock)
        {
            if (_phase != PairPhase.AwaitingUser || _localConfirmed) return;
            _localConfirmed = true;
            _phase = PairPhase.AwaitingPeer;
            complete = _remoteConfirmed;
        }
        Identity.Log($"PeerConnection: pairing confirmed here for {PeerHex[..8]}");
        _ = SendAsync(Codec.EncodePair(MessageType.PairConfirm));
        if (complete) CompletePairing();
        else OnPairingChanged?.Invoke();
    }

    /// The user says the codes differ, or changed their mind.
    public void CancelPairing()
    {
        if (_verifiedDid is null) return;
        var hex = PeerHex;
        Identity.Log($"PeerConnection: pairing cancelled here for {hex[..8]}");
        Untrust(hex);
        _ = SendAsync(Codec.EncodePair(MessageType.PairCancel)).ContinueWith(_ => Close());
    }

    private void CompletePairing()
    {
        var hex = PeerHex;
        _trust.Confirm(hex);
        lock (_pairLock)
        {
            _syncAllowed = true;
            _phase = PairPhase.None;
            _code = null;
        }
        PairingAttempts.Reset(hex);
        Identity.Log($"PeerConnection: paired with {hex[..8]}");
        OnPairingChanged?.Invoke();
    }

    private void Untrust(string hex)
    {
        _trust.Remove(hex);
        lock (_pairLock) { _syncAllowed = false; _phase = PairPhase.None; _code = null; }
        OnUntrusted?.Invoke(hex);
    }

    private void HandleItemFrame(MessageType t, CBORObject body)
    {
        switch (t)
        {
            case MessageType.ClipboardItem:
                var item = Codec.DecodeClipboardItem(body);
                if (item is null) break;
                if (!StreamAssembler.NeedsAssembly(item)) { OnItem?.Invoke(item); break; }
                lock (_assemblerLock)
                {
                    var r = _assembler.Park(item, DateTime.UtcNow);
                    if (r.Reason is { } why) Identity.Log($"PeerConnection: park streamed item: {r.Outcome} ({why})");
                }
                break;
            case MessageType.FileChunk:
                if (Codec.DecodeFileChunk(body) is { } ch)
                {
                    ClipboardItem? done = null;
                    lock (_assemblerLock)
                    {
                        var r = _assembler.Chunk(ch.StreamId, ch.Offset, ch.Data, DateTime.UtcNow);
                        if (r.Outcome != StreamOutcome.Ok) Identity.Log($"PeerConnection: chunk: {r.Outcome} ({r.Reason})");
                        done = _assembler.TakeCompleted();
                    }
                    if (done is not null) OnItem?.Invoke(done);
                }
                break;
            case MessageType.FileEnd:
                if (Codec.DecodeFileEnd(body) is { } end)
                {
                    ClipboardItem? done = null;
                    lock (_assemblerLock)
                    {
                        var r = _assembler.End(end.StreamId, end.TotalSize, end.Sha256, DateTime.UtcNow);
                        if (r.Outcome != StreamOutcome.Ok) Identity.Log($"PeerConnection: end: {r.Outcome} ({r.Reason})");
                        done = _assembler.TakeCompleted();
                    }
                    if (done is not null)
                    {
                        Identity.Log($"PeerConnection: streamed item complete ({done.Formats.Count} formats)");
                        OnItem?.Invoke(done);
                    }
                }
                break;
        }
    }
}
