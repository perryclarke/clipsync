using System;
using System.Collections.Generic;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using WinClipboard = Windows.ApplicationModel.DataTransfer.Clipboard;
using ClipSync.Net;
using ClipSync.Security;

namespace ClipSync.Clipboard;

/// Applies remote ClipboardItems to the local clipboard.
public sealed class ClipboardWriter
{
    private readonly object _lock = new();
    private readonly List<(byte[] Hash, DateTime Expiry)> _recent = new();

    public void Apply(ClipboardItem item)
    {
        try
        {
            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            bool hasContent = false;
            var written = new List<ClipFormat>();

            foreach (var f in item.Formats)
            {
                if (f.Inline is null) continue;
                switch (f.Mime)
                {
                    case "text/plain;charset=utf-8":
                    case "text/plain":
                        pkg.SetText(System.Text.Encoding.UTF8.GetString(f.Inline));
                        hasContent = true;
                        written.Add(f);
                        break;
                    case "text/html":
                        // The wire carries the markup alone; Windows wants
                        // it wrapped as CF_HTML.
                        pkg.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(
                            System.Text.Encoding.UTF8.GetString(f.Inline)));
                        hasContent = true;
                        written.Add(f);
                        break;
                    case "image/png":
                    case "image/jpeg":
                        var ms = new InMemoryRandomAccessStream();
                        using (var writer = new DataWriter(ms.GetOutputStreamAt(0)))
                        {
                            writer.WriteBytes(f.Inline);
                            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
                        }
                        pkg.SetBitmap(RandomAccessStreamReference.CreateFromStream(ms));
                        hasContent = true;
                        written.Add(f);
                        break;
                    default:
                        // Skip unsupported MIME types — DataPackage.SetData
                        // only accepts WinRT-compatible values.
                        Identity.Log($"ClipboardWriter: skipping unsupported mime={f.Mime}");
                        break;
                }
            }

            if (!hasContent)
            {
                Identity.Log($"ClipboardWriter: nothing writable in item seq={item.Seq}");
                return;
            }

            // The marker is how the watcher knows this change is ours without
            // reading it back. The hashes stay as a fallback for a clipboard
            // manager that re-publishes the item without the marker — and
            // two are stamped, because formats this clipboard cannot hold
            // were dropped above and what comes back is the *smaller* item,
            // whose hash is not the original's. Stamping only the original
            // is what made 0.8 echo every rich copy back to its sender.
            pkg.SetData(ClipboardMarkers.OwnWrite, "1");
            lock (_lock)
            {
                var expiry = DateTime.UtcNow.AddSeconds(5);
                _recent.Add((item.CanonicalHash(), expiry));
                if (written.Count != item.Formats.Count)
                    _recent.Add((new ClipboardItem(item.Seq, item.OriginDid, item.TsMs, written, null)
                        .CanonicalHash(), expiry));
            }

            // Clipboard APIs must be called on the UI thread.
            App.UIDispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (item.Sensitive)
                    {
                        // Passed on as it was marked where it was copied:
                        // kept out of Win+V history and the cloud clipboard.
                        WinClipboard.SetContentWithOptions(pkg, new ClipboardContentOptions
                        {
                            IsAllowedInHistory = false,
                            IsRoamable = false,
                        });
                    }
                    else
                    {
                        WinClipboard.SetContent(pkg);
                    }
                    WinClipboard.Flush();
                    Identity.Log($"ClipboardWriter: applied item seq={item.Seq}");
                }
                catch (Exception ex2)
                {
                    Identity.Log($"ClipboardWriter dispatch error: {ex2.GetType().Name}: {ex2.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Identity.Log($"ClipboardWriter.Apply error: {ex.GetType().Name}: {ex.Message} HResult=0x{ex.HResult:X8}");
        }
    }

    public bool ConsumeRecentWrite(byte[] hash)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            _recent.RemoveAll(r => r.Expiry < now);
            var idx = _recent.FindIndex(r => r.Hash.SequenceEqual(hash));
            if (idx < 0) return false;
            _recent.RemoveAt(idx);
            return true;
        }
    }
}
