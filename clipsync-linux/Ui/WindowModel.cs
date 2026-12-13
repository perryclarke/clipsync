using System;
using System.Collections.Generic;
using System.Linq;
using ClipSync.Net;
using ClipSync.Settings;

namespace ClipSync.Ui;

/// One device row in the window: what it says and which controls it gets.
internal sealed record DeviceRow(
    string Did,
    string Title,
    string Subtitle,
    bool OffersTrust,
    bool OffersSendSwitch,
    bool Sending,
    bool OffersHide,
    // Pairing (PROTOCOL.md §7). Code is the six digits as shown, "483 921".
    string? Code = null,
    bool OffersConfirm = false,
    bool OffersCancelPairing = false);

internal sealed record TrustedRow(string Did, string Title, string Subtitle);

internal sealed record HiddenRow(string Did, string Title);

internal sealed record ExcludedRow(string Key, string Title);

internal sealed record WindowContent(
    bool Paused,
    string DeviceName,
    string Fingerprint,
    IReadOnlyList<DeviceRow> Devices,
    IReadOnlyList<HiddenRow> Hidden,
    IReadOnlyList<ExcludedRow> Excluded,
    ContentPolicy Content,
    IReadOnlyList<TrustedRow> Trusted);

/// Maps daemon state to the window's rows and wording. Pure on purpose:
/// GTK is untestable here, and what regresses silently is the shape and
/// the words, so those live where the tests can reach them. MainWindow
/// renders this and adds nothing of its own.
internal static class WindowModel
{
    public const string PauseTitle = "Pause Syncing";
    public const string PauseSubtitle =
        "Nothing is sent or received while paused.";
    public const string SendNowTitle = "Send Clipboard Now";
    public const string SendNowSubtitle =
        "Sends what is on the clipboard, even with automatic sending off.";
    public const string SendNowButton = "Send";

    public const string ContentTitle = "Content";
    public const string AutoSendTitle = "Send copies automatically";
    public const string AutoSendSubtitle =
        "When off, nothing is sent until you choose Send Clipboard Now.";
    public const string TextOnlyTitle = "Sync text only";
    public const string TextOnlySubtitle =
        "Images, formatted text and files stay on this computer.";
    public const string MaxSizeTitle = "Largest item to sync";
    public const string MaxSizeSubtitle = "Anything larger that you copy is not sent.";
    public const string PrivateTitle = "Sync items marked private";
    public const string PrivateSubtitle =
        "Password managers mark what they copy as private. Off, those copies " +
        "stay on this computer. On, they are sent, and kept out of clipboard " +
        "history on the devices that receive them.";

    public const string TrustedTitle = "Trusted devices";
    public const string NoTrusted = "Devices you trust appear here.";
    public const string ForgetLabel = "Forget…";
    public const string ForgetConfirm = "Forget";
    public const string ForgetBody =
        "This computer will stop syncing with it. To reconnect, trust it " +
        "again here and confirm the pairing code on both devices.";
    public static string ForgetHeading(string name) => $"Forget {name}?";

    public const string CodesMatchLabel = "Codes match";
    public static string SizeLabel(int mb) => $"{mb} MB";
    public const string DevicesTitle = "Devices";
    public const string HiddenTitle = "Hidden devices";
    public const string NoDevices = "No devices found";
    public const string TrustLabel = "Trust";
    public const string ShowLabel = "Show";
    public const string HideTooltip = "Hide this device";
    public const string SendTooltip = "Sync with this device";

    public const string ExcludedTitle = "Excluded apps";
    // The first sentence matches the other platforms word for word; the
    // second is the Linux caveat from the README.
    public const string ExcludedDescription =
        "Items copied while these apps are in the foreground are not sent to " +
        "your other devices. Apps are matched by WM_CLASS, so this covers " +
        "X11 and XWayland apps only.";
    public const string NoExclusions = "No apps excluded. Everything you copy is synced.";
    public const string ExcludePlaceholder = "WM_CLASS, e.g. org.keepassxc.KeePassXC";
    public const string AddLabel = "Add";
    public const string RemoveTooltip = "Remove";

    public const string GeneralTitle = "General";
    public const string LoginTitle = "Start ClipSync when you sign in";
    public const string StartOverLabel = "Start over…";
    public const string StartOverHeading = "Start over?";
    // Same wording as the other platforms, with "computer" where they say
    // "PC" / "Mac".
    public const string StartOverBody =
        "ClipSync will forget every trusted device, hidden device, excluded " +
        "app and paused peer on this computer, then restart as it was when " +
        "first installed.\n\nThis computer keeps its identity, and other " +
        "devices are not told: to reconnect, both sides will need to trust " +
        "each other again.";
    public const string StartOverConfirm = "Start over";
    public const string CancelLabel = "Cancel";

    // Debug. macOS and Windows hide this section unless Settings is opened
    // with Option/Alt held; here it is always shown, because a tray-menu
    // activation over StatusNotifierItem carries no modifier state to read.
    public const string DebugTitle = "Debug";
    public const string DebugLoggingTitle = "Debug logging";
    // Same promise as the other platforms: metadata only. That is what
    // makes a log safe to send to someone.
    public const string DebugLoggingSubtitle =
        "Records network and protocol activity. Never includes what you " +
        "copied, or key material.";
    // Unlike the others there is no file to open: the daemon logs to stderr,
    // which systemd captures. So hand over the command that reads it.
    public const string DebugLogTitle = "Log";
    public const string DebugLogSubtitle =
        "Diagnostics go to the systemd journal, not a file.";
    public const string DebugCopyLabel = "Copy command";
    public const string DebugLogCommand = "journalctl --user -u clipsync -f";

    public static WindowContent Build(TrayState state, string deviceName, string fingerprint)
    {
        var hiddenDids = state.Hidden.Select(h => h.DidHex)
                                     .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var devices = state.Peers
            .Where(p => !hiddenDids.Contains(p.DidHex))
            .Select(p => Row(p, state.IsMuted(p.DidHex)))
            .ToList();

        var hidden = state.Hidden
            .Select(h => new HiddenRow(h.DidHex, h.Name))
            .ToList();

        var excluded = state.Excluded
            .Select(a => new ExcludedRow(a.Key, a.DisplayName))
            .ToList();

        var trusted = (state.Trusted ?? Array.Empty<Security.TrustStore.Entry>())
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => new TrustedRow(t.DidHex.ToLowerInvariant(), t.Name,
                                        t.DidHex[..Math.Min(8, t.DidHex.Length)].ToLowerInvariant()))
            .ToList();

        return new WindowContent(state.Paused, deviceName, fingerprint,
                                 devices, hidden, excluded,
                                 state.Content ?? new ContentPolicy(), trusted);
    }

    private static DeviceRow Row(Peer peer, bool muted)
    {
        if (peer.State == PeerState.Confirming)
        {
            // Connected but not paired: the row is about the code and
            // nothing else, so it offers no sync switch and no hide.
            var hasCode = peer.PairingCode is not null
                          && peer.Pairing is PairPhase.AwaitingUser or PairPhase.AwaitingPeer;
            return new DeviceRow(
                Did: peer.DidHex,
                Title: peer.Name,
                Subtitle: peer.Pairing switch
                {
                    PairPhase.NeedsUpdate => $"Update ClipSync on {peer.Name} to pair with it.",
                    PairPhase.AwaitingUser => $"Check that {peer.Name} shows the same code.",
                    PairPhase.AwaitingPeer => $"Waiting for {peer.Name} to confirm.",
                    _ => "Pairing…",
                },
                OffersTrust: false,
                OffersSendSwitch: false,
                Sending: false,
                OffersHide: false,
                Code: hasCode ? Pairing.Display(peer.PairingCode!) : null,
                OffersConfirm: peer.Pairing == PairPhase.AwaitingUser,
                OffersCancelPairing: true);
        }

        var pending = peer.State == PeerState.Pending;
        return new DeviceRow(
            Did: peer.DidHex,
            Title: peer.Name,
            Subtitle: Describe(peer, muted),
            OffersTrust: pending,
            OffersSendSwitch: !pending,
            Sending: !muted,
            // Every row can be hidden. The other platforms only offer hide
            // on pending peers; here a trusted machine can be hidden too —
            // hiding stays display-only (it keeps syncing), it is just not
            // listed. A deliberate deviation, noted in HANDOFF.md.
            OffersHide: true);
    }

    /// Subtitle wording. The fingerprint is on the pending row because
    /// eyeballing it against the other device is the only verification
    /// two-sided TOFU offers. A muted peer reads "Paused" rather than
    /// "Online": the reason nothing reaches it is the mute, not the
    /// network.
    private static string Describe(Peer peer, bool muted) => peer.State switch
    {
        PeerState.Pending => $"Waiting to be trusted — {peer.DidHex[..8]}",
        _ when muted => "Paused",
        PeerState.Online => peer.Version is { } v ? $"Online, {v}" : "Online",
        PeerState.Looking => "Looking…",
        _ => "Offline",
    };
}
