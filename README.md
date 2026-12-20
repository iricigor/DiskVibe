# DiskVibe

A native, read-only Windows disk space analyzer built with WPF and .NET 10.
Scan and explore locally; scan results never leave your PC.

## Run

Download Windows x64 `DiskVibe.exe` from the [latest GitHub release](https://github.com/iricigor/DiskVibe/releases/latest)
and double-click it, or use `DiskVibe-Setup-win-x64.exe` for a per-user installation with a Start menu shortcut
and an optional desktop shortcut. Both executables carry the DiskVibe icon; the installer needs no administrator
rights. No installer, terminal or app account is required for disk browsing.

For development, install the .NET 10 SDK on Windows:

```powershell
dotnet build DiskVibe.sln
dotnet run --project .\src\DiskVibe\DiskVibe.csproj
```

To produce the self-contained single-file app, which runs without a separately installed .NET runtime:

```powershell
dotnet publish .\src\DiskVibe\DiskVibe.csproj -c Release -r win-x64 --self-contained true -o .\artifacts\DiskVibe
```

The output is one compressed `DiskVibe.exe` of about 70 MiB, almost all of it .NET and WPF. On first launch,
.NET unpacks a few native WPF libraries to a per-user temporary folder, so that start is slightly slower.

### Release pipeline

The Windows build workflow builds, tests and publishes a self-contained x64 app on pushes and pull requests.
Every build then compiles the Inno Setup installer and uploads both executables as the
`DiskVibe-release-win-x64` workflow artifact, logging their SHA-256 hashes, so pull requests can be tested
before merging. After a push to `main` (including a merged pull request), a separate release job creates a
GitHub release at that exact commit, attaching that artifact's `DiskVibe.exe` and `DiskVibe-Setup-win-x64.exe`.
Versions are `0.1.<workflow run number>` (tagged `v0.1.<workflow run number>`); gaps are expected because PR
builds also consume run numbers. The app and installer share that version. A failed build or test prevents
the release, and PRs never receive release write permissions. A manual workflow run on `main` can also publish;
rerunning the same workflow updates the same release assets instead of creating another release.

The installer definition is `packaging\DiskVibe.iss`, compiled with Inno Setup 6.6.1. To build it locally after
publishing the app to `artifacts\DiskVibe`, run:

```powershell
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=0.1.0 .\packaging\DiskVibe.iss
```

The installer is written to `artifacts\release`. Releases are unsigned; Windows may show a SmartScreen
warning. Uninstalling does not remove saved scan history.

## Using the app

1. DiskVibe opens on **This PC • Storage & Drives**: ready drives appear as cards grouped by file
   system (NTFS first, then ReFS, then others), with total free space across drives at the top. Each card
   shows the drive's free space, a used-space bar labelled with the free percentage, file system and drive type.
   Icons reflect the storage detected without administrator rights: NVMe SSD, SSD, hard disk, USB drive,
   SD card, virtual disk (a mounted VHD/VHDX, or a Hyper-V, VMware, VirtualBox or QEMU guest disk), network drive
   or optical drive. A plain drive icon means the storage type could not be detected, rather than a guessed hard
   disk or SSD; hover an icon to see the detected type. The Windows drive carries a Windows badge, and Dev Drives
   (detectable only when running as administrator) a `</>` badge, on top of the storage icon. Drives with less
   than 15% free turn amber with a warning badge. **Properties** opens the drive's Windows properties.
   **Monitor performance**, next to **Refresh**, shows live activity for each physical disk before and during
   scans (see [Disk activity monitor](#disk-activity-monitor)).
2. The header is the window's title bar: drag it to move the window, and use the top-right sun/moon switch
   for light/dark mode next to the minimize, maximize (with Windows 11 Snap Layouts) and close buttons.
3. When DiskVibe is not elevated and an NTFS drive could be scanned faster, a bar offers
   **Restart as administrator**. It explains the trade-off and asks before restarting through Windows'
   administrator prompt in a dialog matching the app's light/dark theme. **Keep Standard mode** is the default;
   a restart discards current in-memory results (saved scan history is kept).
4. Choose scan options in the bar below the cards. **Fast NTFS MFT scan** is used for whole local NTFS drives
   when running as administrator (NTFS cards then show **Fast scan**); other drives use Standard mode.
5. **Click a drive** (or press Enter on a focused card) to scan it right away. If that drive already has
   results, they open instead; use **Scan again** on the results page to rescan. Arrow keys only move the
   selection.
   The results page shows progress with discovered folders, files, logical bytes and skips. Next to the elapsed
   time, the current speed (for example `130k folders/second`) is updated every second and rounded to two
   significant digits. Standard mode counts folders as it discovers them; Fast NTFS MFT counts folder records as
   it reads them, and shows no speed while it then resolves folder paths. Hovering over the progress details shows
   what the speed counts.
   **Cancel scan** discards partial results without changing any files. Use the **This PC** breadcrumb to
   return to the drives.
6. The two-level space map shows each folder as a labelled frame containing its largest subfolders
   (up to 40, plus aggregated remainders and direct files). Click a subfolder to open it directly, or a
   frame's header to open that folder. Double-click a row in the compact folder table to drill down. The table
   supports numeric column sorting and name filtering. Enter opens a selected row; Backspace goes up.
   **Up** and **Root** navigate without rescanning. The map always represents the full
   current folder, independently of the table's name filter.
7. Open **Skipped areas** to inspect access/I/O errors and reparse skip counts. Incomplete-scan warnings
   appear on the results page. The volume bar beside the scan status shows volume-reported used, free and
   total space.
8. Every completed scan is saved on this PC (see [Scan history](#scan-history)), and the bar above the map
   names the previous scan of the same drive. **Compare with previous**, or choose any saved scan of the drive in
   **Scan history…**, to add **Before** and **Change** columns to the folder table (the **Direct** column steps
   aside meanwhile). Changes are shown level by level, so nested totals are never added together: each row is one
   subfolder, folders the saved scan recorded but this scan did not find are listed last as *removed*, and the bar
   states the current folder's own change and the change of the files directly inside it. The bar identifies both
   scans and shows a warning when they used different scan methods, the drive's label, file system or capacity
   changed, or either scan was incomplete. **Stop comparing** returns to the plain view. Comparing is local.
   **Scan history** on This PC lists, deletes and stops saving scans. In the comparison picker, other drives/scopes
   and the open results are grayed out and cannot be compared, but can still be deleted. Reopening the same comparison
   reuses its in-memory result until a new scan is presented or its saved baseline is deleted.

### Disk activity monitor

**Monitor performance** is an optional on/off switch, initially off. Its choice is saved locally and monitoring
starts automatically on the next launch when enabled. While it is on, DiskVibe reads the local Windows
PhysicalDisk performance counters once per second (the source Performance Monitor uses; no administrator
access needed) and shows one row per physical disk, labelled as in Task Manager, such as `Disk 0 (C: D:)`, with its
storage type:

- **Active time** (%): the share of the last second in which the disk had at least one request in progress
  (100 − `% Idle Time`). 100% means continuously busy, not that the disk reached its maximum speed.
- **Read** and **Write** in bytes per second (binary units such as MiB/s), **I/O operations** (completed requests per
  second) and **Response time** (average milliseconds per request). Each metric has a one-minute graph:
  active time uses 0-100%; the other graphs scale independently to their labelled maximum, with gaps for missing values.

Drive letters on the same physical disk share one row because they share its activity; they are not independent
devices. A virtual disk (VHD/VHDX) is a file stored on another disk, so its activity also appears on that disk.
Network and optical drives have no row. A value Windows does not report is shown as `n/a`, and unavailable or
denied counters are explained with their PDH status code instead of being shown as zero activity.

The **DiskVibe** line is this app's own I/O across all drives, from Windows process I/O counters: read, write, and
other (directory listings and device requests). It includes reads served from the file cache and excludes writes
Windows makes later on DiskVibe's behalf, such as folder timestamp updates, so it is not a share of any disk's activity.
Windows reports per-app activity per disk only to administrator tracing tools such as Resource Monitor, which
DiskVibe does not use.

Monitoring stays available during a scan: the results page has its own **Monitor performance** button, and the live
panel takes the place of the still-empty space map. During a scan only the physical disk holding that drive is shown;
unidentified, network and optical drives show an explanation instead of unrelated disks. Samples taken during a scan are shaded.
When the scan completes, is cancelled or fails, DiskVibe keeps an **activity report** for it in memory
(it is not saved to scan history): drive,
scan method, outcome, duration, the average and peak of each metric for every disk, and DiskVibe's I/O during the
scan. **View report** and **Copy report** show it as plain text, for example to compare scan methods. Monitoring
adds one small counter query per second on a background thread and keeps one minute of history per disk. Nothing
is uploaded and no AI is involved.

### Scan methods and accounting

- **Standard enumeration:** two background directory workers.
- **Fast NTFS MFT:** opens a local NTFS volume read-only, obtains its geometry with
  `FSCTL_GET_NTFS_VOLUME_DATA`, bootstraps the `$MFT` unnamed data stream, then reads raw
  records in 4 MiB batches instead of traversing directories. Each batch is parsed on all CPU
  cores while the next one is read, into compact per-record arrays rather than objects per file;
  batches merge in record order, so totals and issue lists are deterministic. It does not depend on, create,
  or modify a USN journal. Fragmented extents, signed mapping-pair offsets, resident or
  nonresident attribute lists, and resolvable `$MFT` extension records are supported.
- Fast mode requires administrator access and a whole, drive-letter-mounted NTFS volume.
  Raw metadata access can reveal protected folder names and file sizes that ordinary
  directory permissions would hide. The UI explains this before an elevated restart.
  ReFS, FAT/exFAT, UNC/network shares, and folder-only scans use Standard enumeration.
- MFT failures are reported explicitly. There is **no silent fallback** to directory enumeration.
  Choose Standard mode to retry with ordinary permissions. Unsupported segmented bootstrap
  attribute lists, unmappable extensions, invalid geometry and inaccessible volumes fail closed.
- Raw reads avoid per-directory and per-file metadata system calls, but completion time
  still depends on MFT size, fragmentation and storage speed; no fixed time is promised.
- Recursive size includes descendants. Direct size includes only files immediately inside a folder.
  The map partitions immediate children plus direct-file bytes, so nested folders are not added twice.
  At most 119 individual folder tiles are drawn; remaining folders are aggregated into an
  **Other folders** tile and remain individually accessible in the table.
- File lengths are **logical**, not physical allocations. Sparse/compressed files, hard links,
  filesystem metadata, protected areas and changing files explain differences from volume usage.
  Standard mode may count hard-linked files at each pathname. Fast mode counts each current
  file ID once, at its lexicographically first reachable long path (case-insensitive comparison);
  DOS short-name aliases are ignored. Other long-name aliases are counted separately as
  excluded hard-link aliases, including those beneath skipped subtrees.
  Fast mode measures the unnamed `$DATA` stream only: alternate streams and NTFS internal
  records 0-15 (except root record 5) and their directory descendants are excluded.
  Extension records contribute data sizes and file names (moved there when a base record fills up,
  e.g. by many hard links) only to their exact current base identity, including
  its NTFS sequence number. Scans are not point-in-time snapshots.
- All filesystem reparse entries (including symbolic links, junctions and cloud placeholders)
  are skipped. They are not traversed or intentionally hydrated. Counts are shown separately
  from access errors; up to 200 error details are retained.
- Raw MFT records can physically contain small resident-file bytes. These are never
  interpreted as content or retained in the scan results; record buffers
  are transient. No user file is opened for reading or sizing by fast mode.
- Sector update-sequence fixups and attribute bounds are validated before use. Torn/malformed
  records, stale or missing parents, cycles, conflicting/missing file sizes and overlong/deep
  paths produce incomplete accounting and visible issues rather than fabricated totals.
  The root is marked incomplete when any record fails. A damaged root or bootstrap aborts the scan.
  Directory chains are bounded to 1024 levels and paths to 32,760 characters.
- Full results live in memory; [scan history](#scan-history) keeps only a bounded summary of each completed
  scan. There is no background scanning, telemetry from DiskVibe, cleanup or deletion of your files, shell
  execution, backup management or synchronization.

### Why a disk can be 100% busy during a scan

Standard enumeration lists every folder. On a first scan, the file system has to read folder metadata that is not in
the Windows cache yet, using many small, scattered reads, so the scanned disk can stay busy up to 100% of the time. That is
expected, not a fault: DiskVibe reads only directory listings, never file contents. Measured with the monitor on one PC
(Standard enumeration; averages of one-second samples; the "repeat" rows rescanned immediately afterwards):

| Drive | Folders / files | Duration | Active time, avg / peak | Read | Write | I/O per s | Response |
|---|---|---|---|---|---|---|---|
| NTFS hard disk, idle | – | – | 2% / 32% | 0 B/s | 78 KiB/s | 6 | 0.7 ms |
| NTFS hard disk | 20,789 / 257,870 | 150 s | 98% / 100% | 980 KiB/s | 961 KiB/s | 250 | 11 ms |
| NTFS hard disk, repeat | same | 2.3 s | 13% / 13% | 89 KiB/s | 234 KiB/s | 33 | 9.4 ms |
| NTFS SATA SSD (Windows drive) | 258,822 / 906,356 | 59 s | 82% / 98% | 19.6 MiB/s | 34.4 MiB/s | 5,690 | 0.3 ms |
| NTFS SATA SSD, repeat | same | 19 s | 26% / 71% | 3.2 MiB/s | 28.7 MiB/s | 3,853 | 0.2 ms |

- **Hard disks are hit hardest.** Each small read waits for the heads to move, so the disk stays 98–100% busy while
  moving only about 1 MiB/s, and every other app's disk requests wait longer (11 ms on average, peaks above 100 ms).
  An SSD handles thousands of these reads per second and finishes much sooner.
- **The cache decides most of the cost.** Repeating a scan right away read the same metadata from memory: the hard
  disk scan took 2.3 s instead of 150 s.
- **Windows can write during a read-only scan.** DiskVibe writes nothing while scanning (scan history is saved after
  the scan ends), but listing a folder lets Windows update its
  last-access time on NTFS volumes where last-access updates are enabled (`fsutil behavior query disablelastaccess`).
  After the hard disk scan, 80 of 105 sampled folders had a last-access time equal to the scan start and unchanged
  last-write times. On the Windows SSD, each scan, repeats included, also caused 20–40 MiB/s of metadata writes
  flushed by the Windows cache manager and charged to no process. Naming the exact metadata needs an administrator
  trace, such as Resource Monitor's Disk tab.
- **Virtual disks load their host.** Scanning a ReFS VHDX stored on the hard disk kept both the virtual disk and the
  hard disk 100% busy, with 42 ms average response, until the scan was cancelled after 680 s.
- **Fast NTFS MFT scan** reads the MFT in large sequential 4 MiB reads and lists no folders, so it is expected to keep
  the disk busy for a shorter time at high throughput without last-access updates. It needs administrator access and
  was not measured here. To compare on your PC, turn on monitoring, scan once with each method, and compare the
  copied activity reports.

Scanner behavior is unchanged. Options that this evidence supports evaluating, with measurements, before any
change: background (low) I/O priority for scan reads so other apps' requests go first on a busy disk, a single
directory worker on hard disks, and avoiding last-access updates during Standard enumeration.

### Scan history

- Completed scans are saved to `%LOCALAPPDATA%\DiskVibe\History`; incomplete ones are saved and marked, and
  cancelled or failed scans never are. Each scan is one gzip-compressed JSON Lines file
  (`scan-<UTC time>-<id>.json.gz`). Its first line summarizes the scan: capture time, scope, the drive's root,
  label, file system, capacity and free space, scan method and accounting rules, elapsed time, measured size,
  file and folder counts, and reparse, error and hard-link counts. Every further line is one folder: path, parent,
  recursive and direct size, file count, partial flags, and the total size and number of its subfolders that were
  too small to record.
- At most the 20,000 largest folders of a scan are kept (about 0.5 MiB for 20,000 Windows folders). A parent is
  never smaller than its children, so this set includes every ancestor and stays a navigable tree. No file names,
  file contents or error paths are stored, and history is never uploaded. Fast NTFS MFT scans
  can include the names of protected folders.
- The 25 newest scans of each drive are kept; older ones are deleted automatically. **Scan history** (on This PC
  and on the results page) lists every saved scan and its size on disk, deletes selected scans or all of them, and
  has a **Save completed scans to history** switch. The switch is remembered in `settings.json` in the same folder,
  which **Delete all** keeps; turning it off stops saving new scans and keeps existing ones until you delete them.
- A comparison uses the open scan's full tree, so current sizes are exact; earlier sizes are exact for recorded
  folders. A folder missing from the saved scan is *new* when its nearest recorded ancestor kept all of its
  subfolders; otherwise its earlier size is shown as an upper bound such as `≤ 12 MiB` and its change as a range.
  *Removed* means this scan did not find the folder: it was deleted, renamed or moved, or is now skipped.
- When a Standard scan could not fully list a folder (for example because access was denied), DiskVibe does not
  guess what is beneath it: folders there show an *unknown* earlier size, or are listed as *not found* rather than
  removed, and are marked partial, as are folders whose sizes may be undercounted. Unknown changes are not ranked.
- Sizes are compared under each scan's own accounting rules. A Standard scan compared with a Fast NTFS MFT scan,
  a different disk behind the same drive letter, or an incomplete scan is flagged in the comparison bar rather than
  presented as plain growth.

## Development and verification

```powershell
dotnet test .\tests\DiskVibe.Tests\DiskVibe.Tests.csproj
```

Tests run on Windows. Raw-volume fixtures exercise the production MFT reader and parser:
fragmented bootstrap/extension records, resident and large nonresident data, alternate streams,
hard links and DOS aliases (including names stored in extension records, which follow base-record
names even when the extension comes first), reparse descendants,
metadata exclusions, stale parent/extension
identities, cycles, orphaned records, torn sector fixups, inconsistent sizes and cancellation.
Issue order and the 200-issue cap stay deterministic across parallel-parsed batches.
The non-elevated native-volume error path is checked when running without administrator access.
Fixtures verify bulk reads rather than one volume read per file.
Other tests exercise recursive/direct accounting, real junction loops,
empty folders, cancellation, drive grouping and low-space
flags, drive-type icons and badges, storage classification (including hypervisor virtual disks), two-level map
click targets and live theme switching.
History tests cover saved scans surviving a new store instance without file names, largest-folder pruning and
its ancestor closure, retention, deletion and the persisted save switch, damaged history files, comparison kinds
with per-level change totals that add up exactly, unreadable folders reported as unknown rather than new or
removed, comparability warnings, and the native compare and history-window flows.
Disk activity tests read the live PhysicalDisk counters (or require an explained PDH failure instead of zeros),
check that process counters attribute this process's own file I/O, parse disk and drive-letter identities,
average and peak scan reports without turning unreported values into zero, explain shared and virtual disks,
bound the monitor's history, and cover the start-page toggle, error notice, graph drawing and narrow layout.
They do not send scan data anywhere.

An elevated, live-volume performance/compatibility run must be done on a Windows machine with
administrator access; synthetic fixtures cannot establish real-drive scan times or concurrent-change behavior.

Projects:

- `src\DiskVibe.Core`: scanner, scan history and comparisons, disk activity sampling and scan activity reports.
- `src\DiskVibe`: WPF UI, scan history window, weighted interactive map, disk activity monitor.
- `tests\DiskVibe.Tests`: local regression tests, including native STA UI coverage.