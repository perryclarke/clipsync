using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace ClipSync.Net;

/// Where a connection stands on PROTOCOL.md §7 pairing.
public enum PairPhase
{
    /// Not pairing: either both sides have confirmed each other, or the
    /// link is not allowed to sync for another reason (see NeedsUpdate).
    None,
    /// Nonces are being exchanged; there is no code to show yet.
    Exchanging,
    /// The code is on screen and this user has not answered.
    AwaitingUser,
    /// This user confirmed; the other has not yet.
    AwaitingPeer,
    /// The peer is trusted here but unconfirmed, and runs a version with no
    /// pairing. It has to be updated before the two can be paired.
    NeedsUpdate,
}

/// The arithmetic of pairing (PROTOCOL.md §7), apart from the connection
/// that carries it so it can be tested against fixed vectors: the Mac
/// computes the same values in Swift, and a disagreement between the two
/// would show as codes that never match.
public static class Pairing
{
    public const int NonceBytes = 32;

    private static readonly byte[] CommitLabel = Encoding.ASCII.GetBytes("clipsync-pair-commit-v1");
    private static readonly byte[] CodeLabel = Encoding.ASCII.GetBytes("clipsync-pair-code-v1");

    /// The device whose did hex sorts lower commits first.
    public static bool IsCommitter(string localDidHex, string peerDidHex) =>
        string.CompareOrdinal(localDidHex, peerDidHex) < 0;

    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(NonceBytes);

    /// SHA-256(label ‖ committerNonce ‖ lowDid ‖ highDid).
    public static byte[] Commit(ReadOnlySpan<byte> committerNonce, ReadOnlySpan<byte> lowDid, ReadOnlySpan<byte> highDid)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(CommitLabel);
        h.AppendData(committerNonce);
        h.AppendData(lowDid);
        h.AppendData(highDid);
        return h.GetHashAndReset();
    }

    /// The six digits both users compare: the first four bytes of
    /// SHA-256(label ‖ lowDid ‖ highDid ‖ committerNonce ‖ responderNonce),
    /// big-endian, modulo 1,000,000, zero-padded.
    public static string Code(ReadOnlySpan<byte> lowDid, ReadOnlySpan<byte> highDid,
                              ReadOnlySpan<byte> committerNonce, ReadOnlySpan<byte> responderNonce)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(CodeLabel);
        h.AppendData(lowDid);
        h.AppendData(highDid);
        h.AppendData(committerNonce);
        h.AppendData(responderNonce);
        var d = h.GetHashAndReset();
        var n = ((uint)d[0] << 24) | ((uint)d[1] << 16) | ((uint)d[2] << 8) | d[3];
        return (n % 1_000_000).ToString("D6");
    }

    /// "483921" as it is shown: "483 921".
    public static string Display(string code) =>
        code.Length == 6 ? code[..3] + " " + code[3..] : code;

    public static bool SameBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        CryptographicOperations.FixedTimeEquals(a, b);
}

/// How many pairing exchanges a peer may start per click of Trust.
///
/// The code is six digits, so one exchange gives an impostor a one in a
/// million chance of a match. That only holds if it cannot simply try
/// again: an impostor that reconnected and re-ran the exchange until its
/// code happened to equal the one on the real device's screen would get
/// there eventually. So attempts are counted, and when they run out the
/// peer goes back to untrusted and needs a new click.
public static class PairingAttempts
{
    public const int Max = 3;
    private static readonly Dictionary<string, int> Used = new(StringComparer.Ordinal);

    public static bool TryBegin(string didHex)
    {
        lock (Used)
        {
            Used.TryGetValue(didHex, out var n);
            if (n >= Max) return false;
            Used[didHex] = n + 1;
            return true;
        }
    }

    public static void Reset(string didHex)
    {
        lock (Used) Used.Remove(didHex.ToLowerInvariant());
    }
}
