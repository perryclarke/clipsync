using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using ClipSync.Clipboard;
using ClipSync.Net;
using ClipSync.Security;
using ClipSync.Settings;
using ClipSync.Sync;
using ClipSync.UI;

namespace ClipSync;

public partial class App : Application
{
    public static new App Current => (App)Application.Current;
    public static DispatcherQueue UIDispatcher { get; private set; } = null!;

    public Identity Identity { get; private set; } = null!;
    public TrustStore TrustStore { get; private set; } = null!;
    public PeerRegistry Peers { get; private set; } = null!;
    public ClipboardWatcher Watcher { get; private set; } = null!;
    public ClipboardWriter Writer { get; private set; } = null!;
    public Discovery Discovery { get; private set; } = null!;
    public TrayIcon Tray { get; private set; } = null!;
    public AppSettings Settings { get; private set; } = null!;
    public ForegroundTracker Foreground { get; private set; } = null!;
    public SyncPause Pause { get; private set; } = null!;
    public SendNowHotKey HotKey { get; } = new();

    /// The Send Clipboard Now command, from the tray popup or the hot key.
    public void SendClipboardNow()
    {
        Identity.Log("App: send clipboard now");
        UIDispatcher.TryEnqueue(() => Watcher.SendNow());
    }

    /// Stop trusting one device. It is disconnected and goes back to being
    /// an untrusted row; the other device is not told.
    public void ForgetDevice(string didHex)
    {
        Identity.Log($"App: forget device {didHex[..System.Math.Min(8, didHex.Length)]}");
        TrustStore.Remove(didHex);
        Peers.Forget(didHex);
    }

    public App() { InitializeComponent(); }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            UIDispatcher = DispatcherQueue.GetForCurrentThread();
            Identity = Identity.LoadOrCreate();
            // Route Core's diagnostics into the same opt-in debug log.
            ClipSync.Security.Log.Sink = Identity.Log;
            TrustStore = TrustStore.Load();
            Settings = AppSettings.Load();
            Peers = new PeerRegistry(Identity.DidHex);
            Writer = new ClipboardWriter();
            Foreground = new ForegroundTracker();
            Watcher = new ClipboardWatcher(Writer, Foreground, Settings);
            Discovery = new Discovery(Identity, TrustStore, Peers);

            Pause = new SyncPause(Settings);
            // Sending is gated per peer; receiving deliberately is not, so a
            // paused device still takes what its peers send it.
            Peers.ShouldSyncWith = did => Pause.ShouldSyncWith(did);
            Peers.MaxItemBytes = () => Settings.Content.MaxItemBytes;

            Watcher.OnLocalCopy = item => Peers.Broadcast(item);
            Watcher.HasRecipients = () => Peers.HasRecipients;
            Watcher.RecipientsTakeFiles = () => Peers.RecipientsTakeFiles;
            Peers.OnRemoteItem = item => Writer.Apply(item);

            // Before the watcher, so the seed entry predates any copy.
            Foreground.Start();
            Watcher.Start();
            Discovery.Start();

            Tray = new TrayIcon();
            Tray.Show();

            HotKey.Install(SendClipboardNow);
        }
        catch (System.Exception ex)
        {
            var log = System.IO.Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "ClipSync", "crash.log");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(log)!);
            System.IO.File.WriteAllText(log, $"{System.DateTime.Now}\n{ex}\n");
        }
    }
}
