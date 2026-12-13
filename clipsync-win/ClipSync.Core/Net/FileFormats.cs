using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ClipSync.Net;

/// Copied files on the wire (PROTOCOL.md §6.2): each file is one format
/// whose mime carries its name and whose bytes are its contents.
///
/// Pure, and mirrored in Swift (FileFormats.swift) against the same test
/// vectors: the name crosses between three operating systems with three
/// ideas of what a file name may contain, and the receiving end is the one
/// that has to be safe about it.
public static class FileFormats
{
    public const string Prefix = "application/x-clipsync-file;name=";

    /// Most files one item may carry. A receiver ignores any beyond this.
    public const int MaxFiles = 64;

    /// Longest name a receiver will write, in UTF-8 bytes.
    public const int MaxNameBytes = 200;

    public static bool IsFile(string mime) => mime.StartsWith(Prefix, StringComparison.Ordinal);

    /// The mime for a file called `fileName`: the name percent-encoded as
    /// UTF-8, leaving only A–Z a–z 0–9 . _ - bare.
    public static string Mime(string fileName)
    {
        var sb = new StringBuilder(Prefix);
        foreach (var b in Encoding.UTF8.GetBytes(fileName))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// The name a file format asks for, decoded but NOT yet made safe; null
    /// if the mime is not a well-formed file mime. Always pass the result
    /// through Sanitize before it goes near a path.
    public static string? RawName(string mime)
    {
        if (!IsFile(mime)) return null;
        var enc = mime.AsSpan(Prefix.Length);
        var bytes = new List<byte>(enc.Length);
        for (var i = 0; i < enc.Length; i++)
        {
            if (enc[i] == '%')
            {
                if (i + 2 >= enc.Length) return null;
                if (!byte.TryParse(enc.Slice(i + 1, 2), NumberStyles.AllowHexSpecifier,
                                   CultureInfo.InvariantCulture, out var b)) return null;
                bytes.Add(b);
                i += 2;
            }
            else if (enc[i] < 0x80) bytes.Add((byte)enc[i]);
            else return null;
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray()); }
        catch (ArgumentException) { return null; }
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// A name that is safe to create inside a directory on any of the three
    /// platforms, whatever the sender asked for. The same rules everywhere,
    /// so a file lands under the same name on each:
    ///
    /// - only the last path component, by either separator;
    /// - control characters dropped, and  &lt; &gt; : " / \ | ? *  replaced by _;
    /// - no leading dot (not hidden), no trailing dot or space (Windows
    ///   strips them, which would make two names collide);
    /// - a Windows device name (CON, NUL, COM1 …) gets a leading _;
    /// - at most MaxNameBytes of UTF-8, keeping the extension;
    /// - anything that ends up empty is called "file".
    public static string Sanitize(string? name)
    {
        name ??= "";
        var cut = name.LastIndexOfAny(new[] { '/', '\\' });
        if (cut >= 0) name = name[(cut + 1)..];

        var sb = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value)) sb.Append('_');
            else sb.Append(rune.ToString());
        }
        name = sb.ToString().TrimEnd('.', ' ').TrimStart(' ');
        if (name.StartsWith('.')) name = "_" + name[1..];
        if (name.Length == 0) return "file";

        var dot = name.IndexOf('.');
        var stem = dot < 0 ? name : name[..dot];
        if (Reserved.Contains(stem)) name = "_" + name;

        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
        {
            var extAt = name.LastIndexOf('.');
            var ext = extAt > 0 && Encoding.UTF8.GetByteCount(name[extAt..]) <= 20 ? name[extAt..] : "";
            var room = MaxNameBytes - Encoding.UTF8.GetByteCount(ext);
            var keep = new StringBuilder();
            var used = 0;
            foreach (var rune in name[..(name.Length - ext.Length)].EnumerateRunes())
            {
                var n = rune.Utf8SequenceLength;
                if (used + n > room) break;
                keep.Append(rune.ToString());
                used += n;
            }
            name = keep.ToString().TrimEnd('.', ' ') + ext;
        }
        return name;
    }

    /// `name` if nothing in the directory has it, else "stem 2.ext",
    /// "stem 3.ext" … A received file never overwrites anything.
    public static string UniqueName(string name, Func<string, bool> exists)
    {
        if (!exists(name)) return name;
        var extAt = name.LastIndexOf('.');
        var stem = extAt > 0 ? name[..extAt] : name;
        var ext = extAt > 0 ? name[extAt..] : "";
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} {n}{ext}";
            if (!exists(candidate)) return candidate;
        }
    }
}

public static class ClipboardItemFiles
{
    public static bool HasFiles(this ClipboardItem item) => item.Formats.Any(f => FileFormats.IsFile(f.Mime));

    /// The item as a peer without the `file` capability should receive it.
    public static ClipboardItem WithoutFiles(this ClipboardItem item) =>
        item.HasFiles() ? item with { Formats = item.Formats.Where(f => !FileFormats.IsFile(f.Mime)).ToList() } : item;
}

/// Reading copied files into an item, and writing received ones to disk.
/// Shared by the Windows and Linux clients; the Mac has the same in Swift.
public static class FileTransfer
{
    public sealed record Skipped(string Name, string Reason);

    /// File formats for the copied `paths`, in order, within `maxBytes` in
    /// total and FileFormats.MaxFiles in number. Only regular files are
    /// carried: a folder is skipped, as is anything that cannot be read.
    /// Sizes are checked before anything is read, so copying a 20 GB file
    /// costs a stat, not 20 GB.
    public static List<ClipFormat> Read(IEnumerable<string> paths, ulong maxBytes, List<Skipped> skipped)
    {
        var formats = new List<ClipFormat>();
        ulong total = 0;
        foreach (var path in paths)
        {
            var name = System.IO.Path.GetFileName(path.TrimEnd('/', '\\'));
            if (formats.Count >= FileFormats.MaxFiles) { skipped.Add(new Skipped(name, "too many files")); continue; }
            try
            {
                var info = new System.IO.FileInfo(path);
                if (!info.Exists || (info.Attributes & System.IO.FileAttributes.Directory) != 0)
                {
                    skipped.Add(new Skipped(name, "not a regular file"));
                    continue;
                }
                var size = (ulong)info.Length;
                if (total + size > maxBytes)
                {
                    skipped.Add(new Skipped(name, "over the size limit"));
                    continue;
                }
                var bytes = System.IO.File.ReadAllBytes(path);
                total += (ulong)bytes.Length;
                formats.Add(new ClipFormat(FileFormats.Mime(name), (ulong)bytes.Length, bytes, null));
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                skipped.Add(new Skipped(name, ex.GetType().Name));
            }
        }
        return formats;
    }

    /// Write every file format of `item` into `directory` and return the
    /// paths, in order. Names come off the wire, so each goes through
    /// Sanitize, and nothing already there is overwritten. `afterWrite` is
    /// the platform's chance to mark the file as having come from another
    /// machine.
    public static List<string> Save(ClipboardItem item, string directory, Action<string>? afterWrite = null)
    {
        System.IO.Directory.CreateDirectory(directory);
        var saved = new List<string>();
        foreach (var f in item.Formats)
        {
            if (saved.Count >= FileFormats.MaxFiles) break;
            if (f.Inline is not { } bytes || FileFormats.RawName(f.Mime) is not { } raw) continue;
            var name = FileFormats.UniqueName(FileFormats.Sanitize(raw),
                n => System.IO.File.Exists(System.IO.Path.Combine(directory, n))
                     || System.IO.Directory.Exists(System.IO.Path.Combine(directory, n)));
            var path = System.IO.Path.Combine(directory, name);
            // CreateNew: if something took the name since the check, fail
            // rather than overwrite it.
            using (var fs = new System.IO.FileStream(path, System.IO.FileMode.CreateNew,
                                                     System.IO.FileAccess.Write, System.IO.FileShare.None))
                fs.Write(bytes, 0, bytes.Length);
            afterWrite?.Invoke(path);
            saved.Add(path);
        }
        return saved;
    }
}
