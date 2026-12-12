using System;
using System.Collections.Generic;
using System.Linq;
using ClipSync.Net;
using PeterO.Cbor;
using Xunit;

namespace ClipSync.Linux.Tests;

/// The protocol layer is linked from clipsync-win, which cannot be built
/// here; these are the tests of it that can run on any machine.
public class ChunkFramingTests
{
    /// The hand-written chunk header must be exactly what a CBOR decoder
    /// reads as a FileChunk: it replaced an encoding through CBORObject, and
    /// the Mac and older peers decode it with a general-purpose decoder.
    [Theory]
    [InlineData(1UL, 0UL, 0)]
    [InlineData(23UL, 24UL, 23)]
    [InlineData(255UL, 256UL, 255)]
    [InlineData(65536UL, 104857599UL, 65536)]
    [InlineData(4294967296UL, 4294967295UL, 1048576)]
    public void HeaderPlusPayloadDecodesAsTheChunk(ulong streamId, ulong offset, int length)
    {
        var data = new byte[length];
        new Random(7).NextBytes(data);

        var frame = Codec.EncodeFileChunk(streamId, offset, data);

        var declared = (frame[0] << 24) | (frame[1] << 16) | (frame[2] << 8) | frame[3];
        Assert.Equal(frame.Length - 4, declared);
        var body = CBORObject.DecodeFromBytes(frame.AsSpan(4).ToArray());
        var chunk = Codec.DecodeFileChunk(body);
        Assert.NotNull(chunk);
        Assert.Equal(streamId, chunk!.Value.StreamId);
        Assert.Equal(offset, chunk.Value.Offset);
        Assert.Equal(data, chunk.Value.Data);
    }

    [Fact]
    public void HeaderAloneIsTheFrameMinusItsPayload()
    {
        var data = new byte[1000];
        var whole = Codec.EncodeFileChunk(9, 4096, data);
        var header = Codec.EncodeFileChunkHeader(9, 4096, data.Length);
        Assert.Equal(whole.AsSpan(0, whole.Length - data.Length).ToArray(), header);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(0, false)]
    public void HelloVersionIsChecked(int v, bool ok)
    {
        var hello = CBORObject.NewMap().Add("t", 1).Add("v", v);
        Assert.Equal(ok, Codec.HelloVersionSupported(hello));
    }

    [Fact]
    public void HelloWithoutAVersionIsRefused()
        => Assert.False(Codec.HelloVersionSupported(CBORObject.NewMap().Add("t", 1)));

    /// The hash is the loop-suppression key shared with the Mac, so the
    /// rewrite that stopped it copying the item must not change its value.
    [Fact]
    public void CanonicalHashIsUnchangedByTheStreamingRewrite()
    {
        var item = new ClipboardItem(1, new byte[32], 0, new List<ClipFormat>
        {
            new("text/plain;charset=utf-8", 5, "hello"u8.ToArray(), null),
            new("image/png", 3, new byte[] { 1, 2, 3 }, null),
        }, null);

        // image/png sorts first: mime, 0x00, bytes, 0xff for each.
        var expected = System.Security.Cryptography.SHA256.HashData(
            "image/png"u8.ToArray().Concat(new byte[] { 0, 1, 2, 3, 0xff })
                .Concat("text/plain;charset=utf-8"u8.ToArray()).Concat(new byte[] { 0 })
                .Concat("hello"u8.ToArray()).Concat(new byte[] { 0xff }).ToArray());

        Assert.Equal(expected, item.CanonicalHash());
    }
}

/// Untrusted rows are created by whoever is on the network, so they are
/// bounded and they go away.
public class PeerRegistryBoundsTests
{
    private static string Did(int n) => n.ToString("x64");

    private static (PeerRegistry, Func<IReadOnlyList<Peer>>) Make()
    {
        var r = new PeerRegistry(Did(0));
        IReadOnlyList<Peer> last = Array.Empty<Peer>();
        r.OnChange = l => last = l;
        return (r, () => last);
    }

    [Fact]
    public void KnockOnlyRowsAreCappedAndTheNewestIsShown()
    {
        var (r, last) = Make();
        for (var i = 1; i <= PeerRegistry.MaxKnockOnly + 5; i++) r.OnRefusedInbound(Did(i));
        Assert.Equal(PeerRegistry.MaxKnockOnly, last().Count);
        Assert.Contains(last(), p => p.DidHex == Did(PeerRegistry.MaxKnockOnly + 5));
    }

    [Fact]
    public void AdvertisedUntrustedRowsAreCapped()
    {
        var (r, last) = Make();
        for (var i = 1; i <= 100; i++) r.OnDiscovered(Did(i), "x", trusted: false);
        Assert.Equal(PeerRegistry.MaxPending + PeerRegistry.MaxKnockOnly, last().Count);
    }

    [Fact]
    public void AnUntrustedRowLeavesWithItsAdvertisement()
    {
        var (r, last) = Make();
        r.OnDiscovered(Did(1), "a", trusted: false);
        r.OnDiscovered(Did(2), "b", trusted: false);
        r.OnWithdrawn(Did(1));
        Assert.Equal(new[] { Did(2) }, last().Select(p => p.DidHex));
    }

    [Fact]
    public void ATrustedPeerThatWithdrawsStaysAsOffline()
    {
        var (r, last) = Make();
        r.OnDiscovered(Did(1), "a", trusted: true);
        r.OnWithdrawn(Did(1));
        Assert.Equal(PeerState.Offline, Assert.Single(last()).State);
    }

    [Fact]
    public void AKnockOnlyRowAgesOut()
    {
        var (r, last) = Make();
        r.OnRefusedInbound(Did(1));
        r.ExpireKnocks(DateTime.UtcNow.AddMinutes(1));
        Assert.Single(last());
        r.ExpireKnocks(DateTime.UtcNow + PeerRegistry.KnockLifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(last());
    }

    [Fact]
    public void SeeingTheSamePeerAgainDoesNotRedraw()
    {
        var r = new PeerRegistry(Did(0));
        var emits = 0;
        r.OnChange = _ => emits++;
        r.OnDiscovered(Did(1), "a", trusted: false);
        r.OnDiscovered(Did(1), "a", trusted: false);
        Assert.Equal(1, emits);
    }

    [Fact]
    public void AnOverlongAdvertisedNameIsClamped()
    {
        var (r, last) = Make();
        r.OnDiscovered(Did(1), new string('n', 500), trusted: false);
        Assert.Equal(64, Assert.Single(last()).Name.Length);
    }
}
