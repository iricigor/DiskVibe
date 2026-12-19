# DiskVibe

A native, read-only Windows disk space analyzer built with WPF and .NET 10.
Scan and explore locally, then optionally ask GitHub Copilot for reviewable cleanup guidance.

## Run

Download the published Windows x64 `DiskVibe.exe` and double-click it.
No installer, terminal or app account is needed for disk browsing.

For development, install the .NET 10 SDK on Windows:

```powershell
dotnet build DiskVibe.sln
dotnet run --project .\src\DiskVibe\DiskVibe.csproj
```

To produce the self-contained single-file app, which runs without a separately installed .NET runtime:

```powershell
dotnet publish .\src\DiskVibe\DiskVibe.csproj -c Release -r win-x64 --self-contained true -o .\artifacts\DiskVibe
```

The output is one compressed `DiskVibe.exe` of about 70 MiB, almost all of it .NET and WPF: DiskVibe bundles
no Copilot runtime. On first launch, .NET unpacks a few native WPF libraries to a per-user temporary folder,
so that start is slightly slower.
AI summaries use the GitHub Copilot CLI already installed and signed in on the PC, over stdio, through
Microsoft.Copilot.SDK 2.0.16 (runtime protocol 4; verified with Copilot CLI 1.0.128). If a CLI update
changes the protocol, DiskVibe explains that the CLI and DiskVibe must be updated together and sends nothing.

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
   administrator prompt; a restart discards current in-memory results.
4. Choose scan options in the bar below the cards. **Fast NTFS MFT scan** is used for whole local NTFS drives
   when running as administrator (NTFS cards then show **Fast scan**); other drives use Standard mode.
5. **Click a drive** (or press Enter on a focused card) to scan it right away. If that drive already has
   results, they open instead; use **Scan again** on the results page to rescan. Arrow keys only move the
   selection. Starting a scan cancels a still-running Copilot summary of the previous scan.
   The results page shows progress with discovered folders, files, logical bytes and skips.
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
8. After a successful scan, Copilot automatically summarizes the top 100 folders and their sizes.
   Profile names are masked and the drive root is excluded. Turn off **Summarize with Copilot after scanning**
   before scanning to keep results local. Failed or cancelled scans never trigger a summary, and
   turning the option off while the summary is being prepared sends nothing.
   The answer is short: a first line with the scan result and a disk overview (size and free space), the
   biggest space users, what is worth checking, and three suggested follow-up questions shown as buttons.
   Clicking one asks Copilot that question about the same folder summary; the answer is appended below.
   **Review & summarize** lets you preview, change privacy options, then confirm or cancel a manual request.
   Only one summary or follow-up runs at a time. Answers use compact native formatting in a resizable pane.

### Disk activity monitor

**Monitor performance** is optional and off by default. While it is on, DiskVibe reads the local Windows
PhysicalDisk performance counters once per second (the source Performance Monitor uses; no administrator
access needed) and shows one row per physical disk, labelled as in Task Manager, such as `Disk 0 (C: D:)`, with its
storage type:

- **Active time** (%): the share of the last second in which the disk had at least one request in progress
  (100 − `% Idle Time`). 100% means continuously busy, not that the disk reached its maximum speed.
- **Read** and **Write** in bytes per second (binary units such as MiB/s), **I/O operations** (completed requests per
  second) and **Response time** (average milliseconds per request), with a one-minute active-time graph.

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
panel takes the place of the still-empty space map. Samples taken during a scan are shaded and the scanned drive's
disk is marked. When the scan completes, is cancelled or fails, DiskVibe keeps a local **activity report**: drive,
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
  interpreted as content, retained in the scan results, or shared with Copilot; record buffers
  are transient. No user file is opened for reading or sizing by fast mode.
- Sector update-sequence fixups and attribute bounds are validated before use. Torn/malformed
  records, stale or missing parents, cycles, conflicting/missing file sizes and overlong/deep
  paths produce incomplete accounting and visible issues rather than fabricated totals.
  The root is marked incomplete when any record fails. A damaged root or bootstrap aborts the scan.
  Directory chains are bounded to 1024 levels and paths to 32,760 characters.
- Results live in memory. There is no background scanning, telemetry from DiskVibe, cleanup,
  deletion, shell execution, backup management or synchronization.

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
- **Windows can write during a read-only scan.** DiskVibe writes nothing, but listing a folder lets Windows update its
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

### Optional Copilot setup

AI requires an eligible GitHub Copilot subscription and the GitHub Copilot CLI installed with an existing external
[Copilot CLI sign-in](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli).
DiskVibe starts that CLI rather than bundling its own copy. It uses `COPILOT_CLI_PATH` (an absolute path) if set,
then the first `copilot.exe` on `PATH`, then the per-user WinGet install. If DiskVibe runs as administrator,
the CLI it starts runs elevated too; `COPILOT_CLI_PATH` pins a specific executable.
DiskVibe uses the signed-in user's existing Copilot profile (`%USERPROFILE%\.copilot`);
it does not collect credentials, require a Microsoft account, or introduce an app login flow.
Installing and signing in to the Copilot CLI are the only setup steps involving another tool.
Use **Copilot setup & sign-in help** for the official instructions.

No Copilot client is started during app launch, scanning, browsing, payload preview, or
cancellation of the consent dialog. After a completed scan with automatic summaries enabled,
or a manually confirmed request, DiskVibe creates a fresh, tool-free Copilot session.
Manual requests send the **same immutable message instance** shown in the preview.
Authentication and runtime failures are shown in the guidance panel; local browsing continues.
**Cancel** aborts the actual inference turn; a three-minute timeout also applies.
Already-sent data cannot be recalled, and interrupted advice is labeled incomplete.

### The sharing boundary

The automatic option visibly discloses what is shared before scanning. Uncheck it to prevent
automatic uploads; use **Review & summarize** instead when you want an exact preview first.
Turning it off does not recall data already sent; use **Cancel** to stop an in-flight summary.
Both routes send analysis instructions and the same bounded JSON snapshot:

- Drive identifier, filesystem, total/free size, percent free, scan status, scope, capture time, scan method,
  skip/error and excluded-hard-link counts, plus the active scanner's accounting rules.
- Up to 100 folders sorted by recursive size descending, with direct size, recursive file count,
  incomplete flags and the nearest included ancestor (`includedIn`) to make overlaps explicit.
- Sizes are rounded, culture-invariant strings such as `11.3 GiB` (matching the app's tables), so
  answers never quote raw byte counts.
- The root is excluded by default. Including it consumes one of the 100 slots.
- A warning that nested recursive totals overlap and must never be added together.

A follow-up question resends exactly the JSON snapshot the conversation already shared (with the same
masking and root choices), the question, and up to 6,000 characters of the earlier answer.

No file contents, individual file names, or error-path details are included.
The byte count is the actual UTF-8 message size. The token estimate uses roughly four
characters per token; it is **not** a billing quote or an exact tokenizer count.
The runtime also supplies a fixed read-only system instruction and protocol/authentication metadata.

Profile masking is enabled by default for names beneath `\Users\`, case-insensitively.
Aliases are consistent within a message and distinct between profiles. **This is not
anonymization:** other sensitive folder names, custom profile locations, drive identifiers
and sizes remain visible. Automatic summaries always mask profiles and exclude the root.
For manual requests, review the entire preview before confirming. Changing a privacy control
regenerates the preview; confirming freezes that exact version.

Copilot runs in the SDK's empty mode with no tools. Configuration/instruction discovery,
skills, hooks, host Git operations, MCP apps, extensions, image generation, tool search, schedules,
memory and session telemetry are disabled. Because the CLI updates independently of DiskVibe, each session
confirms that the model is offered no tools before anything is sent, and refuses to send otherwise.
Every unexpected tool permission is explicitly rejected. Recommendations are inert,
selectable, natively formatted text, with no executable actions or automatic links.
The prompt requests a scan-status line, disjoint space consumers, likely cleanup categories with safe
manual steps, and three follow-up questions; AI advice can still be wrong and always requires human review.
GitHub processes approved messages under the user's Copilot policies. The Copilot CLI may retain
local runtime/session state in the existing Copilot profile; DiskVibe does not promise deletion
of that state.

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
empty folders, cancellation, bounded top-100 summaries, profile redaction, directory-boundary
overlaps, native consent confirmation/cancellation, automatic summary opt-out/cancellation,
one-summary-at-a-time gating, inert and depth-safe Markdown rendering, drive grouping and low-space
flags, drive-type icons and badges, storage classification (including hypervisor virtual disks), two-level map
click targets, live theme switching, permission rejection and Copilot CLI discovery order.
Disk activity tests read the live PhysicalDisk counters (or require an explained PDH failure instead of zeros),
check that process counters attribute this process's own file I/O, parse disk and drive-letter identities,
average and peak scan reports without turning unreported values into zero, explain shared and virtual disks,
bound the monitor's history, and cover the start-page toggle, error notice, graph drawing and narrow layout.
They do not send scan data to an AI service or require a Copilot account.

An elevated, live-volume performance/compatibility run must be done on a Windows machine with
administrator access; synthetic fixtures cannot establish real-drive scan times or concurrent-change behavior.

Projects:

- `src\DiskVibe.Core`: scanner, immutable approved-message contract, overlap/redaction logic, disk activity
  sampling and scan activity reports.
- `src\DiskVibe`: WPF UI, consent dialog, weighted interactive map, disk activity monitor, Copilot SDK adapter.
- `tests\DiskVibe.Tests`: local regression tests, including native STA UI coverage.