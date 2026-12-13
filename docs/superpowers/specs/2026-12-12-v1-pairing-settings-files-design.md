# 1.0: pairing, content settings, manual send, forget, files

2026-12-12. The second half of the 1.0 work, after
`2026-12-12-v1-hardening-design.md`. Everything here adds user interface;
the interface choices were put to Perry and are recorded with the
reasoning. The wire side is in `PROTOCOL.md` §6.1, §6.2, §7 and §9.

## Pairing

**Problem.** Trust was a click on a row whose name anyone on the network
chose, checked at most against eight hex characters. On a shared network
that is not a check.

**Chosen: compare a code.** Both devices show the same six digits and
the user confirms on each. Rejected: typing a PIN from one into the
other, which needs a text field in three tray popups and a rule for who
shows and who types, to save one click.

**How the code is made.** Not from the keys alone: a six-digit code that
is a function of two static keys can be matched by generating keys until
it collides, which takes seconds. Not from the TLS exporter either:
neither Network.framework nor SslStream exposes it, and an impostor that
picks its handshake randomness last could search it. So the two devices
run a commit-then-reveal exchange of fresh nonces over the TLS link and
hash both dids and both nonces. The dids bind the code to the keys each
side actually verified; the commitment removes the impostor's last-mover
advantage. One exchange is then a one in a million guess, and exchanges
are rationed to three per click of Trust so that it stays one.

**State.** The trust store gains one flag, stored as its negative
(`unconfirmed`) so every entry written before 1.0 reads as confirmed.
Each Hello says whether its sender has the receiver confirmed; the
exchange runs unless both do. So a device that forgot its peer and
trusted it again makes both go through the code, including the side that
never forgot.

**Old peers.** A peer without the `pair` capability is taken to have
confirmed us. Two devices that trusted each other under 0.8 keep working
when one is updated first; a new pairing needs both updated, and the row
says so.

**Testing.** The arithmetic has one set of vectors, computed in Python
and asserted in both suites. Each language runs the whole exchange over
a real socket between two connections with their own trust stores. And
`InteropTests` runs the Swift connection against the C# one, in both
roles. The seams that make that possible skip the TLS handshake and
nothing else; .NET cannot do TLS 1.3 on macOS, where all of this is run.

## Pause

**Chosen: one switch, both directions.** A paused device used to keep
taking what peers sent, which the word does not suggest. Rejected: a
separate receive switch, and a per-peer direction picker. More states to
show in a tray icon than the feature is worth.

## Content settings

Four controls, all about what this device sends: automatic sending,
text only, largest item (1, 10, 25, 100 MB; default 25, was a fixed
100), and whether to send copies marked private. The last sends them
flagged, and a receiver writes a flagged item with its own platform's
mark whatever its own setting, so the sender's choice to share a
password does not become the receiver's clipboard history.

Stored at the top level of the shared `settings.json`, each key
optional. A hand-edited size snaps to the nearest offered one, so the
wire cap cannot be exceeded from a text editor.

## Send Clipboard Now

A menu command on all three, and a global shortcut on macOS (Carbon hot
key: no Accessibility permission, and the app sees only that chord) and
Windows (`RegisterHotKey` on a thread of its own, away from the WinUI
window procedure). None on Linux: a Wayland client cannot register one.

It overrides the two things that are about not having been asked,
automatic sending being off and the app being excluded, and nothing
else. A private copy still needs the private setting.

## Forget

In Settings, not on the popup row: it lists offline devices too, and it
keeps a destructive action away from the pause button. The other device
is not told and finds its next handshake refused.

## Files

**Format.** One format per file, `application/x-clipsync-file;name=…`,
contents as the bytes, over the existing chunk stream. No new messages.

**Receiving.** Saved to `ClipSync` in Downloads, then placed on the
clipboard as files. Rejected: a temporary folder emptied on quit, where
a file never pasted would be gone.

**The name** is the one thing here that comes off the wire and reaches a
path. The receiver keeps the last component, drops and replaces what any
of the three platforms would reject or hide, and never overwrites. Same
rules in both languages, generated into both suites from one list.

**Limits are the existing ones.** The sender's size cap, checked by
`stat` before anything is read; text only; pause; exclusions; and a
`file` capability so nothing is read for a peer that would not save it.
Files are held in memory end to end like every other format. That is
the reason for the 100 MB ceiling and is not something this change
tries to fix.

**Marked as downloaded** on macOS and Windows. A file from your other
machine opening in Protected View is a cost; a peer's compromise turning
into unprompted execution here would be a worse one.

## Not done

- Folders.
- Linux: the 200 ms clipboard wake, Avahi `ItemRemove`, a Wayland
  data-control backend. All need a Linux machine.
- Streaming files from disk rather than memory.
