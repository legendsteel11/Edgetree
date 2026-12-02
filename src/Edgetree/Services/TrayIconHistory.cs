using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SidebarExplorer.App.Services;

// ONE LINE PER EXE PATH, AND WINDOWS NEVER TAKES ANY AWAY (2026-12-02).
//
// Windows 11 remembers every tray icon it has seen under
// HKCU\Control Panel\NotifyIconSettings\{number} - one entry per executable
// path and icon ID - and lists each one under Settings > Personalization >
// Taskbar > Other system tray icons, with an on/off switch and no way to
// remove it. Our NotifyIcon registers without a GUID (WinForms cannot give it
// one), so the path IS its identity. The installer always lands in the same
// folder, but the light and standalone downloads carry the version in their
// file name, so every update run from where it was downloaded added another
// "Edgetree" line - each one starting hidden. The development machine had
// collected 49, all UID 1, every one a different path.
//
// Windows cannot be told to stop making them, so each launch removes the
// Edgetree entries whose path is not this process's own. Lines piled up by
// earlier versions go on the first launch of the version that has this.
//
// Why not a fixed GUID (NIF_GUID), which would be one identity across paths:
// unless the binary is signed, Windows ties the GUID to the first path that
// registers it and refuses the icon from anywhere else, so a portable exe
// that moves would lose its tray icon outright. That is the documented
// behaviour; it was not measured here.
//
// Measured on Windows 11 on 2026-12-02, in two other apps that ship the same
// clean-up and on this one:
// - Explorer holds the list in memory, so Settings shows a removal only after
//   Explorer restarts (sign-out or reboot). Nothing is lost by the delay.
// - A removed entry does not come back after a reboot: Explorer does not write
//   its memory back on exit. Confirmed here too - 47 lines removed by hand on
//   2026-12-02 were still gone after the next reboot.
// - Explorer records the REAL path: an exe started through a subst drive was
//   filed under the drive it actually lives on. Hence the three spellings of
//   our own path in OwnPaths - comparing against ProcessPath alone would
//   delete the very entry this process is using, and with it the user's
//   choice of showing the icon.
//
// The cost: a removed copy that is run again gets a fresh entry, hidden by
// default. Only someone alternating between two copies of the app meets it.
//
// Carrying the on/off choice over from the old entry to the new one was
// considered and left out: Explorer reads the key at sign-in and works from
// memory after that, so a value written now would most likely not show until
// the next sign-in either. Unmeasured; start there if it comes back.
//
// NARROW ON PURPOSE. Only file names of the shapes this project ships count
// as ours (OurExe). A path stored through a known-folder ID - the installed
// copy is filed as {6D809377-...}\Edgetree\Edgetree.exe, the GUID being
// Program Files - is expanded before comparing, and one that cannot be
// expanded is left alone: it might be the installed copy running right now.
//
// Runs on the thread pool. Our own path may be on a network share, and asking
// a share anything on the UI thread is what froze startup for ten minutes on
// 2026-11-27 (see FileSystemService.TryBuildDriveRoot).
internal static class TrayIconHistory
{
    private const string SettingsKey = @"Control Panel\NotifyIconSettings";

    // Edgetree.exe (installed, built), Edgetree-v2.9.2-win-x64.exe (light),
    // Edgetree-v2.9.2-win-x64-standalone.exe, and the " (1)" a browser appends
    // when the same file is downloaded twice.
    private static readonly Regex OurExe = new(
        @"^Edgetree(-.*)?( \(\d+\))?\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static void RemoveStaleEntriesInBackground()
        => Task.Run(RemoveStaleEntries);

    private static void RemoveStaleEntries()
    {
        var clock = Stopwatch.StartNew();
        int removed = 0, kept = 0, unresolved = 0;
        var own = new HashSet<string>();

        try
        {
            own = OwnPaths();
            if (own.Count == 0)
            {
                // Without knowing which entry is ours, any delete could be it.
                ExitLog.Record("tray history: own path unknown, nothing removed");
                return;
            }

            // Absent on Windows 10, which keeps the same memory in a binary
            // blob Explorer rewrites on exit - nothing to do there.
            using var root = Registry.CurrentUser.OpenSubKey(SettingsKey, writable: true);
            if (root is null)
            {
                return;
            }

            foreach (string name in root.GetSubKeyNames())
            {
                string? stored;
                using (var entry = root.OpenSubKey(name))
                {
                    stored = entry?.GetValue("ExecutablePath") as string;
                }

                if (string.IsNullOrEmpty(stored) || !OurExe.IsMatch(Path.GetFileName(stored)))
                {
                    continue;
                }

                string? full = Expand(stored);
                if (full is null)
                {
                    unresolved++;
                    continue;
                }

                if (own.Contains(full))
                {
                    kept++;
                    continue;
                }

                try
                {
                    root.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                    removed++;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    // One line that will not go leaves the rest to try.
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // The key could not be opened: skip the clean-up. The tray icon
            // itself does not depend on any of this.
        }

        ExitLog.Record($"tray history: removed {removed}, kept own {kept}, unresolved {unresolved}, {clock.ElapsedMilliseconds} ms; own = {string.Join(" | ", own)}");
    }

    // Every spelling Explorer might have filed this process under: the path it
    // was started by, the image name the kernel reports (which is what turns a
    // subst drive back into the real one), and the final path through any
    // junction or symbolic link.
    private static HashSet<string> OwnPaths()
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalized(own, Environment.ProcessPath);
        AddNormalized(own, ImageName());
        AddNormalized(own, FinalPath(Environment.ProcessPath));
        return own;
    }

    private static void AddNormalized(HashSet<string> set, string? path)
    {
        if (!string.IsNullOrEmpty(path) && Normalize(path) is { } full)
        {
            set.Add(full);
        }
    }

    // A stored path either is a plain path or starts with a known-folder ID.
    // Null when it cannot be turned into a real path.
    private static string? Expand(string stored)
    {
        if (!stored.StartsWith('{'))
        {
            return Normalize(stored);
        }

        int close = stored.IndexOf('}');
        if (close < 0 || !Guid.TryParse(stored[..(close + 1)], out Guid folder))
        {
            return null;
        }

        try
        {
            if (SHGetKnownFolderPath(folder, 0, IntPtr.Zero, out string? basePath) != 0 ||
                string.IsNullOrEmpty(basePath))
            {
                return null;
            }

            return Normalize(Path.Combine(basePath, stored[(close + 1)..].TrimStart('\\')));
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            return null;
        }
    }

    private static string? Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? ImageName()
    {
        using var self = Process.GetCurrentProcess();
        var buffer = new StringBuilder(1024);
        int size = buffer.Capacity;
        return QueryFullProcessImageName(self.Handle, 0, buffer, ref size)
            ? buffer.ToString(0, size)
            : null;
    }

    private static string? FinalPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var buffer = new StringBuilder(1024);
            int length = GetFinalPathNameByHandle(handle.DangerousGetHandle(), buffer, buffer.Capacity, 0);
            if (length <= 0 || length >= buffer.Capacity)
            {
                return null;
            }

            string final = buffer.ToString(0, length);
            if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            {
                return @"\\" + final[8..];
            }

            return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out string? pszPath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(
        IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandle(
        IntPtr hFile, StringBuilder lpszFilePath, int cchFilePath, int dwFlags);
}
