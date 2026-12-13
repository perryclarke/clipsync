using System;
using System.Collections.Generic;
using System.Linq;

namespace ClipSync.Clipboard;

/// Translation between the X selection's target list and the small set of
/// MIME types the protocol actually carries.
///
/// The X clipboard is far messier than the mac or Windows one. A single
/// image copied in Firefox offered twenty targets totalling ~1.4 MB for
/// about 300 KB of distinct content: ten of them returned zero bytes,
/// `image/bmp` / `image/x-bmp` / `image/x-MS-bmp` were the same 576 KB
/// under three names, and `audio/x-riff` held the WebP data because WebP is
/// a RIFF container. Mirroring that list onto the wire would send peers
/// several copies of one screenshot plus a pile of empty formats.
///
/// So the watcher does not mirror the target list. It asks for a fixed,
/// ordered set of canonical formats — the same four the Windows client
/// produces — and takes the first source target that yields bytes for each.
/// Duplicates, empties and mislabelled types are excluded by construction
/// rather than filtered after the fact.
internal static class ClipboardFormats
{
    /// A canonical wire format, and the X targets that can supply it in
    /// preference order.
    internal sealed record Canonical(string Mime, string[] SourceTargets);

    /// Ordered: the first text format found also supplies the UI hint.
    public static readonly Canonical[] Wanted =
    [
        new("text/plain;charset=utf-8",
            ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING"]),
        new("text/html", ["text/html"]),
        new("image/png", ["image/png"]),
    ];

    /// What 0.8 clients sent for a copied file: its path, with no contents.
    /// No longer sent, and still skipped on arrival from an older peer.
    public const string FileUrlMime = "application/x-file-url";

    /// The X target carrying copied files, one `file://` URI per line.
    public const string UriListTarget = "text/uri-list";
    /// What GNOME Files and other GTK file managers read on paste.
    public const string GnomeCopiedFilesTarget = "x-special/gnome-copied-files";

    /// Decode one `text/uri-list` line into a filesystem path, or null if
    /// it is a comment, blank, or not a local file.
    public static string? PathFromUriListLine(string line)
    {
        line = line.Trim();
        if (line.Length == 0 || line.StartsWith('#')) return null;
        if (!line.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        try { return Uri.UnescapeDataString(new Uri(line).AbsolutePath); }
        catch { return null; }
    }

    /// The selection targets that put `paths` on the clipboard as files a
    /// file manager can paste.
    public static Dictionary<string, byte[]> FileTargets(IReadOnlyList<string> paths)
    {
        var uris = paths.Select(p => new Uri(p).AbsoluteUri).ToList();
        var utf8 = System.Text.Encoding.UTF8;
        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [UriListTarget] = utf8.GetBytes(string.Join("\r\n", uris) + "\r\n"),
            [GnomeCopiedFilesTarget] = utf8.GetBytes("copy\n" + string.Join("\n", uris)),
            ["text/plain;charset=utf-8"] = utf8.GetBytes(string.Join("\n", paths)),
            ["UTF8_STRING"] = utf8.GetBytes(string.Join("\n", paths)),
        };
    }

    /// The target password managers add to a copy that should not be
    /// recorded or sent on (KeePassXC, KWallet, Bitwarden). Its value is the
    /// text "secret".
    public const string PasswordHintTarget = "x-kde-passwordManagerHint";

    /// True when the selection carries the password-manager hint.
    public static bool IsConcealed(ICollection<string> targets, Func<string, byte[]?> receive)
    {
        if (!targets.Contains(PasswordHintTarget)) return false;
        var value = receive(PasswordHintTarget);
        // An owner that offers the target but yields nothing still meant it.
        if (value is null || value.Length == 0) return true;
        return System.Text.Encoding.ASCII.GetString(value).Trim().Equals("secret", StringComparison.OrdinalIgnoreCase);
    }

    /// Targets to offer for a canonical MIME when we own the selection.
    ///
    /// The aliases matter: plenty of X clients ask for `UTF8_STRING` or
    /// `STRING` and never look for a MIME-typed target, so offering only
    /// `text/plain;charset=utf-8` would make pasting fail in exactly the
    /// older applications most likely to be doing the pasting.
    public static IReadOnlyList<string> OfferAliases(string mime) => mime switch
    {
        "text/plain;charset=utf-8" or "text/plain" =>
            ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING", "STRING", "TEXT"],
        "text/html" => ["text/html"],
        "image/png" => ["image/png"],
        "image/jpeg" => ["image/jpeg"],
        _ => [mime],
    };
}
