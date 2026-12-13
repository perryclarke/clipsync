using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipSync.Net;
using ClipSync.Platform.Backends;
using ClipSync.Security;
using Xunit;

namespace ClipSync.Linux.Tests;

/// The .NET half of a cross-language check: this connection talks to the
/// Mac's Swift PeerConnection over a real socket, pairs with it, and trades
/// an item with a streamed format in each direction. It is the one test
/// that would catch the two implementations disagreeing about a frame.
///
/// Opt-in, because it needs its other half running:
///
///   export CLIPSYNC_INTEROP_DIR=$(mktemp -d) CLIPSYNC_INTEROP_SWIFT_DID=<64 hex>
///   dotnet test clipsync-linux/ClipSync.Linux.Tests --filter Interop &
///   swift test --package-path clipsync-mac --filter Interop
///
/// Both use the handshake-skipping test constructors, so this covers
/// everything above TLS and nothing of TLS itself. Each side writes the
/// pairing code it computed into the directory; they must be equal.
public class InteropTests
{
    public static byte[] Payload(int n)
    {
        var b = new byte[n];
        for (var i = 0; i < n; i++) b[i] = (byte)(i * 7 + 3);
        return b;
    }

    [Fact]
    public async Task PairsAndSyncsWithTheSwiftConnection()
    {
        var dir = Environment.GetEnvironmentVariable("CLIPSYNC_INTEROP_DIR");
        var swiftDidHex = Environment.GetEnvironmentVariable("CLIPSYNC_INTEROP_SWIFT_DID");
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(swiftDidHex)) return;   // not asked for

        var storeDir = Path.Combine(dir, "dotnet-store");
        var store = new FilePermissionStore(storeDir);
        var identity = Identity.LoadOrCreate(store);
        var trust = TrustStore.Load(store);
        trust.Add(swiftDidHex, "swift");
        PairingAttempts.Reset(swiftDidHex);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        File.WriteAllText(Path.Combine(dir, "dotnet.info.tmp"), $"{port}\n{identity.DidHex}\n");
        File.Move(Path.Combine(dir, "dotnet.info.tmp"), Path.Combine(dir, "dotnet.info"));

        using var accepted = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var tcp = await listener.AcceptTcpClientAsync(accepted.Token);
        listener.Stop();

        var changed = new SemaphoreSlim(0);
        var items = new List<ClipboardItem>();
        var pc = new PeerConnection(tcp, identity, trust, PeerRole.Server, Convert.FromHexString(swiftDidHex))
        {
            OnItem = i => { lock (items) items.Add(i); changed.Release(); },
            OnPairingChanged = () => changed.Release(),
            OnReady = () => changed.Release(),
            OnClose = () => changed.Release(),
        };
        pc.Start();

        async Task Until(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("timed out waiting for: " + what);
                await changed.WaitAsync(TimeSpan.FromMilliseconds(100));
            }
        }

        await Until(() => pc.PairingCode is not null, "a pairing code");
        File.WriteAllText(Path.Combine(dir, "dotnet.code"), pc.PairingCode);
        pc.ConfirmPairing();
        await Until(() => pc.SyncAllowed, "the Swift side to confirm");
        Assert.True(trust.IsConfirmed(swiftDidHex));

        var png = Payload(300_000);
        await pc.SendItemAsync(new ClipboardItem(7, identity.Did, 1, new List<ClipFormat>
        {
            new("text/plain;charset=utf-8", 11, Encoding.UTF8.GetBytes("from dotnet"), null),
            new("image/png", (ulong)png.Length, png, null),
        }, null, Sensitive: true));

        await Until(() => items.Count == 1, "the Swift item");
        var got = items[0];
        Assert.Equal("from swift", Encoding.UTF8.GetString(got.Formats.Single(f => f.Mime.StartsWith("text/plain")).Inline!));
        Assert.Equal(Payload(200_000), got.Formats.Single(f => f.Mime == "image/png").Inline);
        Assert.True(got.Sensitive, "the sensitive flag crossed");
        Assert.Null(got.Hint);

        // Give the Swift side time to read what we sent before the socket goes.
        await Task.Delay(1500);
        pc.Close();
    }
}
