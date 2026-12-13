using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinClipboard = Windows.ApplicationModel.DataTransfer.Clipboard;
using ClipSync.Net;
using ClipSync.Security;
using ClipSync.Settings;

namespace ClipSync.Clipboard;

/// Listens for Clipboard.ContentChanged and emits a ClipboardItem for
/// each local copy. The writer tells us when we ourselves just applied a
/// remote item so we can suppress the resulting echo.
public sealed class ClipboardWatcher
{
    public Action<ClipboardItem>? OnLocalCopy;

    /// Whether anyone would be sent a copy made right now. When nobody
    /// would, the clipboard is not read at all: reading makes the owning
    /// app render every format, which for a large image is real work done
    /// for no one.
    public Func<bool>? HasRecipients;

    /// Whether any recipient would save a copied file. When none would the
    /// files are not read.
    public Func<bool>? RecipientsTakeFiles;

    private readonly ClipboardWriter _writer;
    private readonly ForegroundTracker _foreground;
    private readonly AppSettings _settings;
    private ulong _seq = 1;

    public ClipboardWatcher(ClipboardWriter writer, ForegroundTracker foreground, AppSettings settings)
    {
        _writer = writer;
        _foreground = foreground;
        _settings = settings;
    }

    public void Start()
    {
        // Timestamp here, synchronously: OnChangedAsync awaits several
        // WinRT calls, so by the time it has an item the user may have
        // switched apps. This is the only trustworthy anchor to the copy.
        WinClipboard.ContentChanged += async (_, _) =>
        {
            var copiedAt = DateTime.UtcNow;
            await OnChangedAsync(copiedAt, manual: false);
        };
    }

    /// Send what is on the clipboard now, because the user asked: the Send
    /// Clipboard Now command. It overrides the two things that are about
    /// *not being asked* — automatic sending being off, and the copy having
    /// come from an excluded app — and nothing else. Must be called on the
    /// UI thread, like every clipboard read.
    public void SendNow() => _ = OnChangedAsync(DateTime.UtcNow, manual: true);

    private async Task OnChangedAsync(DateTime copiedAt, bool manual)
    {
        try
        {
            var view = WinClipboard.GetContent();
            var policy = _settings.Content;

            // Every exit logs: "no line" must never be the evidence for
            // anything, because it looks the same as the change never
            // reaching this method.

            // Our own write of a remote item, recognised by the marker format
            // the writer adds. Checked before anything is read: it is the
            // common case on a receiving machine, it needs no bytes and no
            // hash, and unlike the hash it survives Windows handing back an
            // image or HTML in a different encoding from the one written.
            if (ClipboardMarkers.IsOwnWrite(view) && !manual)
            {
                Identity.Log("ClipboardWatcher: change is our own write, not sending");
                return;
            }
            var concealed = await ClipboardMarkers.IsConcealedAsync(view);
            if (concealed && !policy.SyncPrivate)
            {
                Identity.Log("ClipboardWatcher: change is excluded from clipboard history by its owner, not sending");
                return;
            }
            if (!policy.AutoSend && !manual)
            {
                Identity.Log("ClipboardWatcher: change held, automatic sending is off");
                return;
            }
            if (HasRecipients is { } any && !any())
            {
                Identity.Log("ClipboardWatcher: change has nobody to go to, not reading it");
                return;
            }

            var formats = new List<ClipFormat>();

            // Copied files: their contents travel, and nothing else on the
            // clipboard does (Explorer also offers the paths as text, which
            // would only replace the files on the far clipboard).
            if (view.Contains(StandardDataFormats.StorageItems))
            {
                if (policy.TextOnly || !(RecipientsTakeFiles?.Invoke() ?? true))
                {
                    Identity.Log("ClipboardWatcher: copied files not read (text only, or no peer takes files)");
                    return;
                }
                var paths = new List<string>();
                foreach (var storageItem in await view.GetStorageItemsAsync())
                    if (!string.IsNullOrEmpty(storageItem.Path)) paths.Add(storageItem.Path);
                var skipped = new List<FileTransfer.Skipped>();
                // Off the UI thread: this is file I/O, up to the size limit.
                formats = await Task.Run(() => FileTransfer.Read(paths, policy.MaxItemBytes, skipped));
                // Never the names: a file name is content.
                foreach (var s in skipped) Identity.Log($"ClipboardWatcher: a copied file was not sent ({s.Reason})");
                if (formats.Count == 0)
                {
                    Identity.Log("ClipboardWatcher: none of the copied files could be sent");
                    return;
                }
            }

            var files = formats.Count > 0;
            if (!files && view.Contains(StandardDataFormats.Text))
            {
                var s = await view.GetTextAsync();
                var bytes = System.Text.Encoding.UTF8.GetBytes(s);
                formats.Add(new ClipFormat("text/plain;charset=utf-8", (ulong)bytes.Length, bytes, null));
            }
            // "Sync text only": plain text, not even its rich siblings.
            if (!files && !policy.TextOnly && view.Contains(StandardDataFormats.Html))
            {
                // Windows holds HTML as CF_HTML: the markup wrapped in a
                // header of byte offsets. On the wire text/html is the
                // markup alone, which is what the other platforms hold.
                var cfHtml = await view.GetHtmlFormatAsync();
                var fragment = HtmlFormatHelper.GetStaticFragment(cfHtml);
                if (!string.IsNullOrEmpty(fragment))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(fragment);
                    formats.Add(new ClipFormat("text/html", (ulong)bytes.Length, bytes, null));
                }
            }
            if (!files && !policy.TextOnly && view.Contains(StandardDataFormats.Bitmap))
            {
                if (await ReadImageAsync(view) is { } image) formats.Add(image);
            }

            if (formats.Count == 0)
            {
                Identity.Log("ClipboardWatcher: change had no formats we carry");
                return;
            }

            var item = new ClipboardItem(
                _seq++,
                Identity.Current.Did,
                (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                formats,
                null,
                concealed);

            // Second line of loop suppression, for a write of ours that came
            // back without its marker (a clipboard manager re-publishing it).
            if (!manual && !files && _writer.ConsumeRecentWrite(item.CanonicalHash()))
            {
                Identity.Log("ClipboardWatcher: change matches a recent write of ours, not sending");
                return;
            }

            // Suppress transmission only — the item is already in the
            // local clipboard and Win+V, and we deliberately leave it
            // there. An unresolved source app falls open and is sent.
            // The decision itself lives in Core so it can be tested; this
            // call site only logs and returns.
            if (SuppressionPolicy.ShouldSuppress(_foreground, _settings, copiedAt, out var source) && !manual)
            {
                Identity.Log($"ClipboardWatcher: suppressed item from {source!.DisplayName} " +
                             $"({item.Formats.Count} formats)");
                return;
            }

            Identity.Log($"ClipboardWatcher: sending item ({item.Formats.Count} formats" +
                         (item.Sensitive ? ", marked private" : "") + (manual ? ", on request" : "") + ")");
            OnLocalCopy?.Invoke(item);
        }
        catch (Exception ex)
        {
            // Clipboard APIs throw transiently (another process has it open).
            Identity.Log($"ClipboardWatcher: {ex.GetType().Name} reading the clipboard, change not sent");
        }
    }

    /// The clipboard image as a wire format. Windows hands back whatever
    /// container the bitmap was stored in, usually an uncompressed BMP, so
    /// anything that is not already PNG or JPEG is re-encoded as PNG: that
    /// is what the format is labelled as, what the other platforms can
    /// paste, and a fraction of the size.
    private static async Task<ClipFormat?> ReadImageAsync(DataPackageView view)
    {
        var reference = await view.GetBitmapAsync();
        using var source = await reference.OpenReadAsync();
        if (source.Size == 0 || source.Size > StreamPlanner.MaxItemBytes * 4)
        {
            Identity.Log($"ClipboardWatcher: image of {source.Size} bytes not read");
            return null;
        }

        var raw = new byte[source.Size];
        using (var reader = new DataReader(source.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)source.Size);
            reader.ReadBytes(raw);
        }

        if (raw.Length >= 8 && raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47)
            return new ClipFormat("image/png", (ulong)raw.Length, raw, null);
        if (raw.Length >= 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
            return new ClipFormat("image/jpeg", (ulong)raw.Length, raw, null);

        source.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(source);
        using var bitmap = await decoder.GetSoftwareBitmapAsync();
        using var encoded = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        var png = new byte[encoded.Size];
        using (var reader = new DataReader(encoded.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)encoded.Size);
            reader.ReadBytes(png);
        }
        return new ClipFormat("image/png", (ulong)png.Length, png, null);
    }
}
