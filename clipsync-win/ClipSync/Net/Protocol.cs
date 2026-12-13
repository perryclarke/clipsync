using System;
using System.Collections.Generic;
using PeterO.Cbor;

namespace ClipSync.Net;

public enum MessageType : byte
{
    Hello = 1,
    ClipboardItem = 2,
    LargeItemOffer = 3,
    LargeItemAccept = 4,
    FileChunk = 5,
    FileEnd = 6,
    Ack = 7,
    Ping = 8,
    Pong = 9,
    ProtocolError = 10,
    // 3, 4, 7 and 10 are reserved and unimplemented; 128–131 were reserved
    // for an enrollment that was never built. See PROTOCOL.md.

    // Pairing, PROTOCOL.md §7.
    PairCommit = 200,
    PairNonce = 201,
    PairReveal = 202,
    PairConfirm = 203,
    PairCancel = 204,
}

public static class Codec
{
    public const int MaxFrameSize = 16 * 1024 * 1024;

    /// PROTOCOL.md §11. Carried in the Hello and the TXT record; a peer on
    /// any other value is not connected to.
    public const int ProtocolVersion = 1;

    public static bool HelloVersionSupported(CBORObject hello) =>
        hello.ContainsKey("v") && hello["v"].IsNumber
        && hello["v"].AsNumber().CanFitInInt32() && hello["v"].AsInt32() == ProtocolVersion;

    public static byte[] Frame(CBORObject body)
    {
        var bytes = body.EncodeToBytes(CBOREncodeOptions.Default);
        if (bytes.Length > MaxFrameSize) throw new InvalidOperationException("oversize");
        var len = (uint)bytes.Length;
        var outBuf = new byte[4 + bytes.Length];
        outBuf[0] = (byte)((len >> 24) & 0xff);
        outBuf[1] = (byte)((len >> 16) & 0xff);
        outBuf[2] = (byte)((len >> 8) & 0xff);
        outBuf[3] = (byte)(len & 0xff);
        Buffer.BlockCopy(bytes, 0, outBuf, 4, bytes.Length);
        return outBuf;
    }

    public static byte[] EncodeHello(byte[] did, string name, string[] caps, string ver, bool paired)
    {
        var o = CBORObject.NewMap();
        o.Add("t", (int)MessageType.Hello);
        o.Add("v", ProtocolVersion);
        o.Add("did", did);
        o.Add("name", name);
        var arr = CBORObject.NewArray();
        foreach (var c in caps) arr.Add(c);
        o.Add("caps", arr);
        o.Add("ver", ver);
        o.Add("paired", paired);
        return Frame(o);
    }

    /// PairCommit, PairNonce and PairReveal each carry one byte string;
    /// PairConfirm and PairCancel carry nothing.
    public static byte[] EncodePair(MessageType t, byte[]? value = null)
    {
        var o = CBORObject.NewMap();
        o.Add("t", (int)t);
        if (value is not null) o.Add(t == MessageType.PairCommit ? "commit" : "nonce", value);
        return Frame(o);
    }

    public static byte[]? DecodePairValue(CBORObject body, string key)
    {
        if (!body.ContainsKey(key) || body[key].Type != CBORType.ByteString) return null;
        var v = body[key].GetByteString();
        return v.Length == Pairing.NonceBytes ? v : null;
    }

    /// Whether the peer's Hello says it has confirmed us. Null if it does
    /// not say (a peer from before pairing existed).
    public static bool? DecodeHelloPaired(CBORObject body)
    {
        if (!body.ContainsKey("paired")) return null;
        return body["paired"].IsTrue;
    }

    public static byte[] EncodePing()
    {
        var o = CBORObject.NewMap();
        o.Add("t", (int)MessageType.Ping);
        return Frame(o);
    }

    public static byte[] EncodePong()
    {
        var o = CBORObject.NewMap();
        o.Add("t", (int)MessageType.Pong);
        return Frame(o);
    }

    public static byte[] EncodeClipboardItem(ClipboardItem item)
    {
        var o = CBORObject.NewMap();
        o.Add("t", (int)MessageType.ClipboardItem);
        o.Add("seq", item.Seq);
        o.Add("origin_did", item.OriginDid);
        o.Add("ts_ms", item.TsMs);
        var fms = CBORObject.NewArray();
        foreach (var f in item.Formats)
        {
            var fo = CBORObject.NewMap();
            fo.Add("mime", f.Mime);
            fo.Add("size", f.Size);
            if (f.Inline is { } inl) fo.Add("inline", inl);
            else if (f.StreamId is { } sid) fo.Add("stream_id", sid);
            fms.Add(fo);
        }
        o.Add("formats", fms);
        if (item.Hint is { } h) o.Add("hint", h);
        if (item.Sensitive) o.Add("sensitive", true);
        return Frame(o);
    }

    public static byte[] EncodeFileChunk(ulong streamId, ulong offset, ReadOnlySpan<byte> data)
    {
        var header = EncodeFileChunkHeader(streamId, offset, data.Length);
        var frame = new byte[header.Length + data.Length];
        header.CopyTo(frame, 0);
        data.CopyTo(frame.AsSpan(header.Length));
        return frame;
    }

    /// Everything of a FileChunk frame except the payload bytes: the length
    /// prefix, the map, and the header of the `data` byte string, which is
    /// deliberately the last entry. The caller writes this and then the
    /// payload straight from its own buffer, so a chunk is never copied to
    /// be framed. Going through CBORObject cost three copies of each
    /// megabyte.
    public static byte[] EncodeFileChunkHeader(ulong streamId, ulong offset, int dataLength)
    {
        if (dataLength < 0) throw new ArgumentOutOfRangeException(nameof(dataLength));
        var ms = new System.IO.MemoryStream(64);
        ms.Write(stackalloc byte[4]);                    // length, filled in below
        ms.WriteByte(0xA4);                              // map of 4
        WriteText(ms, "t"); WriteHead(ms, 0, (ulong)MessageType.FileChunk);
        WriteText(ms, "stream_id"); WriteHead(ms, 0, streamId);
        WriteText(ms, "offset"); WriteHead(ms, 0, offset);
        WriteText(ms, "data"); WriteHead(ms, 2, (ulong)dataLength);
        var header = ms.ToArray();
        var len = (long)header.Length - 4 + dataLength;
        if (len > MaxFrameSize) throw new InvalidOperationException("oversize");
        header[0] = (byte)(len >> 24); header[1] = (byte)(len >> 16);
        header[2] = (byte)(len >> 8); header[3] = (byte)len;
        return header;
    }

    private static void WriteText(System.IO.Stream s, string ascii)
    {
        WriteHead(s, 3, (ulong)ascii.Length);
        foreach (var c in ascii) s.WriteByte((byte)c);
    }

    /// A CBOR head: major type and argument, in the shortest form.
    private static void WriteHead(System.IO.Stream s, int major, ulong value)
    {
        var m = (byte)(major << 5);
        if (value < 24) { s.WriteByte((byte)(m | (byte)value)); return; }
        var size = value <= byte.MaxValue ? 1 : value <= ushort.MaxValue ? 2 : value <= uint.MaxValue ? 4 : 8;
        s.WriteByte((byte)(m | (size switch { 1 => 24, 2 => 25, 4 => 26, _ => 27 })));
        for (var shift = (size - 1) * 8; shift >= 0; shift -= 8) s.WriteByte((byte)(value >> shift));
    }

    public static byte[] EncodeFileEnd(ulong streamId, ulong totalSize, byte[] sha256)
    {
        var o = CBORObject.NewMap();
        o.Add("t", (int)MessageType.FileEnd);
        o.Add("stream_id", streamId);
        o.Add("total_size", totalSize);
        o.Add("sha256", sha256);
        return Frame(o);
    }

    public static (ulong StreamId, ulong Offset, byte[] Data)? DecodeFileChunk(CBORObject body)
    {
        if (TypeOf(body) != MessageType.FileChunk) return null;
        return (body["stream_id"].ToObject<ulong>(), body["offset"].ToObject<ulong>(), body["data"].GetByteString());
    }

    public static (ulong StreamId, ulong TotalSize, byte[] Sha256)? DecodeFileEnd(CBORObject body)
    {
        if (TypeOf(body) != MessageType.FileEnd) return null;
        return (body["stream_id"].ToObject<ulong>(), body["total_size"].ToObject<ulong>(), body["sha256"].GetByteString());
    }

    /// App version from a Hello; null if absent (a pre-0.7.1 peer).
    public static string? DecodeHelloVersion(CBORObject body) =>
        body.ContainsKey("ver") ? body["ver"].AsString() : null;

    /// Capabilities from a Hello; empty if absent.
    public static HashSet<string> DecodeHelloCaps(CBORObject body)
    {
        var caps = new HashSet<string>(StringComparer.Ordinal);
        if (body.ContainsKey("caps"))
            foreach (var c in body["caps"].Values) caps.Add(c.AsString());
        return caps;
    }

    /// Null for anything that is not a map with a small integer `t`, which
    /// callers ignore: an unknown type must not close the connection, and
    /// must not be mistaken for a known one by truncation.
    public static MessageType? TypeOf(CBORObject body)
    {
        if (body.Type != CBORType.Map || !body.ContainsKey("t")) return null;
        var t = body["t"];
        if (!t.IsNumber || !t.AsNumber().CanFitInInt32()) return null;
        var v = t.AsInt32();
        return v is >= 0 and <= 255 ? (MessageType)v : null;
    }

    public static ClipboardItem? DecodeClipboardItem(CBORObject body)
    {
        if (TypeOf(body) != MessageType.ClipboardItem) return null;
        var formats = new List<ClipFormat>();
        foreach (var fo in body["formats"].Values)
        {
            var mime = fo["mime"].AsString();
            var size = fo["size"].ToObject<ulong>();
            byte[]? inl = fo.ContainsKey("inline") ? fo["inline"].GetByteString() : null;
            ulong? sid = fo.ContainsKey("stream_id") ? fo["stream_id"].ToObject<ulong>() : null;
            formats.Add(new ClipFormat(mime, size, inl, sid));
        }
        return new ClipboardItem(
            body["seq"].ToObject<ulong>(),
            body["origin_did"].GetByteString(),
            body["ts_ms"].ToObject<ulong>(),
            formats,
            body.ContainsKey("hint") ? body["hint"].AsString() : null,
            body.ContainsKey("sensitive") && body["sensitive"].IsTrue);
    }
}
