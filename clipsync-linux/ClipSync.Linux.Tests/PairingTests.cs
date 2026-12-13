using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using ClipSync.Net;
using ClipSync.Platform.Backends;
using ClipSync.Security;
using Xunit;

namespace ClipSync.Linux.Tests;

public class PairingMathTests
{
    private static byte[] Fill(byte b) => Enumerable.Repeat(b, 32).ToArray();

    /// Fixed vectors, repeated in the Mac suite (PairingTests.swift). If the
    /// two implementations ever disagree, the codes two users compare would
    /// never match, and nothing but these tests would say why.
    [Fact]
    public void CommitAndCodeMatchTheSharedVectors()
    {
        var low = Fill(0x11); var high = Fill(0x22);
        var nc = Fill(0xAA); var nr = Fill(0xBB);
        Assert.Equal(PairingVectors.Commit, Convert.ToHexString(Pairing.Commit(nc, low, high)).ToLowerInvariant());
        Assert.Equal(PairingVectors.Code, Pairing.Code(low, high, nc, nr));
    }

    [Fact]
    public void CodeIsSixDigitsAndDisplaysInTwoGroups()
    {
        var code = Pairing.Code(Fill(1), Fill(2), Fill(3), Fill(4));
        Assert.Matches("^[0-9]{6}$", code);
        Assert.Equal("483 921", Pairing.Display("483921"));
    }

    [Fact]
    public void TheLowerDidCommits()
    {
        Assert.True(Pairing.IsCommitter("0a", "0b"));
        Assert.False(Pairing.IsCommitter("0b", "0a"));
    }

    [Fact]
    public void AttemptsRunOutAndAFreshTrustRestoresThem()
    {
        var did = Guid.NewGuid().ToString("n");
        for (var i = 0; i < PairingAttempts.Max; i++) Assert.True(PairingAttempts.TryBegin(did));
        Assert.False(PairingAttempts.TryBegin(did));
        PairingAttempts.Reset(did);
        Assert.True(PairingAttempts.TryBegin(did));
    }
}

/// Two real PeerConnections over a loopback socket, each with its own
/// identity and trust store: the pairing exchange end to end, and the rule
/// that nothing syncs until both users have confirmed. The TLS handshake is
/// skipped through PeerConnection's test constructor, because .NET has no
/// TLS 1.3 on macOS; each side is told the other's did, as the handshake
/// would have established.
public class PairingLoopbackTests : IDisposable
{
    private sealed class Side : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "clipsync-pair-" + Guid.NewGuid().ToString("n"));
        public readonly Identity Identity;
        public readonly TrustStore Trust;
        public PeerConnection? Conn;
        public readonly List<ClipboardItem> Items = new();
        public readonly SemaphoreSlim Changed = new(0);
        public string? Untrusted;

        public Side()
        {
            var store = new FilePermissionStore(Dir);
            // LoadOrCreate also sets Identity.Current; each connection is
            // handed its own identity explicitly, so that does not matter.
            Identity = Identity.LoadOrCreate(store);
            Trust = TrustStore.Load(store);
        }

        public void Attach(TcpClient tcp, PeerRole role, byte[] peerDid)
        {
            Conn = new PeerConnection(tcp, Identity, Trust, role, peerDid)
            {
                OnItem = i => { lock (Items) Items.Add(i); Changed.Release(); },
                OnPairingChanged = () => Changed.Release(),
                OnReady = () => Changed.Release(),
                OnUntrusted = hex => { Untrusted = hex; Changed.Release(); },
                OnClose = () => Changed.Release(),
            };
            Conn.Start();
        }

        public async Task Until(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("timed out waiting for: " + what);
                await Changed.WaitAsync(TimeSpan.FromMilliseconds(100));
            }
        }

        public void Dispose()
        {
            Conn?.Close();
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    private readonly Side _a = new(), _b = new();

    public void Dispose() { _a.Dispose(); _b.Dispose(); }

    private async Task Connect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        _b.Attach(await accept, PeerRole.Server, _a.Identity.Did);
        _a.Attach(client, PeerRole.Client, _b.Identity.Did);
        listener.Stop();
    }

    private static ClipboardItem Text(Identity from, string s) => new(1, from.Did, 0,
        new List<ClipFormat> { new("text/plain;charset=utf-8", (ulong)s.Length, System.Text.Encoding.UTF8.GetBytes(s), null) },
        null);

    [Fact]
    public async Task BothSeeTheSameCodeAndNothingSyncsUntilBothConfirm()
    {
        _a.Trust.Add(_b.Identity.DidHex, "B");
        _b.Trust.Add(_a.Identity.DidHex, "A");
        PairingAttempts.Reset(_a.Identity.DidHex); PairingAttempts.Reset(_b.Identity.DidHex);
        await Connect();

        await _a.Until(() => _a.Conn!.PairingCode is not null, "A's code");
        await _b.Until(() => _b.Conn!.PairingCode is not null, "B's code");
        Assert.Equal(_a.Conn!.PairingCode, _b.Conn!.PairingCode);
        Assert.Equal(PairPhase.AwaitingUser, _a.Conn.Pairing);
        Assert.False(_a.Conn.SyncAllowed);

        // An item sent before confirmation goes nowhere.
        await _a.Conn.SendItemAsync(Text(_a.Identity, "too early"));

        _a.Conn.ConfirmPairing();
        await _a.Until(() => _a.Conn.Pairing == PairPhase.AwaitingPeer, "A waiting on B");
        Assert.False(_a.Conn.SyncAllowed);
        Assert.False(_a.Trust.IsConfirmed(_b.Identity.DidHex), "one confirmation is not a pairing");

        _b.Conn.ConfirmPairing();
        await _a.Until(() => _a.Conn.SyncAllowed, "A paired");
        await _b.Until(() => _b.Conn.SyncAllowed, "B paired");
        Assert.True(_a.Trust.IsConfirmed(_b.Identity.DidHex));
        Assert.True(_b.Trust.IsConfirmed(_a.Identity.DidHex));

        await _a.Conn.SendItemAsync(Text(_a.Identity, "hello"));
        await _b.Until(() => _b.Items.Count == 1, "B's item");
        Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(_b.Items[0].Formats[0].Inline!));
    }

    [Fact]
    public async Task DevicesAlreadyConfirmedSyncWithoutACode()
    {
        _a.Trust.Add(_b.Identity.DidHex, "B"); _a.Trust.Confirm(_b.Identity.DidHex);
        _b.Trust.Add(_a.Identity.DidHex, "A"); _b.Trust.Confirm(_a.Identity.DidHex);
        await Connect();

        await _a.Until(() => _a.Conn!.SyncAllowed, "A allowed");
        await _b.Until(() => _b.Conn!.SyncAllowed, "B allowed");
        Assert.Null(_a.Conn!.PairingCode);

        await _b.Conn!.SendItemAsync(Text(_b.Identity, "back"));
        await _a.Until(() => _a.Items.Count == 1, "A's item");
    }

    /// One side forgot the other and trusted it again: the side that still
    /// has it confirmed must go through the code again too.
    [Fact]
    public async Task ASideThatLostItsConfirmationMakesBothPairAgain()
    {
        _a.Trust.Add(_b.Identity.DidHex, "B"); _a.Trust.Confirm(_b.Identity.DidHex);
        _b.Trust.Add(_a.Identity.DidHex, "A");
        PairingAttempts.Reset(_a.Identity.DidHex); PairingAttempts.Reset(_b.Identity.DidHex);
        await Connect();

        await _a.Until(() => _a.Conn!.PairingCode is not null, "A's code");
        Assert.False(_a.Conn!.SyncAllowed);
        await _b.Until(() => _b.Conn!.PairingCode is not null, "B's code");
        Assert.Equal(_a.Conn.PairingCode, _b.Conn!.PairingCode);
    }

    [Fact]
    public async Task CancellingUntrustsOnBothSides()
    {
        _a.Trust.Add(_b.Identity.DidHex, "B");
        _b.Trust.Add(_a.Identity.DidHex, "A");
        PairingAttempts.Reset(_a.Identity.DidHex); PairingAttempts.Reset(_b.Identity.DidHex);
        await Connect();
        await _a.Until(() => _a.Conn!.PairingCode is not null, "A's code");
        await _b.Until(() => _b.Conn!.PairingCode is not null, "B's code");

        _a.Conn!.CancelPairing();

        await _b.Until(() => _b.Untrusted is not null, "B told");
        Assert.False(_a.Trust.Contains(_b.Identity.DidHex));
        Assert.False(_b.Trust.Contains(_a.Identity.DidHex));
    }
}
