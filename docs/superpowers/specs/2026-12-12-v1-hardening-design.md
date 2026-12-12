# 1.0 hardening: design

2026-12-12. Follows a review of all three clients ahead of 1.0. This
covers the first batch: the fixes that change no user interface. Pairing
codes, forgetting a device, receive pause, content settings and
send-on-demand are separate designs because each adds UI.

## Problems

1. **Windows echoed received items back.** Its writer stamped the hash of
   the item that arrived, then wrote fewer formats than arrived (no RTF,
   TIFF, private types, file paths). The watcher read back the smaller
   item, whose hash matched nothing, and broadcast it. The sender then
   overwrote its own clipboard with the reduced copy. Linux had fixed
   this for itself in August by stamping both hashes; the fix never
   crossed to Windows. Even two stamps do not cover an image, which
   Windows returns as a re-encoded bitmap.
2. **The Mac kept every item for ever** in `recentItems`, which nothing
   read.
3. **Secrets were synced.** No client honoured the markers password
   managers put on a copy.
4. **Untrusted rows were unbounded** and a failed key extraction on the
   Mac produced an all-zero id that, once trusted, would have matched
   every such certificate.
5. **A stalled write hid a dead peer** on Windows and Linux: the ping
   loop waited on the write lock the stalled write held.
6. **Senders mirrored their clipboard.** The Mac sent every pasteboard
   type; Windows sent a BMP labelled PNG and CF_HTML labelled HTML.
7. **Idle cost.** 200 ms pasteboard poll, redial of every offline peer
   every 15 to 20 s for ever, an mDNS query every 30 s with everyone
   connected, two keepalive mechanisms, whole-clipboard reads with nobody
   to send to, and three copies of every megabyte streamed.
8. **The spec described a different program.**

## Decisions

**Marker before hash.** Each writer adds a private empty format
(`com.clipsync.remote-write`, `ClipSync.RemoteWrite`); the watcher skips a
change carrying it before reading anything. On X11 selection ownership
already does this. The hash set stays as a fallback for clipboard
managers that re-publish without the marker, and Windows now stamps both
hashes as Linux does. A peer cannot plant the marker or a concealed type:
the Mac writer refuses them as `x-uti` payloads.

**Concealed copies are not sent.** Checked from the type list alone, so
the secret is never read. No setting yet; a "sync these too, flagged so
receivers keep them out of history" option belongs with the content
settings design.

**Format selection is a pure function** (`FormatSelection` on the Mac,
`ClipboardFormats.Wanted` on Linux, explicit reads on Windows) that reads
lazily, so a dropped TIFF is never rendered. Mac-private types are gated
on a new `uti` capability, decided per peer at send time. File paths are
no longer sent; `hint` is no longer sent.

**Sending is latest-wins.** A per-connection generation counter is bumped
by each send; a queued or part-streamed item that finds it changed stops.
On the Mac chunks are paced by the send completion, so a 100 MiB item
costs one chunk of extra memory per peer instead of a second copy. On
.NET the chunk header is hand-encoded and the payload written straight
from the item's buffer.

**One keepalive, bounded writes.** Ping every 30 s, give up after 100 s
of silence (compatible with 0.8's 20/75). .NET writes are bounded at 30 s
a frame and the ping loop never waits on the write lock.

**Reconnect backs off** when the peer cannot be reached (30 s doubling to
5 min), resets on a fresh advertisement, and does not back off when the
peer answered and refused, since that peer is up and waiting on its user.

**Untrusted rows:** names clamped to 64, 32 advertised rows, 8 knock-only
rows with the stalest displaced, knock-only rows expire after 15 minutes,
advertised rows leave when the advertisement does (Mac and Windows; Linux
needs Avahi `ItemRemove`, not yet wired).

**Protocol version is checked** in the TXT record and the Hello, so a
version 2 can exist. Unknown message types are ignored without closing,
and a type above 255 is no longer truncated into a known one.

## Not in this batch

- Linux: the X thread's 200 ms wake and Avahi `ItemRemove`. Both need a
  Linux machine to test.
- The 100 MiB cap. Lowering it wants a setting, which is UI.
- Notarization and a real Windows signing certificate.
