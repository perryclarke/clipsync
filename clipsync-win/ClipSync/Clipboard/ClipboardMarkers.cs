using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace ClipSync.Clipboard;

/// The clipboard formats that carry no content, only instructions about the
/// content beside them.
internal static class ClipboardMarkers
{
    /// Added by ClipboardWriter to every remote item it puts on the
    /// clipboard, so the watcher can tell the change is ours.
    public const string OwnWrite = "ClipSync.RemoteWrite";

    /// Set by password managers and the like. Windows' own clipboard history
    /// and cloud clipboard honour these, and so do we: a copy its owner kept
    /// out of history is not one to send to other machines.
    /// https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#cloud-clipboard-and-clipboard-history-formats
    private const string ExcludeFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistory = "CanIncludeInClipboardHistory";
    private const string CanUploadToCloud = "CanUploadToCloudClipboard";

    public static bool IsOwnWrite(DataPackageView view) => Has(view, OwnWrite);

    public static async Task<bool> IsConcealedAsync(DataPackageView view)
    {
        // Presence alone is the signal for this one, whatever its value.
        if (Has(view, ExcludeFromMonitors)) return true;
        // These two are DWORDs: zero means "do not".
        return await IsZeroAsync(view, CanIncludeInHistory) || await IsZeroAsync(view, CanUploadToCloud);
    }

    /// Asked both ways. The WinRT view lists formats by name, and the Win32
    /// check covers a format registered by a classic app that the view does
    /// not surface. Neither opens the clipboard.
    private static bool Has(DataPackageView view, string format)
    {
        try { if (view.Contains(format)) return true; } catch { }
        try
        {
            var id = RegisterClipboardFormat(format);
            return id != 0 && IsClipboardFormatAvailable(id);
        }
        catch { return false; }
    }

    private static async Task<bool> IsZeroAsync(DataPackageView view, string format)
    {
        if (!Has(view, format)) return false;
        try
        {
            if (await view.GetDataAsync(format) is IRandomAccessStream stream && stream.Size >= 4)
            {
                var bytes = new byte[4];
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync(4);
                reader.ReadBytes(bytes);
                return BitConverter.ToUInt32(bytes, 0) == 0;
            }
        }
        catch { }
        // The owner set the flag and its value could not be read. Almost
        // nothing sets it to "yes", so keep the copy here.
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);
}
