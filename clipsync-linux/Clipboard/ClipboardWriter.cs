using System;
using System.Collections.Generic;
using System.Linq;
using ClipSync.Net;
using ClipSync.Platform;
using ClipSync.Security;

namespace ClipSync.Clipboard;

/// Applies ClipboardItems from peers to the local clipboard.
public sealed class ClipboardWriter
{
    private readonly IClipboardBackend _backend;
    private readonly object _lock = new();
    private readonly List<(byte[] Hash, DateTime Expiry)> _recent = new();

    /// How long a write stays recognisable as ours. Matches the 5 s in
    /// PROTOCOL.md §8 and the other two clients.
    private static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(5);

    /// Where received files are saved. Settable so tests do not write into
    /// a real Downloads folder.
    public string FilesDirectory { get; set; } = DefaultFilesDirectory();

    public ClipboardWriter(IClipboardBackend backend)
    {
        _backend = backend;
    }

    /// `ClipSync` inside the user's Downloads folder, as XDG defines it.
    public static string DefaultFilesDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = System.IO.Path.Combine(home, "Downloads");
        try
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c : System.IO.Path.Combine(home, ".config");
            var dirs = System.IO.Path.Combine(config, "user-dirs.dirs");
            if (System.IO.File.Exists(dirs))
            {
                foreach (var line in System.IO.File.ReadLines(dirs))
                {
                    if (!line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)) continue;
                    var value = line["XDG_DOWNLOAD_DIR=".Length..].Trim().Trim('"');
                    value = value.Replace("$HOME", home);
                    if (System.IO.Path.IsPathRooted(value)) downloads = value;
                }
            }
        }
        catch { /* fall back to ~/Downloads */ }
        return System.IO.Path.Combine(downloads, "ClipSync");
    }

    /// Received files are saved, then offered on the clipboard as files, so
    /// Paste in a file manager drops them wherever the user is.
    private void ApplyFiles(ClipboardItem item)
    {
        var paths = FileTransfer.Save(item, FilesDirectory);
        if (paths.Count == 0)
        {
            Identity.Log($"ClipboardWriter: no file in item seq={item.Seq} could be saved");
            return;
        }
        _backend.SetSelection(ClipboardFormats.FileTargets(paths));
        Identity.Log($"ClipboardWriter: saved {paths.Count} file(s) from item seq={item.Seq} and put them on the clipboard");
    }

    public void Apply(ClipboardItem item)
    {
        try
        {
            if (item.HasFiles()) { ApplyFiles(item); return; }

            var data = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var written = new List<ClipFormat>();

            foreach (var f in item.Formats)
            {
                if (f.Inline is not { } bytes) continue;      // never materialised

                if (f.Mime == ClipboardFormats.FileUrlMime)
                {
                    // Only the path was sent, and a path from another
                    // machine means nothing here. Skipped on every platform.
                    Identity.Log($"ClipboardWriter: skipping {f.Mime} (file contents are not transferred)");
                    continue;
                }

                var aliases = ClipboardFormats.OfferAliases(f.Mime);
                if (aliases.Count == 0) continue;
                foreach (var alias in aliases) data[alias] = bytes;
                written.Add(f);
            }

            if (written.Count == 0)
            {
                Identity.Log($"ClipboardWriter: nothing writable in item seq={item.Seq}");
                return;
            }

            // Passed on as it was marked where it was copied, so clipboard
            // managers here (Klipper, GPaste, CopyQ) leave it alone too.
            if (item.Sensitive)
                data[ClipboardFormats.PasswordHintTarget] = "secret"u8.ToArray();

            // Stamp before writing, not after: the change event races the
            // return of SetSelection, and a marker added afterwards can lose
            // that race and let our own write echo back to the peer.
            //
            // Two hashes are stamped. The item's own hash covers the simple
            // case, but we may have dropped formats the local clipboard
            // cannot hold (a file path, say) — the watcher will then rebuild
            // a *smaller* item whose hash differs from the original. So the
            // reduced form is stamped too, which is what actually comes back.
            StampRecent(item.CanonicalHash());
            if (written.Count != item.Formats.Count)
            {
                StampRecent(new ClipboardItem(item.Seq, item.OriginDid, item.TsMs,
                                              written, item.Hint).CanonicalHash());
            }

            _backend.SetSelection(data);
            Identity.Log($"ClipboardWriter: applied item seq={item.Seq} " +
                         $"[{string.Join(", ", written.Select(f => f.Mime))}]");
        }
        catch (Exception ex)
        {
            Identity.Log($"ClipboardWriter.Apply: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// Put text on this machine's clipboard without sending it to peers —
    /// used by the settings window's Debug section for the journal command.
    /// A diagnostic command is for the machine you are diagnosing, and
    /// pushing it to every device would be a surprising thing for a Copy
    /// button in Settings to do.
    ///
    /// Suppression reuses Apply's stamping, so the watcher recognises the
    /// change as ours. If the compositor synthesises extra target aliases
    /// the rebuilt item can still hash differently and travel; it is a
    /// shell command, so that is untidy rather than harmful.
    public void CopyLocally(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var format = new ClipFormat(ClipboardFormats.Wanted[0].Mime,
                                    (ulong)bytes.Length, bytes, null);
        Apply(new ClipboardItem(0, new byte[32], 0, [format], text));
    }

    private void StampRecent(byte[] hash)
    {
        lock (_lock) _recent.Add((hash, DateTime.UtcNow + RecentWindow));
    }

    /// True if `hash` is a clipboard change this writer caused. Consuming
    /// removes it, so a genuine re-copy of the same content moments later
    /// is still transmitted.
    public bool ConsumeRecentWrite(byte[] hash)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            _recent.RemoveAll(r => r.Expiry < now);
            var index = _recent.FindIndex(r => r.Hash.SequenceEqual(hash));
            if (index < 0) return false;
            _recent.RemoveAt(index);
            return true;
        }
    }
}
