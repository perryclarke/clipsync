import AppKit
import Carbon.HIToolbox

/// The system-wide shortcut for Send Clipboard Now: ⌃⌥⌘V.
///
/// Registered through Carbon's hot-key API, which is still the only way to
/// get a global shortcut without asking for Accessibility or Input
/// Monitoring permission: the system delivers just this one chord, and the
/// app never sees any other keystroke.
final class SendNowHotKey {
    static let shared = SendNowHotKey()

    /// How the shortcut is written in the UI.
    static let display = "⌃⌥⌘V"

    private var hotKey: EventHotKeyRef?
    private var handler: EventHandlerRef?
    private var action: (() -> Void)?

    func install(_ action: @escaping () -> Void) {
        guard hotKey == nil else { return }
        self.action = action

        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard),
                                 eventKind: UInt32(kEventHotKeyPressed))
        let status = InstallEventHandler(GetApplicationEventTarget(), { _, _, userData in
            guard let userData else { return noErr }
            let me = Unmanaged<SendNowHotKey>.fromOpaque(userData).takeUnretainedValue()
            DispatchQueue.main.async { me.action?() }
            return noErr
        }, 1, &spec, Unmanaged.passUnretained(self).toOpaque(), &handler)
        guard status == noErr else {
            Log.write("hot key: could not install handler (%d)", status)
            return
        }

        let id = EventHotKeyID(signature: OSType(0x434C5053) /* 'CLPS' */, id: 1)
        let modifiers = UInt32(controlKey | optionKey | cmdKey)
        let registered = RegisterEventHotKey(UInt32(kVK_ANSI_V), modifiers, id,
                                             GetApplicationEventTarget(), 0, &hotKey)
        // Both outcomes are logged: another app holding the chord is the
        // one reason the shortcut would do nothing, and nothing else says so.
        if registered == noErr {
            Log.write("hot key: %@ registered", Self.display)
        } else {
            Log.write("hot key: %@ not registered (%d), probably taken by another app", Self.display, registered)
        }
    }
}
