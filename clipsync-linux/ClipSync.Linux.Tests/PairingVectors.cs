namespace ClipSync.Linux.Tests;

/// low did = 32 × 0x11, high did = 32 × 0x22, committer nonce = 32 × 0xAA,
/// responder nonce = 32 × 0xBB. The same constants are in
/// clipsync-mac/Tests/ClipSyncTests/PairingTests.swift.
internal static class PairingVectors
{
    public const string Commit = "956fcc4d487b9128e5de99506cdfef138bd68826a53006fdc51520a402f780b2";
    public const string Code = "636710";
}
