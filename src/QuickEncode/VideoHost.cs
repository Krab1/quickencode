using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace QuickEncode;

/// <summary>
/// A plain child window for mpv to draw into (--wid). Disabled, so it never takes the keyboard or the mouse:
/// clicks go to the WPF window around it. Nothing of WPF can be drawn over it.
/// </summary>
internal sealed class VideoHost : HwndHost
{
    private const int WsChild = 0x40000000, WsVisible = 0x10000000, WsDisabled = 0x08000000, WsClipChildren = 0x02000000;
    private const int SsBlackRect = 0x4; // black until mpv draws

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string className, string title, int style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);

    /// <summary>The window mpv draws into; zero before the host is shown.</summary>
    public nint Hwnd => Handle;

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        var hwnd = CreateWindowEx(0, "static", "", WsChild | WsVisible | WsDisabled | WsClipChildren | SsBlackRect,
            0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (hwnd == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new HandleRef(this, hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);
}
