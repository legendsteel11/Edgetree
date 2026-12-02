using System.Windows;
using System.Windows.Controls;
using SidebarExplorer.App.Models;
using SidebarExplorer.App.Services;

namespace SidebarExplorer.App;

// ----- 드라이브 남은 용량 ----------------------------------------------------
//
// Each drive row says how much of it is free, as a bar under the caption when
// the panel shows the drive, and after its name in the tree while 드라이브 용량
// 표시 is on - off by default, since the text is long beside a narrow tree
// (2026-12-02, on request). The reads below run either way: the panel uses
// them whatever the option says.
//
// WHO ASKS, AND WHEN. The numbers come from the volume, so they are read off
// the UI thread, and by two different hands:
// - Local drives on a 30-second timer of their own, plus once whenever the
//   drive list is rebuilt and whenever the panel lands on a drive.
// - Network drives ONLY from the status poll's worker, right after that root
//   has answered (UpdateNetworkRootStatus). A mapped drive in Reconnecting
//   holds any caller until the attempt ends - ten and a half minutes at one
//   sign-in (2026-11-27) - and the poll is the one place already built to be
//   held. The same 30 seconds apply there; landing on the drive in the panel
//   only makes it due, so the next poll (two seconds at most) reads it.
//
// NOT ON EVERY FILE EVENT. A copy fires a watcher event per file, and a number
// that is at most 30 seconds old is all a glance at a drive needs - the panel
// asks again the moment it is looked at.
//
// What has been read is remembered by path, so a drive row rebuilt from
// scratch (ReloadRoots, an arriving letter) shows its numbers at once instead
// of going blank until the next read.
public partial class MainWindow
{
    private const int DriveSpaceIntervalSeconds = 30;

    private System.Windows.Threading.DispatcherTimer? _driveSpaceTimer;

    // Local drives being read right now, one read each. Per drive rather than
    // one flag for the lot: a cloud provider's virtual drive answers this from
    // its own process and may be slow or stuck, and a single flag would have
    // let one such drive stop every other drive's number with it.
    private readonly HashSet<string> _localDriveSpaceInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Total, long Free)> _driveSpaceKnown =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _driveSpaceReadAt = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsDriveRow(FileSystemItem root) => root.DriveKind is not null;

    private void StartDriveSpaceWatch()
    {
        _driveSpaceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(DriveSpaceIntervalSeconds)
        };
        _driveSpaceTimer.Tick += (_, _) => RefreshLocalDriveSpace();
        _driveSpaceTimer.Start();
        RefreshLocalDriveSpace();
    }

    // Due when never read, or read longer ago than the interval.
    private bool IsDriveSpaceDue(string path)
        => !_driveSpaceReadAt.TryGetValue(path, out long at) ||
           Environment.TickCount64 - at >= DriveSpaceIntervalSeconds * 1000L;

    // onlyPath: the drive the panel has just landed on, read now whatever the
    // timer says. Null: every local drive.
    private void RefreshLocalDriveSpace(string? onlyPath = null)
    {
        var paths = _roots
            .Where(r => IsDriveRow(r) && !r.IsOnNetworkDrive)
            .Select(r => r.FullPath)
            .Where(p => onlyPath is null || string.Equals(p, onlyPath, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string path in paths)
        {
            if (_localDriveSpaceInFlight.Add(path))
            {
                ReadLocalDriveSpace(path);
            }
        }
    }

    private async void ReadLocalDriveSpace(string path)
    {
        try
        {
            var space = await Task.Run(() => DriveSpace.Read(path));
            ApplyDriveSpace(new Dictionary<string, (long Total, long Free)?>(StringComparer.OrdinalIgnoreCase)
            {
                [path] = space
            });
        }
        finally
        {
            _localDriveSpaceInFlight.Remove(path);
        }
    }

    // The network half's question, asked on the UI thread before the poll's
    // worker sets out: which of these roots it should read space for if they
    // answer.
    private HashSet<string> NetworkDriveSpaceDue(IEnumerable<FileSystemItem> networkRoots)
        => networkRoots
            .Where(r => IsDriveRow(r) && IsDriveSpaceDue(r.FullPath))
            .Select(r => r.FullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Results onto whichever rows carry those paths now, and into the memory a
    // rebuilt row is filled from. A drive that would not say loses its text:
    // a stale number on a drive that just went away is worse than none.
    private void ApplyDriveSpace(IReadOnlyDictionary<string, (long Total, long Free)?> read)
    {
        if (read.Count == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        foreach (var (path, space) in read)
        {
            _driveSpaceReadAt[path] = now;
            if (space is { } known)
            {
                _driveSpaceKnown[path] = known;
            }
            else
            {
                _driveSpaceKnown.Remove(path);
            }

            foreach (var root in _roots)
            {
                if (IsDriveRow(root) && string.Equals(root.FullPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    if (space is { } value)
                    {
                        root.SetDriveSpace(value.Total, value.Free);
                    }
                    else
                    {
                        root.ClearDriveSpace();
                    }
                }
            }
        }

        UpdateViewerDriveSpace();
    }

    // A network drive that stopped answering: its numbers go, and it is due
    // again the moment it is back.
    private void ForgetDriveSpace(FileSystemItem root)
    {
        _driveSpaceKnown.Remove(root.FullPath);
        _driveSpaceReadAt.Remove(root.FullPath);
        root.ClearDriveSpace();
        UpdateViewerDriveSpace();
    }

    // For rows just built (ReloadRoots, an arriving letter): what is already
    // known goes on at once, and the local drives are read again.
    private void RefillDriveSpace()
    {
        foreach (var root in _roots)
        {
            if (IsDriveRow(root) && _driveSpaceKnown.TryGetValue(root.FullPath, out var known))
            {
                root.SetDriveSpace(known.Total, known.Free);
            }
        }

        RefreshLocalDriveSpace();
    }

    // The panel's bar and line, for a drive row whose space is known; collapsed
    // for anything else. Called on every selection the panel takes and after
    // every read, so it never asks anything itself.
    private void UpdateViewerDriveSpace()
    {
        if (!_viewerOpen ||
            ViewerItem is not { Parent: null, DriveTotalBytes: > 0 } drive ||
            !IsDriveRow(drive))
        {
            ViewerDriveSpacePanel.Visibility = Visibility.Collapsed;
            return;
        }

        long total = drive.DriveTotalBytes;
        long free = drive.DriveFreeBytes;
        int percent = DriveSpace.PercentUsed(total, free);
        ViewerDriveUsedColumn.Width = new GridLength(Math.Max(0, total - free), GridUnitType.Star);
        ViewerDriveFreeColumn.Width = new GridLength(Math.Max(0, free), GridUnitType.Star);
        ViewerDriveUsedFill.SetResourceReference(Border.BackgroundProperty,
            percent >= 90 ? "DriveSpaceFullBrush" : "AccentForeground");
        ViewerDriveSpaceText.Text = string.Format(Strings.DriveSpacePanel,
            DriveSpace.FormatSize(total), DriveSpace.FormatSize(free), percent);
        ViewerDriveSpacePanel.Visibility = Visibility.Visible;
    }

    // The panel has just landed on this row. A drive's numbers are read again
    // if the last read is more than a few seconds old - looking at a drive is
    // the moment its number is wanted - local at once, network by making it
    // due for the next poll.
    private void RefreshDriveSpaceOnLanding(FileSystemItem current)
    {
        UpdateViewerDriveSpace();

        if (current is not { Parent: null } || !IsDriveRow(current) ||
            (_driveSpaceReadAt.TryGetValue(current.FullPath, out long at) &&
             Environment.TickCount64 - at < 5000))
        {
            return;
        }

        if (current.IsOnNetworkDrive)
        {
            _driveSpaceReadAt.Remove(current.FullPath);
        }
        else
        {
            RefreshLocalDriveSpace(current.FullPath);
        }
    }
}
