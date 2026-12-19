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
2. The header is the window's title bar: drag it to move the window, and use the top-right sun/moon switch
   for light/dark mode next to the minimize, maximize (with Windows 11 Snap Layouts) and close buttons.
3. When DiskVibe is not elevated and an NTFS drive could be scanned faster, a bar offers
   **Restart as administrator**. It explains the trade-off and asks before restarting through Windows'
   administrator prompt; a restart discards current in-memory results (saved scan history is kept).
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
9. Every completed scan is saved on this PC (see [Scan history](#scan-history)), and the bar above the map
   names the previous scan of the same drive. **Compare with previous**, or choose any saved scan of the drive in
   **Scan history…**, to add **Before** and **Change** columns to the folder table (the **Direct** column steps
   aside meanwhile). Changes are shown level by level, so nested totals are never added together: each row is one
   subfolder, folders the saved scan recorded but this scan did not find are listed last as *removed*, and the bar
   states the current folder's own change and the change of the files directly inside it. The bar identifies both
   scans and shows a warning when they used different scan methods, the drive's label, file system or capacity
   changed, or either scan was incomplete. **Stop comparing** returns to the plain view. Comparing is local; while
   comparing, **Explain changes with Copilot…** previews a bounded comparison message and sends it only after
   you confirm. **Scan history** on This PC lists, deletes and stops saving scans.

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
- Full results live in memory; [scan history](#scan-history) keeps only a bounded summary of each completed
  scan. There is no background scanning, telemetry from DiskVibe, cleanup or deletion of your files, shell
  execution, backup management or synchronization.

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
  file contents, error paths or Copilot answers are stored, and history is never uploaded. Fast NTFS MFT scans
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
  removed, and are marked partial, as are folders whose sizes may be undercounted. Unknown changes are not ranked
  or sent to Copilot.
- Sizes are compared under each scan's own accounting rules. A Standard scan compared with a Fast NTFS MFT scan,
  a different disk behind the same drive letter, or an incomplete scan is flagged in the comparison bar and in the
  Copilot message rather than presented as plain growth.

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

No Copilot client is started during app launch, scanning, browsing, comparing, payload preview, or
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

**Explain changes with Copilot** is available only while comparing and always opens the same review dialog.
It sends comparison instructions and a bounded JSON comparison:

- Drive identifier, filesystem, capacity and scope; for both scans their capture time, scan method, status,
  measured size, used and free space, file count and accounting rules, plus how many folders the saved scan kept.
- The total changes in measured size, used space and file count, and every warning shown in the comparison bar.
- Up to 100 folders with the largest changes (the scan root excluded), each with rounded before/after sizes,
  the change, its status (grown, shrunk, new, removed or not recorded before), incomplete flag and the nearest
  included ancestor (`includedIn`), plus a warning that nested changes overlap and must never be added together.

Profile masking works as for summaries; there is no root option. A follow-up question resends exactly the
comparison JSON the conversation already shared.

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
History tests cover saved scans surviving a new store instance without file names, largest-folder pruning and
its ancestor closure, retention, deletion and the persisted save switch, damaged history files, comparison kinds
with per-level change totals that add up exactly, unreadable folders reported as unknown rather than new or
removed, comparability warnings, bounded and masked comparison messages, and the native compare, explain and
history-window flows.
They do not send scan data to an AI service or require a Copilot account.

An elevated, live-volume performance/compatibility run must be done on a Windows machine with
administrator access; synthetic fixtures cannot establish real-drive scan times or concurrent-change behavior.

Projects:

- `src\DiskVibe.Core`: scanner, scan history and comparisons, immutable approved-message contract, overlap/redaction logic.
- `src\DiskVibe`: WPF UI, consent dialog, scan history window, weighted interactive map, Copilot SDK adapter.
- `tests\DiskVibe.Tests`: local regression tests, including native STA UI coverage.