import SwiftUI

/// The status-item popover (`menuBarExtraStyle(.window)`): a custom card,
/// not the native menu, so it can carry the same affordances as the
/// Windows tray popup — a header with this Mac's identity, peer rows with a
/// coloured status dot and an inline pause/trust control, and icon action
/// rows. Unlike a menu it stays open across clicks, so pausing a peer
/// doesn't dismiss it.
struct MenuBarView: View {
    @EnvironmentObject var coordinator: AppCoordinator

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
                .padding(.horizontal, 8)
                .padding(.top, 4)
                .padding(.bottom, 8)

            Divider()

            peersSection
                .padding(.vertical, 6)

            Divider()

            VStack(alignment: .leading, spacing: 2) {
                MenuActionRow(icon: "gearshape", title: "Settings…") {
                    // Option held on this click reveals the Debug section —
                    // read here, at the moment of the click, rather than
                    // stored anywhere.
                    let option = NSEvent.modifierFlags.contains(.option)
                    SettingsWindowController.shared.show(coordinator: coordinator,
                                                         debug: option)
                }
                MenuActionRow(icon: "paperplane", title: "Send Clipboard Now") {
                    coordinator.sendClipboardNow()
                }
                MenuActionRow(icon: coordinator.globalPaused ? "play.fill" : "pause.fill",
                              title: coordinator.globalPaused ? "Resume syncing" : "Pause syncing") {
                    coordinator.setGlobalPause(!coordinator.globalPaused)
                }
                MenuActionRow(icon: "power", title: "Quit ClipSync", shortcut: "q") {
                    NSApp.terminate(nil)
                }
            }
            .padding(.vertical, 6)
        }
        .padding(6)
        .frame(width: 300)
    }

    // MARK: Header

    private var header: some View {
        HStack(alignment: .firstTextBaseline) {
            Text("ClipSync")
                .font(.headline)
            if coordinator.globalPaused {
                Text("Paused")
                    .font(.caption2.weight(.semibold))
                    .foregroundStyle(.white)
                    .padding(.horizontal, 6)
                    .padding(.vertical, 1)
                    .background(Color.orange, in: Capsule())
            }
            Spacer()
            Text("\(myFingerprint) / \(myVersion)")
                .font(.caption.monospaced())
                .foregroundStyle(.secondary)
        }
    }

    // MARK: Peers

    @ViewBuilder
    private var peersSection: some View {
        // visiblePeers, not peerList: hidden devices keep discovery and
        // trust state underneath, they just get no row here.
        if coordinator.visiblePeers.isEmpty {
            HStack(spacing: 8) {
                ProgressView().controlSize(.small)
                Text("Looking for peers on the local network…")
                    .foregroundStyle(.secondary)
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 4)
        } else {
            VStack(spacing: 2) {
                ForEach(coordinator.visiblePeers) { peer in
                    peerRow(peer)
                }
            }
        }
    }

    @ViewBuilder
    private func peerRow(_ peer: Peer) -> some View {
        if peer.state == .confirming {
            confirmingRow(peer)
        } else {
            ordinaryRow(peer)
        }
    }

    /// A device that is connected but not yet paired. The code is the whole
    /// point of the row, so it gets the room: the user is about to read it
    /// off one screen and find it on another.
    @ViewBuilder
    private func confirmingRow(_ peer: Peer) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Circle().fill(Color.blue).frame(width: 8, height: 8)
                    .accessibilityHidden(true)
                Text(peer.name).fontWeight(.medium).lineLimit(1).truncationMode(.tail)
                Spacer()
            }
            switch peer.pairing {
            case .needsUpdate:
                Text("Update ClipSync on \(peer.name) to pair with it.")
                    .font(.caption).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                HStack {
                    Spacer()
                    Button("Cancel") { coordinator.forgetDevice(peer.didHex) }
                        .controlSize(.small)
                }
            case .awaitingUser, .awaitingPeer:
                Text(peer.pairing == .awaitingUser
                     ? "Check that \(peer.name) shows the same code."
                     : "Waiting for \(peer.name) to confirm.")
                    .font(.caption).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                Text(Pairing.display(peer.pairingCode ?? ""))
                    .font(.system(size: 26, weight: .semibold, design: .monospaced))
                    .frame(maxWidth: .infinity, alignment: .center)
                    .textSelection(.disabled)
                    .accessibilityLabel("Pairing code \((peer.pairingCode ?? "").map(String.init).joined(separator: " "))")
                HStack {
                    Spacer()
                    Button("Cancel") { coordinator.cancelPairing(peer.didHex) }
                        .controlSize(.small)
                    if peer.pairing == .awaitingUser {
                        Button("Codes match") { coordinator.confirmPairing(peer.didHex) }
                            .buttonStyle(.borderedProminent)
                            .controlSize(.small)
                    }
                }
            default:
                HStack(spacing: 6) {
                    ProgressView().controlSize(.small)
                    Text("Pairing…").font(.caption).foregroundStyle(.secondary)
                }
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .background(Color.blue.opacity(0.08), in: RoundedRectangle(cornerRadius: 6))
    }

    @ViewBuilder
    private func ordinaryRow(_ peer: Peer) -> some View {
        let paused = coordinator.isPeerPaused(peer.didHex)
        HStack(spacing: 8) {
            Circle()
                .fill(stateColor(peer, paused: paused))
                .frame(width: 8, height: 8)
                // Decorative: the subtitle states the same status in words,
                // so the colour dot would only be read out twice.
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 1) {
                Text(peer.name)
                    .fontWeight(.medium)
                    .lineLimit(1)
                    .truncationMode(.tail)
                subtitle(peer, paused: paused)
                    .foregroundStyle(.secondary)
            }
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(rowAccessibilityLabel(peer, paused: paused))
            Spacer()
            if peer.state == .pending {
                Button("Trust") { coordinator.trust(didHex: peer.didHex) }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .accessibilityLabel("Trust \(peer.name)")
                // The other verb an untrusted machine needs: not mine,
                // stop showing it. Same slashed-eye affordance a password
                // field's hide control uses; the device moves to the
                // settings window's Hidden devices list.
                Button {
                    coordinator.hidePeer(peer.didHex, name: peer.name)
                } label: {
                    Image(systemName: "eye.slash")
                        .font(.system(size: 10, weight: .bold))
                        .frame(width: 26, height: 20)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .help("Hide \(peer.name) from this list")
                .accessibilityLabel("Hide \(peer.name) from this list")
            } else {
                Button {
                    coordinator.setPeerPaused(peer.didHex, paused: !paused)
                } label: {
                    Image(systemName: paused ? "play.fill" : "pause.fill")
                        .font(.system(size: 10, weight: .bold))
                        .frame(width: 26, height: 20)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .help(paused ? "Resume syncing with \(peer.name)"
                             : "Pause syncing with \(peer.name)")
                .accessibilityLabel(paused ? "Resume syncing with \(peer.name)"
                                           : "Pause syncing with \(peer.name)")
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 4)
    }

    /// Three states, three colours, used for both the dot and the word it
    /// sits beside so the row reads as one thing: **green** when data can
    /// flow, **blue** when the device is waiting on the user to do
    /// something, **orange** for every reason it isn't syncing — paused,
    /// still linking up, off. The specific reason is always written out
    /// next to it, so the colour never carries meaning on its own.
    private func stateColor(_ peer: Peer, paused: Bool) -> Color {
        if paused && peer.state == .online { return .orange }
        switch peer.state {
        case .online:  return .green
        case .pending, .confirming: return .blue
        case .looking, .offline: return .orange
        }
    }

    private func subtitle(_ peer: Peer, paused: Bool) -> Text {
        // State, then the fingerprint (for eyeball-checking against the
        // other machine when pairing) and the version it reported, in the
        // same "<id> / <version>" shape as this Mac's header line. That half
        // uses the header's monospaced font and stays in the row's muted
        // grey — only the state word is coloured, so the eye goes to the one
        // part that changes. A peer that hasn't connected has no version
        // yet, so its version is dropped.
        let mono = Font.caption.monospaced()
        var line = Text(stateLabel(peer, paused: paused))
            .font(.caption)
            .foregroundColor(stateColor(peer, paused: paused))
            + Text(" • ").font(.caption)
            + Text(peer.fingerprintShort).font(mono)
        if let v = peer.version {
            line = line + Text(" / ").font(mono) + Text(v).font(mono)
        }
        return line
    }

    private func rowAccessibilityLabel(_ peer: Peer, paused: Bool) -> String {
        var parts = [peer.name, stateLabel(peer, paused: paused)
            .replacingOccurrences(of: "…", with: "")]
        if let v = peer.version {
            parts.append(v == myVersion ? "version \(v)"
                                        : "version \(v), different from this Mac")
        }
        return parts.joined(separator: ", ")
    }

    private func stateLabel(_ peer: Peer, paused: Bool) -> String {
        // A muted online peer reads "Paused", because the reason nothing
        // reaches it is the mute, not the network.
        if paused && peer.state == .online { return "Paused" }
        switch peer.state {
        case .online:  return "Online"
        case .pending: return "Waiting to be trusted"
        case .confirming: return "Pairing"
        case .looking: return "Looking…"
        case .offline: return "Offline"
        }
    }

    private var myFingerprint: String {
        String(Identity.shared.didHex.prefix(8))
    }

    private var myVersion: String { AppVersion.current }
}

/// A full-width action row with a leading icon that highlights on hover —
/// the popover analogue of a menu item. A plain Button can't hold the hover
/// state, so this wraps one.
private struct MenuActionRow: View {
    let icon: String
    let title: String
    /// A ⌘-key equivalent, applied when the popover is the focused window —
    /// the same scope the native menu's shortcut had (only while open).
    var shortcut: KeyEquivalent? = nil
    let action: () -> Void
    @State private var hovering = false

    @ViewBuilder
    var body: some View {
        if let shortcut {
            button.keyboardShortcut(shortcut, modifiers: .command)
        } else {
            button
        }
    }

    private var button: some View {
        Button(action: action) {
            HStack(spacing: 10) {
                Image(systemName: icon)
                    .frame(width: 18)
                    .foregroundStyle(.secondary)
                Text(title)
                Spacer()
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5)
            .contentShape(Rectangle())
            .background(hovering ? Color.primary.opacity(0.08) : .clear,
                        in: RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}
