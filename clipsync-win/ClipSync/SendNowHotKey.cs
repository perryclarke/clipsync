using System;
using System.Runtime.InteropServices;
using System.Threading;
using ClipSync.Security;

namespace ClipSync;

/// The system-wide shortcut for Send Clipboard Now: Ctrl+Alt+Shift+V.
///
/// RegisterHotKey with a null window posts WM_HOTKEY to the registering
/// thread's message queue, so this owns one small thread whose whole job is
/// to sit in GetMessage. That keeps it out of the WinUI window procedure
/// entirely: no subclassing, and nothing to unhook.
public sealed class SendNowHotKey : IDisposable
{
    /// How the shortcut is written in the UI.
    public const string Display = "Ctrl+Alt+Shift+V";

    private const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_NOREPEAT = 0x4000;
    private const uint VK_V = 0x56;
    private const uint WM_HOTKEY = 0x0312, WM_QUIT = 0x0012;
    private const int HotKeyId = 1;

    private Thread? _thread;
    private uint _threadId;

    /// `pressed` is raised on the hot-key thread; the caller marshals.
    public void Install(Action pressed)
    {
        if (_thread is not null) return;
        var started = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            var ok = RegisterHotKey(IntPtr.Zero, HotKeyId,
                                    MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_V);
            // Both outcomes are logged: another app holding the chord is the
            // one reason the shortcut would do nothing, and nothing else
            // says so.
            Identity.Log(ok
                ? $"SendNowHotKey: {Display} registered"
                : $"SendNowHotKey: {Display} not registered (error {Marshal.GetLastWin32Error()}), probably taken by another app");
            started.Set();
            if (!ok) return;

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message != WM_HOTKEY) continue;
                try { pressed(); }
                catch (Exception ex) { Identity.Log($"SendNowHotKey: {ex.GetType().Name}"); }
            }
            UnregisterHotKey(IntPtr.Zero, HotKeyId);
        })
        { IsBackground = true, Name = "clipsync-hotkey" };
        _thread.Start();
        started.Wait(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
