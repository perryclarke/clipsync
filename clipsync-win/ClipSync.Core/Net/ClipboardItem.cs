using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace ClipSync.Net;

// Wire-level item types, mirroring PROTOCOL.md §6.2. They live in Core so
// the pure send/receive planning around them (StreamPlanner,
// StreamAssembler) can be unit-tested; the CBOR codec stays in the app.

public sealed record ClipFormat(string Mime, ulong Size, byte[]? Inline, ulong? StreamId);

public sealed record ClipboardItem(
    ulong Seq,
    byte[] OriginDid,
    ulong TsMs,
    List<ClipFormat> Formats,
    string? Hint)
{
    /// <summary>Canonical hash used for loop suppression. Must match
    /// the macOS implementation byte-for-byte.</summary>
    public byte[] CanonicalHash()
    {
        // Fed to the hash piece by piece: assembling the input first held
        // two more copies of the whole item for the length of the call.
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sorted = new List<ClipFormat>(Formats);
        sorted.Sort((a, b) => string.CompareOrdinal(a.Mime, b.Mime));
        ReadOnlySpan<byte> zero = stackalloc byte[] { 0 };
        ReadOnlySpan<byte> ff = stackalloc byte[] { 0xff };
        foreach (var f in sorted)
        {
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(f.Mime));
            sha.AppendData(zero);
            if (f.Inline is { } inl) sha.AppendData(inl);
            sha.AppendData(ff);
        }
        return sha.GetHashAndReset();
    }
}

