# DiskVibe

A native, read-only Windows disk space analyzer built with WPF and .NET 10.
Scan and explore locally, then optionally ask GitHub Copilot for reviewable cleanup guidance.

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

The output is one compressed `DiskVibe.exe` of about 70 MiB, almost all of it .NET and WPF: DiskVibe bundles
no Copilot runtime. On first launch, .NET unpacks a few native WPF libraries to a per-user temporary folder,
so that start is slightly slower.
AI summaries use the GitHub Copilot CLI already installed and signed in on the PC, over stdio, through
Microsoft.Copilot.SDK 2.0.16 (runtime protocol 4; verified with Copilot CLI 1.0.128). If a CLI update
changes the protocol, DiskVibe explains that the CLI and DiskVibe must be updated together and sends nothing.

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
warning. Installation does not install or sign in to Copilot.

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
   administrator prompt in a dialog matching the app's light/dark theme. **Keep Standard mode** is the default;
   a restart discards current in-memory results.
4. Choose scan options in the bar below the cards. **Fast NTFS MFT scan** is used for whole local NTFS drives
   when running as administrator (NTFS cards then show **Fast scan**); other drives use Standard mode.
5. **Click a drive** (or press Enter on a focused card) to scan it right away. If that drive already has
   results, they open instead; use **Scan again** on the results page to rescan. Arrow keys only move the
   selection. Starting a scan cancels a still-running Copilot summary of the previous scan.
   The results page shows progress with discovered folders, files, logical bytes, elapsed time and skips.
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
8. After a successful scan, Copilot automatically summarizes the scan with the selected **analysis type**
   (by default **Largest folders**: the top 100 folders and their sizes).
   Profile names are masked and the drive root is excluded. Turn off **Summarize with Copilot after scanning**
   before scanning to keep results local. Failed or cancelled scans never trigger a summary, and
   turning the option off, or picking another analysis type, while the summary is being prepared sends nothing.
   The answer is short. For Largest folders it has a first line with the scan result and a disk overview (size
   and free space), the biggest space users and what is worth checking; every type ends with three suggested
   follow-up questions shown as buttons.
   Clicking one asks Copilot that question about the same folder summary; the answer is appended below.
   Copilot insights are marked with an **AI** badge and a distinct response card. Follow-up questions appear
   as compact chat buttons below the answer without covering it; Copilot is asked to keep each to eight words
   and 60 characters, without full paths or repeated sizes.
   The follow-up area fits the three question buttons rather than squeezing them into a fraction of the pane.
   Unusually long questions scroll independently within a capped area so the response retains its reading
   space. Long status text is kept to one line; hover it for the full message.
   **Review & summarize** lets you preview, change privacy options, then confirm or cancel a manual request.
   Only one summary or follow-up runs at a time. Answers use compact native formatting in a resizable pane.
9. Pick the **Analysis type** at the top of the Copilot pane. Hover a choice for what it examines and its limits,
   or use **About analysis types…** for the full list (including unavailable types). Each answer is labelled
   with the type that produced it. **Auto-summary after scanning** keeps the automatic-sharing toggle compact;
   hover it for the selected payload details or open **Sharing info** for privacy and accounting information.
   These explanations stay out of the reading area so the answer receives most of the pane's height.
   Every type is read-only advice; DiskVibe never deletes or changes files.

   | Type | Examines | Limits |
   | --- | --- | --- |
   | **Largest folders** (default) | The 100 largest folders by recursive size: the biggest space users and what is worth checking. | Nested folders overlap and are never added together; individual files are not listed. |
   | **Space distribution** | How the scan divides into its top-level folders and the main subfolders of the six largest, as shares of the measured total. | Up to 40 top-level folders and 10 subfolders each; smaller and empty ones are grouped. Logical sizes can differ from the drive's used space. |
   | **Cleanup opportunities** | The largest folders in well-known cache, temporary, log, download, package-cache and virtual-disk locations, each with a safe manual step. | Matched by folder name and location only; contents, ages and types are not checked, so nothing is confirmed safe to delete. In Windows, Program Files, installer stores and recovery areas only specific Windows-managed locations (such as Windows Update downloads) are matched. |
   | **Selected folder** | The folder open in the space map: how its subfolders and direct files divide it, and its largest nested folders. | Needs a folder below the scan root, so it runs only from **Review & summarize**; while it is selected, automatic summaries use Largest folders. |

   Some analyses are not offered because they need data the scanner does not capture, and DiskVibe does not
   guess them from folder sizes: **Largest files** (individual file names and sizes), **File types** (file
   extensions), **Old files** (modification and access times) and **Duplicate files** (sizes and content
   hashes, which would require reading file contents).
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
- Results live in memory only; nothing about a scan is saved to disk. There is no background scanning, telemetry from DiskVibe, cleanup or deletion of your files, shell
  execution, backup management or synchronization.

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

The automatic option visibly discloses what is shared before scanning; the disclosure follows the selected
analysis type. Uncheck it to prevent automatic uploads; use **Review & summarize** instead when you want an
exact preview first.
Turning it off does not recall data already sent; use **Cancel** to stop an in-flight summary.
Both routes send the selected type's analysis instructions and a bounded JSON snapshot. Every type includes:

- Drive identifier, filesystem, total/free size, percent free, scan status, scope, capture time, scan method,
  skip/error and excluded-hard-link counts, plus the active scanner's accounting rules.
- Sizes are rounded, culture-invariant strings such as `11.3 GiB` (matching the app's tables), so
  answers never quote raw byte counts. Shares are rounded percentages.

Each type then adds its own selection of folders, never more than 100:

- **Largest folders:** up to 100 folders sorted by recursive size descending, with direct size, recursive file
  count, incomplete flags and the nearest included ancestor (`includedIn`) to make overlaps explicit, plus a
  warning that nested recursive totals overlap and must never be added together. The root is excluded by
  default; including it consumes one of the 100 slots.
- **Space distribution:** up to 40 top-level folders with their share of the measured total and, for the six
  largest, up to 10 subfolders each with their share of the parent. Grouped remainders (count, size, share)
  and files stored directly in a folder (size, share, count) make each level add up to its parent.
  Whole-volume scans also include the volume's used space.
- **Cleanup opportunities:** up to 100 non-overlapping folders that DiskVibe matched locally, by name and
  location, to well-known cleanup locations, each with its category, size, share and file count; a
  description and safe manual step for each listed category; and the number and total size of all matches.
- **Selected folder:** the folder's path, size, share of the scan and file count; up to 40 subfolders with
  their share of the folder and grouped remainders; files stored directly in it; and up to 60 deeper folders
  with `includedIn`.

A follow-up question resends exactly the JSON snapshot the conversation already shared (with the same
masking and root choices), the name of its analysis type, the question, and up to 6,000 characters of the
earlier answer.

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
Each type's prompt asks for a short answer ending with three follow-up questions: Largest folders requests a
scan-status line, disjoint space consumers and likely cleanup categories with safe manual steps; the other types
ask for where the space goes, cleanup candidates and what to verify before cleaning, or what a folder holds.
AI advice can still be wrong and always requires human review.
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
overlaps, analysis-type payloads (distribution partitions, cleanup-location matching outside protected areas,
selected-folder bounds, unavailable types), automatic summaries following the selected type,
native consent confirmation/cancellation, automatic summary opt-out/cancellation,
one-summary-at-a-time gating, inert and depth-safe Markdown rendering, drive grouping and low-space
flags, drive-type icons and badges, storage classification (including hypervisor virtual disks), two-level map
click targets, live theme switching, permission rejection and Copilot CLI discovery order.
They do not send scan data to an AI service or require a Copilot account.

An elevated, live-volume performance/compatibility run must be done on a Windows machine with
administrator access; synthetic fixtures cannot establish real-drive scan times or concurrent-change behavior.

Projects:

- `src\DiskVibe.Core`: scanner, analysis types, immutable approved-message contract, overlap/redaction logic.
- `src\DiskVibe`: WPF UI, consent dialog, weighted interactive map, Copilot SDK adapter.
- `tests\DiskVibe.Tests`: local regression tests, including native STA UI coverage.