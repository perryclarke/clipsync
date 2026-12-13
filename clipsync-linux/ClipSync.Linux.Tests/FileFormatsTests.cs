using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ClipSync.Net;
using Xunit;

namespace ClipSync.Linux.Tests;

/// The same vectors are in clipsync-mac/Tests/ClipSyncTests/FileFormatsTests.swift.
/// A file must land under the same, safe name whichever platform receives
/// it; change both lists or neither.
public class FileFormatsTests
{
    private static readonly (string In, string Out)[] SanitizeVectors =
    {
        ("report.pdf", "report.pdf"),
        ("../../etc/passwd", "passwd"),
        ("C:\\Users\\x\\evil.exe", "evil.exe"),
        (".bashrc", "_bashrc"),
        ("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt"),
        ("name.\u0000t\u0007xt ", "name.txt"),
        ("CON", "_CON"),
        ("nul.txt", "_nul.txt"),
        ("console.txt", "console.txt"),
        ("", "file"),
        ("...", "file"),
        (" . ", "file"),
        ("dir/", "file"),
        ("r\u00e9sum\u00e9 \u5c65\u6b74\u66f8.docx", "r\u00e9sum\u00e9 \u5c65\u6b74\u66f8.docx"),
        ("  spaced out.txt", "spaced out.txt"),
        ("trailing.dot.", "trailing.dot"),
    };

    private static readonly (string Name, string Encoded)[] MimeVectors =
    {
        ("a b.txt", "a%20b.txt"),
        ("r\u00e9sum\u00e9.pdf", "r%C3%A9sum%C3%A9.pdf"),
        ("x_y-z.1", "x_y-z.1"),
        ("50%.txt", "50%25.txt"),
    };

    private static readonly string[] BadEncodings = { "%4", "%ZZ", "%FF", "%E2%82", "a%" };

    [Fact]
    public void SanitizeMatchesTheSharedVectors()
    {
        foreach (var (input, expected) in SanitizeVectors)
            Assert.Equal(expected, FileFormats.Sanitize(input));
    }

    [Fact]
    public void ASanitizedNameIsAlreadyClean()
    {
        foreach (var (_, expected) in SanitizeVectors)
            Assert.Equal(expected, FileFormats.Sanitize(expected));
    }

    [Fact]
    public void MimeEncodingMatchesTheSharedVectorsAndRoundTrips()
    {
        foreach (var (name, encoded) in MimeVectors)
        {
            Assert.Equal(FileFormats.Prefix + encoded, FileFormats.Mime(name));
            Assert.Equal(name, FileFormats.RawName(FileFormats.Mime(name)));
        }
    }

    [Fact]
    public void AMalformedNameIsRefused()
    {
        foreach (var bad in BadEncodings) Assert.Null(FileFormats.RawName(FileFormats.Prefix + bad));
        Assert.Null(FileFormats.RawName("text/plain"));
    }

    [Fact]
    public void AnOverlongNameIsCutToTheLimitKeepingItsExtension()
    {
        var name = FileFormats.Sanitize(new string('é', 150) + ".txt");
        Assert.Equal(new string('é', 98) + ".txt", name);
        Assert.True(Encoding.UTF8.GetByteCount(name) <= FileFormats.MaxNameBytes);
    }

    [Fact]
    public void AReceivedFileNeverTakesAnExistingName()
    {
        var taken = new HashSet<string> { "a.txt", "a 2.txt", "noext" };
        Assert.Equal("a 3.txt", FileFormats.UniqueName("a.txt", taken.Contains));
        Assert.Equal("noext 2", FileFormats.UniqueName("noext", taken.Contains));
        Assert.Equal("b.txt", FileFormats.UniqueName("b.txt", taken.Contains));
    }

    [Fact]
    public void APeerWithoutTheFileCapabilityGetsNoFiles()
    {
        var item = new ClipboardItem(1, new byte[32], 0, new List<ClipFormat>
        {
            new(FileFormats.Mime("a.txt"), 1, new byte[] { 1 }, null),
        }, null);
        Assert.True(item.HasFiles());
        Assert.Empty(item.WithoutFiles().Formats);
    }
}

public class FileTransferTests : IDisposable
{
    private readonly string _dir = System.IO.Directory.CreateTempSubdirectory("clipsync-xfer-").FullName;
    public void Dispose() { try { System.IO.Directory.Delete(_dir, true); } catch { } }

    private string Make(string name, int size)
    {
        var p = System.IO.Path.Combine(_dir, name);
        System.IO.File.WriteAllBytes(p, new byte[size]);
        return p;
    }

    private static ClipboardItem Item(params (string Name, byte[] Bytes)[] files) => new(1, new byte[32], 0,
        files.Select(f => new ClipFormat(FileFormats.Prefix + f.Name, (ulong)f.Bytes.Length, f.Bytes, null)).ToList(), null);

    [Fact]
    public void ReadStopsAtTheSizeLimitWithoutReadingWhatWillNotFit()
    {
        var skipped = new List<FileTransfer.Skipped>();
        var formats = FileTransfer.Read(new[] { Make("a", 600), Make("big", 600), Make("c", 300) }, 1000, skipped);
        Assert.Equal(new[] { FileFormats.Mime("a"), FileFormats.Mime("c") }, formats.Select(f => f.Mime));
        Assert.Equal("over the size limit", Assert.Single(skipped).Reason);
    }

    [Fact]
    public void ReadSkipsFoldersAndMissingFiles()
    {
        var skipped = new List<FileTransfer.Skipped>();
        var formats = FileTransfer.Read(new[] { _dir, System.IO.Path.Combine(_dir, "nope") }, 1000, skipped);
        Assert.Empty(formats);
        Assert.Equal(2, skipped.Count);
    }

    /// The name comes off the wire. Whatever it says, the file lands inside
    /// the directory it was given and nowhere else.
    [Theory]
    [InlineData("..%2F..%2Fescape.txt", "escape.txt")]
    [InlineData("%2Fetc%2Fpasswd", "passwd")]
    [InlineData("C%3A%5CWindows%5Cx.dll", "x.dll")]
    [InlineData(".hidden", "_hidden")]
    public void ASavedFileCannotLeaveItsDirectory(string encodedName, string expected)
    {
        var target = System.IO.Path.Combine(_dir, "in");
        var saved = Assert.Single(FileTransfer.Save(Item((encodedName, new byte[] { 9 })), target));
        Assert.Equal(System.IO.Path.Combine(target, expected), saved);
        Assert.Equal(new[] { saved }, System.IO.Directory.GetFiles(_dir, "*", System.IO.SearchOption.AllDirectories));
    }

    [Fact]
    public void SaveNeverOverwrites()
    {
        var target = System.IO.Path.Combine(_dir, "in");
        var first = FileTransfer.Save(Item(("a.txt", new byte[] { 1 })), target);
        var second = FileTransfer.Save(Item(("a.txt", new byte[] { 2 })), target);
        Assert.EndsWith("a.txt", first[0]);
        Assert.EndsWith("a 2.txt", second[0]);
        Assert.Equal(new byte[] { 1 }, System.IO.File.ReadAllBytes(first[0]));
    }

    [Fact]
    public void SaveIgnoresAMalformedNameAndFilesPastTheLimit()
    {
        var target = System.IO.Path.Combine(_dir, "in");
        Assert.Empty(FileTransfer.Save(Item(("%ZZ", new byte[] { 1 })), target));
        var many = Enumerable.Range(0, FileFormats.MaxFiles + 5).Select(i => ($"f{i}", new byte[] { 1 })).ToArray();
        Assert.Equal(FileFormats.MaxFiles, FileTransfer.Save(Item(many), target).Count);
    }
}

public class LinuxFileWriterTests : IDisposable
{
    private readonly string _dir = System.IO.Directory.CreateTempSubdirectory("clipsync-recv-").FullName;
    public void Dispose() { try { System.IO.Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void ReceivedFilesAreSavedAndOfferedAsFiles()
    {
        var backend = new FakeBackend();
        var writer = new ClipSync.Clipboard.ClipboardWriter(backend) { FilesDirectory = _dir };
        writer.Apply(new ClipboardItem(1, new byte[32], 0, new List<ClipFormat>
        {
            new(FileFormats.Mime("note one.txt"), 5, Encoding.UTF8.GetBytes("hello"), null),
        }, null));

        var path = System.IO.Path.Combine(_dir, "note one.txt");
        Assert.Equal("hello", System.IO.File.ReadAllText(path));
        var uri = new Uri(path).AbsoluteUri;
        Assert.Equal(uri + "\r\n", Encoding.UTF8.GetString(backend.LastWrite!["text/uri-list"]));
        Assert.Equal("copy\n" + uri, Encoding.UTF8.GetString(backend.LastWrite["x-special/gnome-copied-files"]));
    }
}
