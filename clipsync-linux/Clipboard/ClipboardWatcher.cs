using System;
using System.Collections.Generic;
using System.Text;
using ClipSync.Net;
using ClipSync.Platform;
using ClipSync.Security;
using ClipSync.Settings;

namespace ClipSync.Clipboard;

/// Turns local clipboard changes into ClipboardItems for the peers.
public sealed class ClipboardWatcher
{
    public Action<ClipboardItem>? OnLocalCopy;

    /// Whether anyone would be sent a copy made right now. When nobody
    /// would, the selection is not converted at all: each conversion makes
    /// the owning app render that target, which for a large image is real
    /// work done for no one.
    public Func<bool>? HasRecipients;

    private readonly IClipboardBackend _backend;
    private readonly ClipboardWriter _writer;
    private readonly byte[] _localDid;
    private readonly AppSettings _settings;
    private readonly SelectionSource _source = new();
    private ulong _seq = 1;

    /// The local device id is passed in rather than read from
    /// Identity.Current: the watcher is otherwise pure logic over an offer,
    /// and reaching for a static makes it untestable without a keychain and
    /// a real identity on disk.
    public ClipboardWatcher(IClipboardBackend backend, ClipboardWriter writer, byte[] localDid,
                            AppSettings settings)
    {
        _backend = backend;
        _writer = writer;
        _localDid = localDid;
        _settings = settings;
    }

    public void Start() => _backend.Start(OnSelection);

    private void OnSelection(IClipboardOffer offer)
    {
        try
        {
            var copiedAt = DateTime.UtcNow;
            var available = new HashSet<string>(offer.MimeTypes, StringComparer.Ordinal);
            var formats = new List<ClipFormat>();

            // Every exit logs: "no line" must never be the evidence for
            // anything, because it looks the same as the change never
            // reaching this method.
            if (ClipboardFormats.IsConcealed(available, offer.Receive))
            {
                Identity.Log("ClipboardWatcher: change is marked as a password-manager secret, not sending");
                return;
            }
            if (HasRecipients is { } any && !any())
            {
                Identity.Log("ClipboardWatcher: change has nobody to go to, not reading it");
                return;
            }

            foreach (var canonical in ClipboardFormats.Wanted)
            {
                foreach (var target in canonical.SourceTargets)
                {
                    if (!available.Contains(target)) continue;
                    var bytes = offer.Receive(target);

                    // An offered target that yields nothing is normal here,
                    // not a failure: X clients advertise types they cannot
                    // actually produce. Fall through to the next alias.
                    if (bytes is null || bytes.Length == 0) continue;

                    formats.Add(new ClipFormat(canonical.Mime, (ulong)bytes.Length, bytes, null));
                    break;
                }
            }

            if (formats.Count == 0) return;

            var item = new ClipboardItem(
                _seq++,
                _localDid,
                (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                formats,
                null);

            // Loop suppression first: this change may be the echo of our own
            // write coming back through the compositor's selection bridge.
            if (_writer.ConsumeRecentWrite(item.CanonicalHash()))
            {
                Identity.Log($"ClipboardWatcher: suppressed echo of our own write " +
                             $"({formats.Count} format(s))");
                return;
            }

            // Suppress transmission only. The item is already in this
            // machine's clipboard and stays there — excluding an app stops
            // it leaving, it does not stop you pasting locally.
            _source.Set(offer.SourceApp);
            if (SuppressionPolicy.ShouldSuppress(_source, _settings, copiedAt, out var excluded))
            {
                Identity.Log($"ClipboardWatcher: not sending item from {excluded!.DisplayName} " +
                             $"({formats.Count} format(s)) — app is excluded");
                return;
            }

            Identity.Log($"ClipboardWatcher: local copy seq={item.Seq} " +
                         $"[{string.Join(", ", formats.ConvertAll(f => $"{f.Mime} {f.Size}B"))}]" +
                         $" source={offer.SourceApp ?? "<unidentifiable>"}");

            OnLocalCopy?.Invoke(item);
        }
        catch (Exception ex)
        {
            Identity.Log($"ClipboardWatcher: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
