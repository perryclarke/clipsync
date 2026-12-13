# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

Three implementations of one application: a LAN-only, end-to-end encrypted
clipboard sync tool for macOS 15+ (`clipsync-mac/`, Swift 6 / SwiftUI
`MenuBarExtra`), Windows 11 (`clipsync-win/`, .NET 10 / WinUI 3 tray app),
and Ubuntu 26.04+ (`clipsync-linux/`, .NET 10 daemon with a
StatusNotifierItem tray).

The mac and Windows halves share no code — they interoperate only by
conforming to `PROTOCOL.md` and a shared on-disk settings JSON schema.
`clipsync-linux` is the exception: it *links* the portable protocol sources
straight out of `clipsync-win` (see below), so that tree must not be edited
to accommodate Linux.

`PROTOCOL.md` is the source of truth for the wire format and state machines.
Change it *first*, then both implementations. It was rewritten for 1.0 to
describe what the clients do; keep it that way. `HANDOFF.md` is a running log
of design decisions and per-platform verification status.

## Building and testing

What builds depends on the machine. `clipsync-win` targets a Windows-only
TFM (`net10.0-windows10.0.26100.0`) and its XAML compiler runs only on
Windows, so off Windows the app itself never builds. Say plainly what was
and was not compiled rather than claiming a change is verified.

Off Windows, with a .NET 10 SDK, two things still catch most C# mistakes:

```bash
# ClipSync.Core and its tests compile anywhere (eight tests that exercise
# Windows paths and Win32 fail off Windows; that is their baseline)
dotnet build clipsync-win/ClipSync.Tests/ClipSync.Tests.csproj -p:EnableWindowsTargeting=true
# the Linux project links PeerConnection, PeerRegistry, Protocol and Core,
# and builds and tests on macOS as well as Linux
dotnet test clipsync-linux/ClipSync.Linux.Tests/ClipSync.Linux.Tests.csproj
```

`InteropTests` (one in each suite, opt-in) runs the Swift `PeerConnection`
against the C# one over a real socket: pairing in both roles and a streamed
item each way. Run it after touching the codec or the pairing exchange; the
header comment in `InteropTests.cs` has the commands.

The Windows app's non-XAML sources (`Net/`, `Security/`, `Clipboard/`) can be
type-checked against the real WinRT projections by compiling them into a
throwaway library project with `EnableWindowsTargeting` and a stub `App`
class; see the 2026-12-12 handoff.

**macOS** (needs Xcode's toolchain; Command Line Tools swift often can't read
the manifest):

```bash
swift build --package-path clipsync-mac                 # or -c release
swift test  --package-path clipsync-mac                 # full suite
swift test  --package-path clipsync-mac --filter StreamPlannerTests
CLIPSYNC_TLS_LOOPBACK=1 swift test --package-path clipsync-mac --filter StreamLoopback
clipsync-mac/build-dmg.sh                               # → dist/ClipSync.dmg
```

`StreamLoopbackTests` and `PeerCertBindingTests` are opt-in behind
`CLIPSYNC_TLS_LOOPBACK=1` — they need keychain access and loopback
networking, so they are skipped in a plain `swift test`.

**Windows:**

```powershell
dotnet build clipsync-win/ClipSync/ClipSync.csproj -c Release
dotnet test  clipsync-win/ClipSync.Tests/ClipSync.Tests.csproj
dotnet test  clipsync-win/ClipSync.Tests/ClipSync.Tests.csproj --filter FullyQualifiedName~StreamPlanner
.\clipsync-win\build-msi.ps1 -Arch x64        # -arm64, -SkipSign; → dist/ClipSync.msi
```

**Linux** (the one that builds here):

```bash
dotnet build clipsync-linux
dotnet test  clipsync-linux/ClipSync.Linux.Tests/ClipSync.Linux.Tests.csproj
dotnet run   --project clipsync-linux -- --debug     # console harness: peers, trust, pause
dotnet run   --project clipsync-linux -- --self-test # clipboard round trip; needs a real X display
clipsync-linux/build-deb.sh amd64                    # → dist/clipsync_<ver>_amd64.deb
```

Diagnostics go to stderr (`--debug` or `CLIPSYNC_DEBUG=1`), which as a
systemd service means `journalctl --user -u clipsync`. The tray needs a
StatusNotifierItem host: on GNOME that is
`gnome-extensions enable ubuntu-appindicators@ubuntu.com`, which ships
installed but disabled.

Windows and macOS debug logging is off by default, with the same three
switches on both: `--debug` (or `-d`; Windows also takes `/debug`),
`CLIPSYNC_DEBUG=1`, or an empty `debug-enabled` file beside the log. Output
goes to `%LOCALAPPDATA%\ClipSync\debug.log` and
`~/Library/Application Support/ClipSync/debug.log`. All three platforms also
expose a **Debug** section in Settings — hold Option/Alt while opening it on
macOS/Windows; it is always shown on Linux — with a toggle for the same
switch and a button to reach the log.

On macOS the *file* is gated; stderr is not, so running the binary directly
still shows everything (`NSLog` from an `open`-launched bundle does not
surface via `log stream`).

Both apps accept `--reset` to clear the trust store at launch (before identity
load / keychain prompts) so peers must re-trust.

## Architecture

The two trees deliberately mirror each other file-for-file; when adding
something, put it in the same place on both sides.

| Concern | macOS | Windows |
|---|---|---|
| Composition root | `ClipSyncApp.swift` (`AppCoordinator`) | `App.xaml.cs` / `Program.cs` |
| mDNS advertise + browse, dial | `Net/Discovery.swift` | `ClipSync/Net/Discovery.cs` |
| One mTLS connection per peer | `Net/PeerConnection.swift` | `ClipSync/Net/PeerConnection.cs` |
| Peer list + fanout + tie-break | `Net/PeerRegistry.swift` | `ClipSync/Net/PeerRegistry.cs` |
| CBOR frame codec | `Net/Protocol.swift` | `ClipSync/Net/Protocol.cs` |
| Identity, trust store | `Security/` | `ClipSync/Security/` |
| Pure, unit-tested logic | `Net/Stream*`, `Clipboard/`, `Settings/`, `Sync/` | `ClipSync.Core/` |

`clipsync-linux` mirrors the same concerns but composes differently:
`Platform/` holds swappable per-flavour seams (`IClipboardBackend`,
`IDiscoveryBackend`, `ISecretStore`) with one implementation each today —
X11/XFixes, Avahi over D-Bus, and owner-only files. Everything above those
seams is linked from `clipsync-win`.

`ClipSync.Core` on Windows exists to hold exactly the platform-free logic the
tests cover — planner, assembler, suppression, foreground ring, settings,
pause. The Mac has no equivalent split; those files just live in the main
target. Keep new pure logic in `ClipSync.Core` so it stays testable.

`AppCoordinator` (Mac) is the wiring diagram worth reading first: watcher →
`peers.broadcast`, `peers.onRemoteItem` → writer, and a single
`peers.shouldSyncWith` predicate that folds the global pause and per-peer
mutes together so the registry never learns what a pause is.

### Invariants that span both implementations

- **`did` = lowercase hex SHA-256 of the raw X9.63 EC public point** (65
  bytes) of the device's P-256 cert — *not* of the SPKI. A client that
  hashes the SPKI computes a different id and can never pair, with nothing
  in any log to explain why. See `PROTOCOL.md` §2 and the golden-vector
  tests in `clipsync-linux/ClipSync.Linux.Tests/IdentityTests.cs`.
- **Peer identity binds at the TLS handshake**, from the verified
  certificate, never from the `Hello` (see commit `7a03b72`).
- **Trusting lets a peer connect; confirming lets it sync (§7).** A pending
  peer shows a Trust button; the first side's connect fails until the second
  side also trusts. The link then exists only to run the pairing exchange,
  and both users confirm the six-digit code before any item crosses. The
  arithmetic is pinned by the same fixed vectors in `PairingTests.swift` and
  `PairingVectors.cs`; change both or neither. Entries from before 1.0 have
  no `unconfirmed` mark and count as confirmed.
- **A pause is both directions**, global or per peer, through the one
  `shouldSyncWith` predicate.
- **Size policy (§10).** ≤ 64 KiB inline, larger formats streamed in ≤ 1 MiB
  `FileChunk`s, item cap 100 MiB enforced by the sender (drop formats in
  order, log each drop). Streaming only to peers advertising the `stream`
  capability. Feature gating is on `caps`, never on `ver`.
- **Loop suppression is a marker first, a hash second (§8).** A writer adds
  a private marker format to what it puts on the clipboard and the watcher
  skips any change carrying it, without reading it. The 5 s hash set is the
  fallback, and a writer that drops formats stamps the hash of what it
  wrote as well as of what arrived. Never rely on the hash alone: Windows
  hands images and HTML back in a different encoding from the one written.
- **One representation per piece of content, and nothing secret (§6.2).**
  Watchers pick formats, they do not mirror the clipboard: no TIFF beside a
  PNG, Mac-private types only to peers with the `uti` cap, no file paths,
  and no change its owner marked concealed. `text/html` on the wire is bare
  markup; Windows wraps and unwraps CF_HTML at the edge.
- **Untrusted rows are attacker-controlled input.** Names are clamped, the
  list is capped, knock-only rows age out. Keep it that way when touching
  `PeerRegistry`.
- **The settings JSON schema is shared.** `~/Library/Application
  Support/ClipSync/settings.json` and `%LOCALAPPDATA%\ClipSync\settings.json`
  hold the same keys (`excludedApps`, `pausedPeers`, `hiddenPeers`, and the
  content policy: `textOnly`, `maxItemMB`, `syncPrivate`, `autoSend`). Match the
  shape exactly — DIDs lowercased, blank names falling back to the 8-hex
  fingerprint, unknown `kind` values skipped rather than treated as errors, so
  each platform tolerates the other's entries. Trust lives separately
  (`trust.plist`; `trust.json.dpapi`).
- **Linux differs in three documented ways**, none of them bugs: no OS
  clipboard history, excluded apps match X11/XWayland apps only (a
  Wayland-native copy is owned by the compositor's bridge and cannot be
  attributed), and the PRIMARY selection is never synced. See the README.
- **Versions move in lockstep** across `clipsync-mac/Info.plist`
  (`CFBundleShortVersionString` + `CFBundleVersion`),
  `clipsync-win/ClipSync/ClipSync.csproj` (`<Version>`),
  `clipsync-win/installer/ClipSync.wxs` (`Version="x.y.z.0"`), and
  `clipsync-linux/ClipSync.Linux.csproj` (`<Version>`). Currently 1.0.0. Compatibility is signalled by `caps`, not the version number.

## Working conventions

- **Feature parity is the default.** Behaviour is identical on both platforms;
  only UI chrome differs, and even the wording is kept parallel ("Hidden
  devices", "Start over"; "Start ClipSync when you sign in" ↔ "Open ClipSync
  at login"). Whichever platform lands a feature first writes the other side's
  version, then appends a dated *Handoff* section to `HANDOFF.md` saying what
  was written, what was compiled, what was actually verified live, and what is
  still unverified.
- **Non-trivial features get a design doc** in `docs/superpowers/specs/`
  (`YYYY-MM-DD-name-design.md`) before implementation; multi-step plans go in
  `docs/superpowers/plans/`.
- **README.md is user-facing and kept current** — features, build steps, and a
  *Known gaps* list. Update it when behaviour changes.
- Commit subjects are imperative sentence case, no prefixes ("Stream clipboard
  formats over 64 KiB, cap items at 100 MiB"); bodies explain the reasoning.
- `tools/clipfuzz-mac` and `tools/clipfuzz-win` are clipboard fuzzers for
  exercising the watchers and writers by hand.
