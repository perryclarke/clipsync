# ClipSync Wire Protocol v1

Source of truth for every ClipSync implementation. The macOS, Windows and
Linux clients MUST conform to this document. Where it and the code
disagree, that is a bug in one of them; until 1.0 several sections here
described a design that was never built, and they have been rewritten to
say what the clients do.

## 1. Goals

1. Mirror clipboard activity between N peers on the same LAN.
2. Zero cloud; discovery via mDNS only.
3. Confidentiality and authenticity against any device that has not been
   explicitly trusted (pinned identity, mutual TLS 1.3).
4. Trust is given once per device pair and remembered.
5. Carry text, rich text, images, and the contents of copied files.

## 2. Identity

Each installation generates a long-lived **ECDSA P-256** key pair and a
self-signed X.509 certificate for it on first launch. The private key is
kept in the OS store (Keychain on macOS, a DPAPI-protected file on
Windows, an owner-only file on Linux).

The **device id** (`did`) is the SHA-256 of the certificate's public key as
the raw **X9.63 uncompressed point** (65 bytes: `04 || X || Y`). It is
*not* the hash of the DER SubjectPublicKeyInfo, which wraps that point in
an AlgorithmIdentifier and hashes to a different value. In text (TXT
records, settings, logs) it is 64 lowercase hex characters; in frames it
is the 32 raw bytes.

A device also has a human **name** (default: hostname). It is advertised
and shown in UIs but is never authenticated and never used for
authorisation. Receivers clamp it to 64 characters.

## 3. Discovery (mDNS / DNS-SD)

Service type: `_clipsync._tcp.local.`
Port: any ephemeral TCP port. The listener is dual-stack; peers are dialled
on whichever advertised address answers, IPv6 or IPv4.

TXT record keys (UTF-8, `key=value`):

| Key      | Required | Meaning                                              |
|----------|----------|------------------------------------------------------|
| `v`      | yes      | Protocol version. `1` for this spec.                 |
| `did`    | yes      | Device id, 64 lowercase hex characters.              |
| `name`   | yes      | Display name.                                        |
| `caps`   | yes      | Comma list of capabilities. Informational: the Hello's `caps` (§6.1) are what gate features. |
| `pend`   | no       | `1` if the device trusts nobody yet. Informational.  |

Browsers MUST ignore records whose `v` is not understood, and records
whose `did` is not 64 hex characters.

Everything in a TXT record is unauthenticated. A `did` learned here says
where to dial; who answered is established only by the TLS handshake
(§4).

A client SHOULD NOT dial a peer it cannot reach on a fixed short interval
for ever. The shipping clients double the interval after each attempt
that fails to reach the peer, up to five minutes, and reset it on a fresh
advertisement. A peer that was reached but refused the handshake (it has
not trusted us yet) is retried at the plain interval.

## 4. Transport

TCP wrapped in **TLS 1.3** with **mutual authentication**. Both endpoints
present their self-signed certificate (§2). No downgrade to TLS 1.2.

Verification:

1. The PKI chain, names and validity dates are ignored; there is no CA.
2. Each side computes the `did` of the certificate the other presented.
   If it is not in the local trust store the handshake is refused and no
   frames are exchanged. If the key cannot be read the peer is refused.
3. The `did` computed from the certificate is the peer's identity for the
   life of the connection. Nothing a peer says in a frame changes it.

When both sides dial each other at once, each keeps the connection in
which the device with the lexicographically lower `did` hex is the TLS
client, and closes the other.

## 5. Framing

Every message is a length-prefixed CBOR map:

```
+-------------------+------------------------+
|  uint32 big-endian|  CBOR bytes (<= 16 MiB)|
|  length (N)       |                        |
+-------------------+------------------------+
```

Maximum single-frame size: 16 MiB. Anything larger MUST be streamed via
`FileChunk` messages (§6.5–§6.6).

Each frame's CBOR is a map with a required field `t` (uint8) that selects
the message type. All maps are **deterministic CBOR** (RFC 8949 §4.2.1
Core Deterministic Encoding).

## 6. Messages

Receivers MUST ignore unknown map keys.

### 6.1 Hello  (`t = 1`)

Sent by each side immediately after the TLS handshake. A receiver closes
the connection if `v` is absent or not `1`.

```
{
  t: 1,
  v: 1,                // protocol version
  did: bstr (32),      // raw, not hex; informational (§4 rule 3)
  name: tstr,
  caps: [tstr, ...],
  ver: tstr,           // app version, e.g. "0.7.1" (optional, ≥ 0.7.1)
  paired: bool         // sender has confirmed the receiver (§7); ≥ 1.0
}
```

`ver` is the sender's app version, informational only: it is shown in
the peer UI so a version mismatch between machines is visible from
either end. Feature gating stays on `caps`, never on `ver`. Receivers
MUST accept a Hello without it (any pre-0.7.1 peer).

The `did` here must match the certificate's; the Windows and Linux clients
close the connection if it does not, the Mac logs it. Either way the
certificate's `did` is the one acted on.

Capabilities are free-form strings; unknown ones are ignored. Those that
change behaviour:

- `stream`: the peer reassembles `FileChunk` / `FileEnd` (§6.5–6.6). A
  sender MUST NOT stream to a peer that did not advertise it; it drops
  formats over the inline limit instead (§10).
- `uti`: the peer can use macOS-private pasteboard types, carried as
  `application/x-uti;<uti>`. Only Macs advertise it. A sender MUST NOT
  send such formats to a peer without it: no other platform can use
  them, and they are often the bulk of an item.

- `pair`: the peer implements the pairing exchange of §7 and sends
  `paired` in its Hello.
- `file`: the peer saves copied files it is sent (§6.2). A sender MUST
  NOT send file formats to a peer without it.

`text`, `image` and `rich` are advertised by every client and gate
nothing. `files` was advertised by 0.8 and meant only that a copied
file's path was sent (§6.2).

### 6.2 ClipboardItem  (`t = 2`)

Broadcast by the origin to every currently-connected trusted peer when
its local clipboard changes.

```
{
  t: 2,
  seq: uint,               // per-sender counter, restarts at 1 each launch
  origin_did: bstr(32),
  ts_ms: uint,             // unix ms at origin
  formats: [
    {
      mime: tstr,          // e.g. "text/plain;charset=utf-8"
      size: uint,          // bytes
      inline: bstr?,       // present iff size <= 65536
      stream_id: uint?     // present iff size > 65536
    }, ...
  ],
  hint: tstr?,             // deprecated, see below
  sensitive: bool?         // owner marked the copy private, see below
}
```

`seq` and `ts_ms` are informational. Receivers do not deduplicate or
order by them.

`hint` carried the first 80 characters of the text. Nothing displayed it,
and it was a second copy of the content, so 1.0 clients no longer send
it. Receivers ignore it.

Formats are identified by MIME type:

| `mime`                        | Content                                  |
|-------------------------------|------------------------------------------|
| `text/plain;charset=utf-8`    | UTF-8 text                               |
| `text/html`                   | The HTML markup itself, UTF-8. Not the Windows CF_HTML wrapper with its offset header; a Windows client unwraps on send and wraps on receive. |
| `text/rtf`                    | RTF                                      |
| `image/png`, `image/jpeg`     | The encoded image file. A client whose clipboard holds another encoding (BMP, TIFF) converts to PNG before sending. |
| `application/x-uti;<uti>`     | A macOS pasteboard type with no portable equivalent, sent only to `uti` peers. |
| `application/x-clipsync-file;name=<name>` | The contents of one copied file, sent only to `file` peers. See *Files* below. |

Receivers skip formats they cannot place on their clipboard.
`application/x-file-url` (a copied file's path, with no contents) was
sent by 0.8 clients; it is no longer sent and is skipped on receipt.

A sender SHOULD send one representation of each piece of content, not
every alias its clipboard offers for it.

**Files.** When the clipboard holds copied files, the item carries one
`application/x-clipsync-file` format per file, in order, and nothing
else: not the paths as text, not icons. `<name>` is the file's name (no
directory) as UTF-8, percent-encoded so that only `A–Z a–z 0–9 . _ -`
appear bare. The bytes are the file's contents. Only regular files are
sent; a folder is skipped. An item carries at most 64 files and is
subject to the size policy of §10 like any other, so a file that does
not fit is dropped and the rest still go.

A receiver saves each file into a folder of its own (the shipping
clients use `ClipSync` inside the user's Downloads folder) and then
places those saved files on the clipboard as files, so that pasting in a
file manager copies them to wherever the user is. The name is input from
another machine and MUST be made safe before it is used: a receiver
takes only the last path component by either separator, removes control
characters, replaces `< > : " / \ | ? *`, refuses a leading dot and a
trailing dot or space, prefixes a Windows device name (`CON`, `NUL`,
`COM1` …), limits the length, and never overwrites an existing file
(`name 2.ext`, `name 3.ext` …). A format whose name does not decode as
UTF-8 is skipped. The shipping clients apply identical rules, pinned by
shared test vectors, so a file gets the same name on each. A receiver
SHOULD mark a saved file as having come from another machine where its
platform has such a mark (the quarantine attribute on macOS, the
`Zone.Identifier` stream on Windows).

**Private copies.** A clipboard change that its owner has marked as
secret or transient is, by default, not sent at all. The marks are: on
macOS the
`org.nspasteboard.ConcealedType`, `TransientType` and `AutoGeneratedType`
pasteboard types; on Windows the
`ExcludeClipboardContentFromMonitorProcessing` format, or
`CanIncludeInClipboardHistory` / `CanUploadToCloudClipboard` set to 0; on
Linux the `x-kde-passwordManagerHint` target with the value `secret`.

A user may choose to sync such copies. The item then carries
`sensitive: true`, and a receiver MUST write it with its own platform's
equivalent mark (`org.nspasteboard.ConcealedType`; history and roaming
disallowed through `ClipboardContentOptions`; the KDE hint), so the copy
stays out of clipboard history on the machine it lands on. A receiver
honours the flag whatever its own setting is.

**Sender's choices.** What a device sends is its user's to narrow: only
`text/plain`, a size cap below the protocol's (§10), or nothing until
asked. None of this is negotiated or visible to peers; they simply
receive fewer or smaller items.

At most one of `inline` / `stream_id` per format. A format with
`stream_id` tells the receiver to expect matching `FileChunk` frames
before the item is considered complete. The receiver materializes every
streamed format back to inline bytes before acting on the item, so
everything downstream (clipboard writers, loop-prevention hash §8) sees
exactly the item the sender's watcher built.

### 6.3 LargeItemOffer  (`t = 3`)

**Reserved — not implemented.** Items over the cap are trimmed by the
sender (§10) rather than offered. Type numbers 3 and 4 are kept so they
are never reused.

Original definition: sent instead of inlining a ClipboardItem when the
total item size is > 100 MiB; receiver must opt in via `LargeItemAccept`.

```
{
  t: 3,
  seq: uint,
  origin_did: bstr(32),
  total_size: uint,
  formats: [ { mime: tstr, size: uint }, ... ],
  hint: tstr?
}
```

### 6.4 LargeItemAccept  (`t = 4`)

**Reserved — not implemented** (see §6.3).

```
{ t: 4, seq: uint, accept: bool }
```

If `accept = false` the sender discards the item silently.

### 6.5 FileChunk  (`t = 5`)

Carries a slice of a stream.

```
{
  t: 5,
  stream_id: uint,
  offset: uint,
  data: bstr    // <= 1 MiB
}
```

Ordering: after the `ClipboardItem` that references them, a sender emits
each stream's chunks contiguously and in order, followed by that stream's
`FileEnd`, then the next stream. Chunks of different streams are NOT
interleaved. `offset` MUST equal the number of bytes of that stream the
receiver has already accepted; a receiver drops the whole pending item on
any gap, repeat, or overrun of the declared `size`. `stream_id` values are
per connection and never reused within it.

A sender that has a newer item to send MAY abandon a stream part-way and
send the newer `ClipboardItem` instead; it simply stops sending chunks.
Other frame types (`Ping`, `Pong`) may appear between chunks.

A receiver holds at most one pending (streamed, incomplete) item per
connection. A new `ClipboardItem` with `stream_id` formats replaces an
incomplete one — the sender is sequential, so the older item is stale. A
pending item with no chunk progress for 30 s is dropped. Chunks for an
unknown `stream_id` are ignored without closing the connection.

### 6.6 FileEnd  (`t = 6`)

```
{
  t: 6,
  stream_id: uint,
  total_size: uint,
  sha256: bstr(32)
}
```

Receiver verifies SHA-256 before materializing the format. Mismatch
aborts the whole ClipboardItem.

### 6.7 Ack  (`t = 7`)

**Reserved, not implemented.** The number is kept so it is never reused.

### 6.8 Ping / Pong  (`t = 8`, `t = 9`)

```
{ t: 8 }      // Ping
{ t: 9 }      // Pong
```

A receiver answers every `Ping` with a `Pong`. Any received frame counts
as proof of life. A client sends a `Ping` every 30 s (it may skip one
while it is mid-way through sending something else), and closes a connection on which it has received nothing for 100 s.
(0.8 clients used 20 s and 75 s; the two interoperate.) This is the only
keepalive; TCP keepalive is not relied on.

A sender MUST bound how long a single frame may wait on the socket (the
shipping clients use 30 s) and close the connection when that is
exceeded, so a peer that stopped reading cannot hold items queued behind
it.

### 6.9 ProtocolError  (`t = 10`)

**Reserved, not implemented.** A client that cannot continue closes the
connection.

## 7. Trust and pairing

Trust is given per device, by the user, on both devices. From 1.0 it has
two steps: *trusting* a device lets it connect, and *confirming* a code
that both devices display lets it sync. Between the two, a connection
exists only to produce that code.

### 7.1 Trusting

1. A device that is seen advertising (§3), or that dials us and is
   refused (§4), is shown to the user as untrusted, by its advertised name
   or, failing that, the first 8 hex characters of its `did`.
2. The user chooses to trust it. Its `did` is added to the trust store,
   marked unconfirmed.
3. The TLS handshake succeeds once both devices have done this for each
   other. Until then the first to trust keeps dialling and being refused.

Both the name and the appearance of a row are under the control of
whoever is on the network, so a client MUST bound the number of untrusted
devices it tracks and SHOULD drop one whose advertisement is withdrawn.
That is also why trusting is not enough: a row named like your laptop is
not evidence that it is your laptop.

### 7.2 Confirming

Each Hello says, in `paired`, whether its sender has the receiver marked
confirmed. If both say yes, the connection syncs. Otherwise, if both
advertise `pair`, they run this exchange. Let **C** (the committer) be
the device whose `did` hex sorts lower, **R** the other, `lowDid` /
`highDid` the two 32-byte dids in that order, and `‖` concatenation.

```
C → R   { t: 200, commit: bstr(32) }     // PairCommit
R → C   { t: 201, nonce:  bstr(32) }     // PairNonce
C → R   { t: 202, nonce:  bstr(32) }     // PairReveal
either  { t: 203 }                       // PairConfirm
either  { t: 204 }                       // PairCancel
```

1. C picks a random 32-byte `nC` and sends
   `commit = SHA-256("clipsync-pair-commit-v1" ‖ nC ‖ lowDid ‖ highDid)`.
   It sends this as soon as it has received R's Hello.
2. R picks a random 32-byte `nR` and sends it.
3. C sends `nC`. R checks it against the commitment and closes the
   connection if it does not match.
4. Both compute
   `d = SHA-256("clipsync-pair-code-v1" ‖ lowDid ‖ highDid ‖ nC ‖ nR)`
   and show the user the **code**: the first four bytes of `d` as a
   big-endian integer, modulo 1,000,000, as six digits.
5. The user compares the codes on the two screens. Saying they match
   sends `PairConfirm`. When a device has both sent and received one, it
   marks the peer confirmed in its trust store and the connection syncs.
   Saying they do not match (or backing out) sends `PairCancel`; both
   devices remove the other from their trust store and close.

The dids in the hashes are each device's own and the one it verified in
the TLS handshake (§4). An impostor in the middle holds a different key
on each leg, so the two real devices hash different dids and show
different codes. The commitment is what stops the impostor choosing its
nonce after seeing the other's, which would let it search for a nonce
that makes the codes agree; with it, each exchange gives an impostor one
chance in a million.

That bound holds per exchange, so exchanges are rationed. A device MUST
NOT begin more than three for the same peer without a fresh decision by
its user to trust that peer; when they run out it removes the peer from
its trust store. Each step happens once per connection and in order; a
pairing frame that arrives out of turn closes the connection.

Until a connection syncs, a device MUST NOT send `ClipboardItem`,
`FileChunk` or `FileEnd` on it and MUST ignore any it receives.

### 7.3 Peers and trust from before 1.0

A trust-store entry written before 1.0 has no unconfirmed mark and is
confirmed. A peer that does not advertise `pair` sends no `paired`; it is
treated as having confirmed us, so two devices that trusted each other
under 0.8 keep syncing when only one has been updated. A device trusted
for the first time under 1.0 cannot be confirmed with a peer that lacks
`pair`: the peer has to be updated.

Forgetting a device removes it from the trust store and closes its
connection. The other device is not told; its next handshake is refused.

Message types 128 to 131 were reserved for a PIN enrollment that was
never implemented. They are not used and must not be reused.

## 8. Loop prevention

A device that writes a remote `ClipboardItem` to its own clipboard must
not send that change on as if the user had copied it. Two mechanisms, the
first of which is the one relied on:

1. **A marker.** The writer adds a private, empty format to what it puts
   on the clipboard (`com.clipsync.remote-write` on macOS,
   `ClipSync.RemoteWrite` on Windows; on X11 the writer owns the
   selection, which serves the same purpose). A watcher that sees the
   marker does not read or send the change. A client MUST NOT accept the
   marker, or any §6.2 "not sent" type, as a format from a peer.
2. **A hash.** The writer also records `H = SHA-256` over the item's
   formats sorted by MIME, each as `mime || 0x00 || bytes || 0xFF`, in a
   set with a 5 s lifetime; a watcher drops a change whose hash is in the
   set. This catches a clipboard manager that re-publishes the item
   without the marker. Because a writer skips formats it cannot hold, it
   records the hash of what it actually wrote as well as the hash of what
   arrived. The hash alone is not sufficient: a platform may hand content
   back in a different encoding from the one written.

Additionally, every outgoing `ClipboardItem` carries `origin_did` set to
the **original** origin, not the forwarder. Peers that receive an item
whose `origin_did` equals their own `did` MUST drop it.

## 9. Multi-peer fanout

Each device maintains one open mTLS connection per trusted online peer.
On a local copy event it sends the item to each connection that syncs
(§7.2), filtered by that peer's capabilities (§6.1, §10).

A user may pause syncing, with every peer or with one. A pause is both
directions: the device sends that peer nothing and applies nothing that
peer sends. (Before 1.0 a pause stopped sending only.) Nothing is queued
for later, and the peer is not told. There is no relaying: if A ↔ B and A ↔ C but B cannot see C,
items copied on A reach both B and C, but items copied on B never reach
C. This is intentional — minimal complexity and matches the
"everything on the subnet" mental model.

## 10. Size policy

- A format ≤ **64 KiB** is carried `inline`; larger formats are streamed
  (`stream_id` + `FileChunk`/`FileEnd`), and only to peers advertising
  the `stream` capability (§6.1). To other peers, formats over 64 KiB are
  dropped from the item.
- Item cap **100 MiB**, enforced by the sender, whose user may set a
  lower one (the shipping clients default to 25 MiB): it walks the formats in
  order, keeping each while the running total stays within the cap and
  dropping the rest. If nothing fits, the item is not sent. Every drop is
  logged locally; nothing is sent to the peer about it.
- A receiver rejects (drops, without closing the connection) any
  `ClipboardItem` whose declared sizes exceed the cap, so a peer cannot
  make it allocate more than the sender would ever emit.
- Single `FileChunk` `data` MUST be ≤ 1 MiB.
- There is no offer/accept prompt (§6.3–6.4 reserved). Everything is held
  in memory end to end and the receiver briefly holds about twice the
  item size, which is why the cap should not be raised casually.

## 11. Versioning

This document is protocol **version 1**. Incompatible changes bump the
integer. Backwards-compatible additions (new optional map keys, new
message types with `t ≥ 200`) do not. Receivers MUST ignore unknown map
keys and SHOULD log-and-drop unknown message types without closing the
connection.
