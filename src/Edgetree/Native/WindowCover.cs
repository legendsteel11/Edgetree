using System.Runtime.InteropServices;
using System.Text;

namespace SidebarExplorer.App.Native;

// IS ANY ORDINARY WINDOW IN FRONT OF THIS ONE? Asked by the tray icon's left
// click, which shows the window when it is not in view and hides it when it
// is (see MainWindow.ToggleFromTrayClick).
//
// "In view" cannot be read from activation. By the time the click arrives the
// taskbar has already taken the foreground, so the window is inactive on
// every click - the one it was in front for and the one it was buried for
// alike. What the user saw is the z-order, so that is what is read: walk the
// windows above this one and look for one that overlaps what it shows.
//
// What the walk leaves out, and why:
// - TOPMOST windows. That band is popups, tooltips and full-screen overlays,
//   and an overlay can be invisible to the eye: a monitor utility measured on
//   2026-12-02 keeps a layered, topmost window over the whole screen.
//   Counting the band would read the window as buried on every click there
//   and never let it hide.
// - Cloaked windows - apps on another virtual desktop, suspended store apps.
//   Windows reports them visible, but nothing of them is on screen.
// - Click-through windows (WS_EX_TRANSPARENT), minimized windows, and this
//   process's own windows (menus, the owner WPF parks the window under).
// - The shell's own surfaces: taskbars, the tray overflow, the desktop. The
//   click itself goes through them, so they are never what the user was
//   looking at instead.
//
// Overlap is measured on the frame the user sees: DWM's extended frame bounds,
// not GetWindowRect, which includes the invisible resize border and would
// call a window snapped beside the sidebar an overlap. This window's own side
// is its rect trimmed by its clip region when it has one - docked, a region
// cuts the band down (see ApplyWindowClipRegion).
internal static class WindowCover
{
    private const uint GW_HWNDPREV = 3;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int SIMPLEREGION = 2;
    private const int COMPLEXREGION = 3;

    // An overlap thinner than this is a rounding edge, not a covered window.
    private const int MinOverlap = 4;

    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "XamlExplorerHostIslandWindow",
        "Windows.UI.Core.CoreWindow",
        "Progman",
        "WorkerW",
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    // The first window found in front of hwnd that overlaps it, or zero.
    public static IntPtr FindCover(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out RECT own))
        {
            return IntPtr.Zero;
        }

        // Intersected with the rect, not taken as it is: the docked band's clip
        // only trims top and bottom, and its sides run far past the window
        // (a box 1,048,576 wide was read on 2026-12-02).
        if (GetWindowRgnBox(hwnd, out RECT box) is SIMPLEREGION or COMPLEXREGION)
        {
            own = new RECT
            {
                Left = Math.Max(own.Left, own.Left + box.Left),
                Top = Math.Max(own.Top, own.Top + box.Top),
                Right = Math.Min(own.Right, own.Left + box.Right),
                Bottom = Math.Min(own.Bottom, own.Top + box.Bottom),
            };
        }

        GetWindowThreadProcessId(hwnd, out uint ownProcess);

        for (IntPtr above = GetWindow(hwnd, GW_HWNDPREV);
             above != IntPtr.Zero;
             above = GetWindow(above, GW_HWNDPREV))
        {
            if (!IsWindowVisible(above) || IsIconic(above))
            {
                continue;
            }

            int exStyle = GetWindowLong(above, GWL_EXSTYLE);
            if ((exStyle & (WS_EX_TOPMOST | WS_EX_TRANSPARENT)) != 0)
            {
                continue;
            }

            GetWindowThreadProcessId(above, out uint process);
            if (process == ownProcess || IsCloaked(above) || ShellClasses.Contains(ClassName(above)))
            {
                continue;
            }

            if (DwmGetWindowAttribute(above, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame,
                    Marshal.SizeOf<RECT>()) != 0 &&
                !GetWindowRect(above, out frame))
            {
                continue;
            }

            int width = Math.Min(own.Right, frame.Right) - Math.Max(own.Left, frame.Left);
            int height = Math.Min(own.Bottom, frame.Bottom) - Math.Max(own.Top, frame.Top);
            if (width >= MinOverlap && height >= MinOverlap)
            {
                return above;
            }
        }

        return IntPtr.Zero;
    }

    public static string ClassName(IntPtr hwnd)
    {
        var name = new StringBuilder(256);
        return GetClassName(hwnd, name, name.Capacity) > 0 ? name.ToString() : string.Empty;
    }

    private static bool IsCloaked(IntPtr hwnd)
        => DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgnBox(IntPtr hWnd, out RECT lprc);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
