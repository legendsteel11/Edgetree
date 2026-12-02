using System.Globalization;
using System.Runtime.InteropServices;

namespace SidebarExplorer.App.Services;

// A drive's size and free space, and how they are written (2026-12-02).
//
// Read with GetDiskFreeSpaceEx rather than DriveInfo: DriveInfo asks IsReady
// first and throws on a drive that is not, and it takes a letter where this
// also has to answer a share root (\\server\share). One call, both numbers.
//
// The call is cheap on a local volume - the file system keeps the free
// cluster count in memory - but it is still a question put to the volume,
// and a network one answers it over the wire. So it is never asked on the UI
// thread, and a network root is asked only by the status poll's worker after
// that root has just answered (see MainWindow.DriveSpace).
internal static class DriveSpace
{
    // Null when the volume would not say: gone, not ready, or refusing.
    // "Free" is what this user can still write, which is what Explorer's
    // This PC reports - a disk quota makes it smaller than the volume's own.
    public static (long Total, long Free)? Read(string root)
    {
        if (GetDiskFreeSpaceEx(root, out ulong freeToCaller, out ulong total, out _) && total > 0)
        {
            return ((long)total, (long)Math.Min(freeToCaller, total));
        }

        return null;
    }

    // Explorer's way of writing a size: 1024-based, three significant digits,
    // truncated rather than rounded, and the next unit from 1000 up - so a
    // 1000 GB volume reads 0.97 TB, as it does in This PC. Matching it means
    // the number here and the one in Explorer's window are the same number.
    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        int decimals = unit == 0 || value >= 100 ? 0 : value >= 10 ? 1 : 2;
        double scale = Math.Pow(10, decimals);
        double truncated = Math.Floor(value * scale) / scale;
        string number = truncated.ToString(decimals == 0 ? "0" : decimals == 1 ? "0.#" : "0.##",
            CultureInfo.InvariantCulture);
        return string.Format(Strings.DriveSizeFormat, number, units[unit]);
    }

    public static int PercentUsed(long total, long free)
        => total <= 0 ? 0 : (int)Math.Round(100.0 * (total - free) / total);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);
}
