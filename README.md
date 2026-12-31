# DiskVibe

A native, read-only Windows disk space analyzer built with WPF and .NET 10.
Scan and explore locally, then optionally ask GitHub Copilot for reviewable cleanup guidance.

## Run

Download Windows x64 `DiskVibe.exe` from the [latest GitHub release](https://github.com/iricigor/DiskVibe/releases/latest)
and double-click it, or use `DiskVibe-Setup-win-x64.exe` for a per-user installation with a Start menu shortcut
and an optional desktop shortcut. Both executables carry the DiskVibe icon; the installer follows Windows'
light/dark appearance and needs no administrator rights. No installer, terminal or app account is required for disk browsing.

Use **Updates** in the title bar from either the drives or results page to check the latest stable
GitHub release, see your installed version, or open the releases page. Nothing is checked or installed
at startup. **Download & install** downloads the Windows x64 installer, verifies its size and GitHub
SHA-256 digest, and opens the installer only after you click. Finish running scans or analyses first.
The installer upgrades an installed copy; for portable users it creates a per-user installation rather
than replacing the portable executable. Follow the installer prompts and launch the installed version.
Network errors or a missing verified installer leave the releases-page link available for manual updates.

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

The installer definition is `packaging\DiskVibe.iss` and requires Inno Setup 6.7.4 or later. It reuses
`src\DiskVibe\Assets\DiskVibe.ico` directly for setup branding; no icon generation or staging is needed.
To build it locally after publishing the app to `artifacts\DiskVibe`, run:

```powershell
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=0.1.0 .\packaging\DiskVibe.iss
if ($LASTEXITCODE -ne 0) { throw "Installer compilation failed." }
```

CI downloads Inno Setup **6.7.4** from the official GitHub release, verifies its pinned SHA-256 checksum
and Authenticode signature, installs it portably, and uses that exact compiler rather than a preinstalled
runner version. Compiler upgrades require updating both the download URL and checksum.
This verifies the compiler download; it does not code-sign DiskVibe or remove SmartScreen warnings.

The installer is written to `artifacts\release`. Releases are unsigned; Windows may show a SmartScreen
warning. Installation does not install or sign in to Copilot, and uninstalling does not remove saved scan history.

## Using the app

1. DiskVibe opens on **This PC • Storage & Drives** and asks you to choose a drive. Ready drives appear as cards in
   drive-letter order, so they stay in place when their free space changes. Each card says in plain words
   whether the drive has **Enough free space** or **Low free space** (less than 15% free), with a used-space bar
   labelled with the free percentage and the free and total size. **Details** on a card shows its file system,
   storage type and scan method, and **Properties**, which opens the drive's Windows properties.
   Icons reflect the storage detected without administrator rights: NVMe SSD, SSD, hard disk, USB drive,
   SD card, virtual disk (a mounted VHD/VHDX, or a Hyper-V, VMware, VirtualBox or QEMU guest disk), network drive
   or optical drive. A plain drive icon means the storage type could not be detected, rather than a guessed hard
   disk or SSD; hover an icon to see the detected type. The Windows drive carries a Windows badge, and Dev Drives
   (detectable only when running as administrator) a `</>` badge, on top of the storage icon. Drives with
   low free space turn amber with a warning badge.
   While this page is open and no scan is running, capacity and free space refresh automatically every 10 seconds.
   This only queries drive space; it does not scan folders or send anything to Copilot. **Refresh** also reloads the drive list.
   **Monitor performance**, next to **Refresh**, says for each physical disk whether it keeps up, with a notice when
   one is busy and responding slowly, and graphs on request (see [Disk activity monitor](#disk-activity-monitor)).
2. The header is the window's title bar: drag it to move the window, and use the top-right sun/moon switch
   for light/dark mode next to the minimize, maximize (with Windows 11 Snap Layouts) and close buttons.
3. When DiskVibe is not elevated and an NTFS drive could be scanned faster, a bar offers
   **Restart as administrator**. It explains the trade-off and asks before restarting through Windows'
   administrator prompt in a dialog matching the app's light/dark theme. **Keep Standard mode** is the default;
   a restart discards current in-memory results (saved scan history is kept).
4. The bar below the cards holds the automatic Copilot summary choice and **Scan options**. There,
   **Fast NTFS MFT scan** is used for whole local NTFS drives when running as administrator; other drives use
   Standard mode. A card's **Details** shows which method its drive uses.
5. **Click a drive** (or press Enter on a focused card) to scan it right away. If that drive already has
   results, they open instead; use **Scan again** on the results page to rescan. Arrow keys only move the
   selection. Starting a scan cancels a still-running Copilot summary of the previous scan.
   The results page shows progress with discovered folders, files, logical bytes and skips. Next to the elapsed
   time, the current speed (for example `130k folders/second`) is updated every second and rounded to two
   significant digits. Standard mode counts folders as it discovers them; Fast NTFS MFT counts folder records as
   it reads them, and shows no speed while it then resolves folder paths. Hovering over the progress details shows
   what the speed counts.
   The **This PC** breadcrumb stops an active scan and returns to the drives, without changing any files.
   During **Scan again**, the last completed results and Copilot answer stay available, labelled with the
   scan's date and time. **Stop refreshing** discards only the new scan's partial results and keeps the previous
   results, folder selection and conversation; a failed refresh keeps them too. Only a completed scan replaces
   them and can trigger a new automatic summary. When scanning a different drive, the previous drive's results
   are hidden until the attempt finishes; stopping it returns to This PC, where the previous drive still opens
   its results.
   Results open as one workspace: the Copilot answer on the left, and the evidence for it (space map, details of
   the selected folder and folder table) on the right. Drag the divider to resize them; both stay visible.
6. The two-level space map shows each folder as a labelled frame containing its largest subfolders
   (up to 40, plus aggregated remainders and direct files). When a second-level folder holds more than
   50% of the entire currently displayed map, it also shows its largest subfolders inside, stopping at
   the third level. Click a subfolder to open it directly, or a
   frame's header to open that folder. Double-click a row in the compact folder table to drill down. The table
   supports numeric column sorting and name filtering. Enter opens a selected row; Backspace goes up.
   **Up** and **Root** navigate without rescanning. The map always represents the full
   current folder, independently of the table's name filter.
   Between the map and the table, a card describes the selected folder, or the open folder when no row is selected:
   its path, total size, share of the folder that contains it, and a warning when parts of it could not be read.
   The folder selected in the table is outlined on the map; one of the many small folders that the map combines
   outlines their shared tile. **Explain this folder** on the card asks Copilot about that folder (see step 9).
   The **Folder actions** (`...`) button beside it opens the selected or current folder in **File Explorer**
   (the default folder viewer) or copies its full path. Missing folders in a comparison can have their paths
   copied, but cannot be opened.
   Folders directly containing exactly one file, with no other files in their subfolders, get a **One huge file**
   label in the map, table and folder card when the file is **at least 32 MiB AND (at least 256 MiB OR at least 5%
   of all data found by the scan)**. This uses the whole scan, not the current map or drive capacity, so drilling
   down does not turn ordinary files into huge ones. Incomplete folders are not labelled this way.
   Opening such a folder labels its direct-file tile **One huge file** too. This uses existing file counts and
   byte totals; individual file names and contents are not collected.
   The table shows two columns, **Folder** and **Total size** (including subfolders). **Details** adds **Direct**
   size and **Files** columns, direct-file and file counts on the card, and the scan's accounting: method, folders,
   files, skipped reparse records, excluded hard-link aliases and errors.
   Git repository roots carry a **git** badge in the table and space map when a remote is configured;
   **git · local** is pale when no remote is configured, and **git · unchecked** means verification failed.
   With **Details** on, a **Git storage** column appears when the folder table contains repositories; `*` marks
   shared storage.
   Hover badges or sizes for verification details. Candidates come from `.git` files or directories in
   the existing scan, with up to eight bounded, read-only Git checks afterward (10-second timeout per command).
   Git is optional and no remote is contacted. Metadata size is unknown if its directory is outside the scan;
   worktrees can share the same Git storage, which must not be added repeatedly.
   A configured remote is not a verified backup; local commits, branches, stashes and working files may be irreplaceable.
7. A warning appears above the results whenever a scan is incomplete, whether or not **Details** is on. Its
   **Skipped areas** button lists access/I/O errors and reparse skip counts; the same list is always available
   under **Details**. The volume bar beside the scan status shows volume-reported free and total space.
8. After a successful scan, Copilot automatically answers the selected question about the scan
   (by default **Where did my space go?**, from the top 100 folders and their sizes).
   Profile names are masked and the drive root is excluded. Turn off **Auto-summary: ask Copilot after each scan**
   before scanning to keep results local. Failed or cancelled scans never trigger a summary, and
   turning the option off, or picking another question, while the summary is being prepared sends nothing.
   The answer opens with the main takeaway instead of repeating the scan figures already on the page. Then come two
   or three next steps in priority order, each with **Why it matters**, **Do** (one manual action) and **Check
   first**. Doubts, such as an incomplete folder or contents guessed from a name, are stated in the step they
   affect. Every answer ends with three suggested follow-up questions shown as buttons.
   Click a highlighted folder path to open it in your default folder app. Only paths verified against the current
   scan are clickable; unavailable folders or failures to open them show a notice. Opening a folder sends nothing
   to Copilot and leaves the map, answer and conversation unchanged.
   **Show in map**, next to a folder that the answer names, opens the folder that contains it, outlines it on the map
   and selects it in the table. It appears only when that exact path is a folder in the current scan, so a path that
   Copilot got wrong has no link. It only navigates: nothing is sent, opened in Windows or changed.
   The line at the top of the answer says what it is about: the whole drive, one named folder, or the changes since an
   earlier scan. Browsing the map or table never changes the answer, its conversation or what Copilot has been told.
   Starting a comparison requests or restores its own AI answer when Auto-summary is on; stopping a comparison
   keeps the completed answer pinned to those scans.
   Clicking one asks Copilot that question about the same folder summary; the answer is appended below.
   You can also type your own question in **Ask about disk usage or safe cleanup** and select **Ask AI**
   (up to 2,000 characters). Before the first answer, the selected choice's scan data and your question
   are previewed for approval; later questions reuse only the already-shared snapshot, including comparisons.
   Known profile paths in questions use the same masking aliases as the scan; other text you enter is not anonymized.
   A replacement system prompt restricts all AI requests to disk analysis and safe manual cleanup,
   instructs Copilot to refuse unrelated requests, and treats paths and earlier answers as untrusted data.
   This is an instruction to the model, not a guarantee of perfect topic filtering; AI answers still require review.
   **Ask Copilot** on This PC opens the question box without requiring a scan. Without a scan, questions and
   follow-ups share only your typed text and the earlier answer, not drive or folder data. These questions remain
   limited to disk usage and safe cleanup; typed text is not anonymized when there is no scan context.
   Copilot insights are marked with an **AI** badge and a distinct response card. Follow-up questions appear
   as compact chat buttons below the answer without covering it; Copilot is asked to keep each to eight words
   and 60 characters, without full paths or repeated sizes.
   The follow-up area fits the three question buttons rather than squeezing them into a fraction of the pane.
   Unusually long questions scroll independently within a capped area so the response retains its reading
   space. Long status text is kept to one line; hover it for the full message.
   **Review & summarize** lets you preview, change privacy options, then confirm or cancel a manual request.
   Only one summary or question runs at a time. Answers use compact native formatting in a resizable pane.
   After the first answer, automatic sharing obtains the other whole-scan insights sequentially in the
   background. These answers are cached for the current scan and displayed only when you select their question.
   Background requests do not replace the answer you are reading. Follow-ups use the displayed answer's
   own payload and conversation; a manual request or follow-up stops background work before sending.
   **Cancel**, turning automatic sharing off, starting another scan, or closing DiskVibe stops remaining
   requests. Each background request uses profile masking, excludes the drive root, and shares at most
   100 folders. Answers are not reused across scans.
9. Pick what Copilot should answer at the top of the Copilot pane. Hover a choice for what it examines and its
   limits. Each answer is labelled with the choice that produced it. **Auto-summary** turns automatic sharing on
   or off; hover it for what the selected choice sends. The **⋯** menu holds the longer explanations: **What each
   analysis does** (including unavailable analyses), **What is shared with Copilot** and **Copilot setup &
   sign-in help**. They stay out of the reading area so the answer receives most of the pane's height.
   Clicking a choice displays its own cached answer and follow-up questions, or waits for its background
   request. With automatic sharing off, a missing answer requires **Review & summarize** confirmation.
   **Explain this folder** is generated on demand for one folder below the scan root. Use the button on the
   folder's card between the map and the table, or the choice at the top for the folder selected there. The answer
   stays about that folder while you browse; use the button again to ask about another one. With automatic sharing
   on, and a first answer already received, the button asks at once. Otherwise it opens the review first, and the
   current answer stays until you confirm. A folder that was already explained is shown again without sending anything.
   Every answer is read-only advice; DiskVibe never deletes or changes files.
   Listed repositories also include prepared Git remote status, metadata paths and measured storage sizes in
   the approved AI payload, with profile masking applied. Remote names, URLs and verification errors are not shared.
   **What can I review to free space?** prefers specific cleanup candidates inside a repository to a whole-repository
   storage review; it never counts both. Repositories without nonempty matched candidates remain storage reviews,
   not a claim that Git history is disposable.
   Prompts prohibit deleting `.git` or pruning history and distinguish shared storage and unknown sizes.

   | Choice | Examines | Limits |
   | --- | --- | --- |
   | **Where did my space go?** (default) | Largest folders: the 100 largest folders by recursive size, for the main takeaway and what to do next. | Nested folders overlap and are never added together; individual files are not listed. |
   | **How is my space divided?** | Space distribution: how the scan divides into its top-level folders and the main subfolders of the six largest, as shares of the measured total. | Up to 40 top-level folders and 10 subfolders each; smaller and empty ones are grouped. Logical sizes can differ from the drive's used space. |
   | **What can I review to free space?** | Cleanup opportunities: caches, temporary files, logs, downloads, developer build outputs, OneDrive local copies and virtual disks, plus Git repository storage reviews, each with a manual step and checks. | Cleanup locations are matched by name and location; possible `bin`, `obj`, `build` and `dist` outputs require a locally verified Git ancestor, not a remote or a backup. Contents, ages and rebuildability are not verified. In Windows, Program Files, installer stores and recovery areas only specific Windows-managed cleanup locations are matched. Git metadata is excluded from cleanup matching. |
   | **Explain this folder** | Selected folder: how the subfolders and files of the folder you select or open divide it, and its largest nested folders. | Needs a folder below the scan root; choosing it generates an answer when automatic sharing is enabled, otherwise the message is reviewed first. A new scan has no chosen folder yet, so its automatic summary answers **Where did my space go?** |

   Some analyses are not offered because they need data the scanner does not capture, and DiskVibe does not
   guess them from folder sizes: **Largest files** (individual file names and sizes), **File types** (file
   extensions), **Old files** (modification and access times) and **Duplicate files** (sizes and content
   hashes, which would require reading file contents).

10. Every completed scan is saved on this PC (see [Scan history](#scan-history)), and the bar above the map
    names the previous scan of the same drive. Select **Compare with previous**, or choose any saved scan of the drive in
    **Scan history…**, to see what grew since then. The bar answers first, such as *Docker grew the most: +12.4 GiB since
    December 12*, then names up to two other increases and the largest decrease. It says just as plainly when the drive
    mostly shrank, when no folder changed much, or when the scans cannot tell. Select a named folder to show it in the
    map and table. See [how the summary is chosen](#scan-comparison-summary).

    The folder table adds **Before** and **Change** columns and lists the largest changes first, in bold, including
    folders that this scan did not find, marked *removed* (the **Direct** column stays hidden meanwhile). Each row is one
    subfolder, and its change already includes every change inside it, so nested changes are never added together.
    The usual order returns when you stop comparing.

    A warning stays in the bar when the scans used different methods, the drive's label, file system or capacity
    changed, either scan was incomplete, or the saved scan is newer. **Totals and limits** shows the drive totals, the
    open folder's own change and the limits of the saved scan. **Stop comparing** returns to the plain view.

    The change data is computed locally. With **Auto-summary** on, comparing also sends both scans' totals,
    warnings and up to 100 profile-masked folder changes for an AI summary. Completed comparison answers and
    follow-up conversations are cached for this scan; reopening the same comparison does not request another answer.
    With Auto-summary off, comparison remains local unless a cached answer exists or you use
    **What changed? Ask Copilot…** to preview and confirm a message. The answer leads with what grew and what to do about it.

    **Scan history** on This PC lists, deletes and stops saving scans. In the comparison picker, other drives/scopes
    and the open results are grayed out and cannot be compared, but can still be deleted. Reopening the same comparison
    reuses its in-memory result until a new scan is presented or its saved baseline is deleted.

### Practical manual cleanup guidance

The deterministic cleanup catalog supplies both a manual step and **Check first** conditions. The same
catalog annotates folders already included in the largest-folder, distribution, selected-folder and
comparison payloads, so those AI answers use the same guidance without sharing more folders.
Follow-ups keep the exact approved snapshot. Shared prompts also apply these principles to general disk
questions; answers remain advice, never executed actions or shell commands.

| What to review | Suggested manual action and important limits | Official guidance |
| --- | --- | --- |
| Generated project outputs | In a trusted project, prefer the IDE's Clean action (Visual Studio: **Build > Clean Solution**). Outputs can usually be rebuilt when source, assets, tools and dependencies remain available. A folder name or Git ignore rule is not proof; preserve unique releases, local configuration and source. DiskVibe does not know which projects are old or unused. | [Visual Studio clean](https://learn.microsoft.com/en-us/visualstudio/ide/building-and-cleaning-projects-and-solutions-in-visual-studio), [.NET build outputs](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-clean), [Git clean cautions](https://git-scm.com/docs/git-clean) |
| NuGet packages and caches | Use Visual Studio's **NuGet Package Manager > Package Manager Settings > General > Clear NuGet local resources**. This affects shared caches, not just the selected folder. Stop builds first and confirm exact packages and private feeds remain accessible; restores download them again. | [NuGet local resources](https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders) |
| npm cache and project dependencies | Prefer the tool's cache verification/cleanup controls when space is needed. npm's download cache is self-healing; routine clearing is not a performance fix. Installed dependencies are separate, and restoring them needs manifests, lockfiles and available packages. | [npm cache](https://docs.npmjs.com/cli/v11/commands/npm-cache/) |
| Temporary files, Downloads, Recycle Bin and Windows.old | Review Windows **Storage > Temporary files** selections. Inspect personal files before removal; deleting the previous Windows installation ends rollback. Storage Sense applies to the system drive; use **Storage used on other drives** elsewhere. | [Windows Storage Sense](https://support.microsoft.com/en-us/windows/experience/storage-filemanagement/manage-drive-space-with-storage-sense) |
| OneDrive local copies | After checking sync completed and the online copy is accessible, choose **Free up space**, not Delete. Online-only files need internet; deleting synced files also deletes cloud copies. Folder totals do not establish local allocation or savings. Only conventional profile-level OneDrive locations are matched. | [OneDrive Files On-Demand](https://support.microsoft.com/en-us/onedrive/save-disk-space-with-onedrive-files-on-demand-for-windows) |
| Docker, WSL and VM storage | Start with unused images in Docker Desktop or review VMs in their owning tool. Back up needed guest files and databases; unused volumes are not necessarily disposable. Never delete virtual disk files directly or promise that guest deletion shrinks the host disk. | [Docker Images view](https://docs.docker.com/desktop/use-desktop/images/), [Docker object and volume cleanup cautions](https://docs.docker.com/engine/manage-resources/pruning/) |

Build-output matching excludes system/installer areas, Git metadata and folders inside already recognized
dependency/cache locations. No contents, timestamps, cloud status or remote backups are inspected.
Matched sizes describe data to review, not a reclaimable-space estimate. Research sources above were
reviewed on December 28, 2026; the app does not fetch them or send data to them at runtime.

### Disk activity monitor

While a scan runs, its header names the method. **Standard scan (slower)** visits folders individually and explains
why the fast NTFS path is unavailable (for example ReFS, missing administrator access, or Fast mode turned off).
After 10 seconds the header says the scan is taking longer, with relevant live activity when monitoring is enabled;
elapsed time alone does not establish a bottleneck. Standard directory enumeration shows **about N% of used space**:
logical file sizes found divided by capacity minus free space, measured at scan start. This is approximate coverage,
not time remaining or physical bytes read. Compression, sparse files, repeated hard links, inaccessible areas and
filesystem metadata can make the totals differ. The estimate is capped at 99% while running; unknown or zero used
space and later phases (such as Git checks) keep an indeterminate bar.

**Monitor performance** is an optional on/off switch, initially off. Its choice is saved locally and monitoring
starts automatically on the next launch when enabled. While it is on, DiskVibe reads the local Windows
PhysicalDisk performance counters once per second (the source Performance Monitor uses; no administrator
access needed) and shows one line per physical disk, labelled as in Task Manager, such as `Disk 0 (C: D:)`: first its
state in words (see [When a disk is struggling](#when-a-disk-is-struggling)), then its active time, read and write
speed. **Graphs** opens the full view, with each disk's storage type and:

- **Active time** (%): the share of the last second in which the disk had at least one request in progress
  (100 − `% Idle Time`). 100% means continuously busy, not that the disk reached its maximum speed.
- **Read** and **Write** in bytes per second (binary units such as MiB/s), **I/O operations** (completed requests per
  second) and **Response time** (average milliseconds per request). Each metric has a one-minute graph:
  active time uses 0-100%; the other graphs scale independently to their labelled maximum, with gaps for missing values.

Drive letters on the same physical disk share one row because they share its activity; they are not independent
devices. A virtual disk (VHD/VHDX) is a file stored on another disk, so its activity also appears on that disk.
Network and optical drives have no row. A value Windows does not report is shown as `n/a`, and unavailable or
denied counters are explained with their PDH status code instead of being shown as zero activity.

The **DiskVibe** line under the graphs is this app's own I/O across all drives, from Windows process I/O counters: read, write, and
other (directory listings and device requests). It includes reads served from the file cache and excludes writes
Windows makes later on DiskVibe's behalf, such as folder timestamp updates, so it is not a share of any disk's activity.
Windows reports per-app activity per disk only to administrator tracing tools such as Resource Monitor, which
DiskVibe does not use.

Monitoring stays available during a scan: the results page has its own **Monitor performance** switch under
**Details**, and the live panel takes the place of the still-empty space map. During a scan only the physical disk
holding that drive is shown, together with any backing disks Windows identifies for a local VHD/VHDX.
Backing rows are labelled and show their own performance. These include other activity; never add virtual and backing
disk values together. Failed lookups are explained, not replaced with guesses from busy disks. A guest VM's host disk
may not be visible on this PC. Unidentified, network and optical drives show an explanation instead of unrelated disks.
Samples taken during a scan are shaded.
When the scan completes, is cancelled or fails, DiskVibe keeps an **activity report** for it in memory
(it is not saved to scan history): drive,
scan method, outcome, duration, the average and peak of each metric for every disk, and DiskVibe's I/O during the
scan. Open it as plain text you can copy, for example to compare scan methods, with **Activity report** under
**Details** on the results page or **View report** in the activity panel. Monitoring
adds one small counter query per second on a background thread and keeps one minute of history per disk. Nothing
is uploaded and no AI is involved.

#### When a disk is struggling

While monitoring is on, a highlighted notice above the disk lines says when a disk is struggling and what that means:
**D: is continuously busy and responding slowly.** Other work may feel slower. On the results page, except during a scan, a button in the
title bar says the same in short form and opens the start page with the notice. Each disk's line shows its state:

| State | Meaning |
|---|---|
| **Measuring...** | Fewer than 8 usable seconds so far. |
| **No lasting slowdown** | Neither of the next two applies. |
| **Busy, but no lasting slowdown** | At least 90% active for most of the last 10 seconds, but not slow for long enough to matter, such as an SSD copying a large file. No notice. |
| **Busy and responding slowly** | At least 90% active *and* slow to respond for at least 8 of the last 10 seconds. Shows the notice. |
| **Unavailable: too few values from Windows** | More than 2 of the last 10 seconds lack a needed value. |
| **DiskVibe's scan can keep this disk busy** | Not judged while DiskVibe scans. |

- **100% active time alone is never a problem.** Slow means an average response time of at least **50 ms for an SSD**
  (SATA or NVMe) and **100 ms for every other disk**, including one whose type is unknown. A hard disk that is 100%
  busy with a 200 ms response is slow; an SSD that is 99% busy with a 13 ms response is not.
- **The notice does not flicker.** It appears after 8 slow seconds at the earliest and goes away only when 12 of the last
  15 seconds are clearly better: below 75% active, or below half the response limit (25 ms or 50 ms).
- **Missing values prove nothing.** A second without active time or response time counts neither as healthy nor as slow.
  A disk that is busy but completes no request has no response time to report. Such a second counts as slow only
  next to seconds that were measured as slow.
- **DiskVibe's own scan is not reported as a problem.** The scanned disk is not judged during a scan or for 5 seconds
  after it, and is then measured from scratch. Virtual disks and disks of unknown type are not judged during a scan
  either, because Windows does not report which disk stores a virtual one. If the scanned disk itself is virtual, of
  unknown type or not identified, no disk is judged.
- **Shared, virtual and unlettered disks are named as such**, for example *D: and E: share a disk that is continuously
  busy* or *Disk 2 (no drive letter)*. For a virtual disk, the notice adds that its activity also appears on the disk that stores it.
- Screen readers announce a disk becoming slow and the end of that state, once each, and never individual samples.

The state describes how a disk responds now. It is not a check of the disk's health, and it is separate from **Low free
space** on the drive cards, which has its own wording and icon. DiskVibe can't tell which app is using a disk; Resource
Monitor in Windows can show that. The state stays on this PC and is never part of a message to Copilot.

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
- Total size (recursive) includes descendants. Direct size includes only files immediately inside a folder.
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

### Why a disk can be 100% busy during a scan

Standard enumeration lists every folder. On a first scan, the file system has to read folder metadata that is not in
the Windows cache yet, using many small, scattered reads, so the scanned disk can stay busy up to 100% of the time. That is
expected, not a fault, and DiskVibe does not report it as a [struggling disk](#when-a-disk-is-struggling): Standard enumeration reads directory listings, not project file contents; subsequent Git checks read repository metadata only. Measured with the monitor on one PC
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
- For a quick result, the biggest-changes summary checks all saved folders plus the 100 largest current folders
  not recorded before, rather than calculating changes for every small new folder. **Totals and limits** and the
  Copilot preview disclose this limit when it applies. Smaller folders still show their individual changes
  when you browse them; totals always cover the whole scan.
- When a Standard scan could not fully list a folder (for example because access was denied), DiskVibe does not
  guess what is beneath it: folders there show an *unknown* earlier size, or are listed as *not found* rather than
  removed, and are marked partial, as are folders whose sizes may be undercounted. Unknown changes are not ranked
  or sent to Copilot.
- Sizes are compared under each scan's own accounting rules. A Standard scan compared with a Fast NTFS MFT scan,
  a different disk behind the same drive letter, or an incomplete scan is flagged in the comparison bar and in the
  Copilot message rather than presented as plain growth.

#### Scan comparison summary

DiskVibe writes the sentence in the comparison bar itself, without Copilot:

- A change is named only when it is confirmed to be at least 0.05% of the measured size, rounded to 50 MiB and never
  less than 100 MiB: about 500 MiB on a drive with 1 TiB of files. Rows with a change that large are bold.
- It names the most specific folder that explains most of a change, such as `Docker` rather than `Users`, and never two
  folders where one is inside the other. Removed folders are named but have no place in the current map.
- When the earlier size is only known to be below a limit, it gives the confirmed part, such as *at least +5 GiB*. If only
  unknown or uncertain changes are that large, it says that it can't tell what changed.
- It says *may have grown* when the scans counted space differently or the folder was not fully read, and limits the claim
  to areas both scans could read when another folder was not.
- It states what changed, never why.

### Optional Copilot setup

AI requires an eligible GitHub Copilot subscription and the GitHub Copilot CLI installed with an existing external
[Copilot CLI sign-in](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli).
DiskVibe starts that CLI rather than bundling its own copy. It uses `COPILOT_CLI_PATH` (an absolute path) if set,
then the first `copilot.exe` on `PATH`, then the per-user WinGet install. `COPILOT_CLI_PATH` pins a specific executable.
The CLI always runs without administrator privileges, even when DiskVibe is elevated for fast NTFS scanning.
A local DiskVibe launcher preserves the SDK's stdio connection and uses a copy of the same user's unelevated
Windows desktop token, without switching users or requesting credentials.
It verifies the CLI process before allowing it to run. If Windows cannot provide or use an unelevated token
(for example, with UAC disabled, no desktop shell, or an app elevated under a different account),
the request fails without sending anything; restart DiskVibe without
administrator access to use Copilot. Fast scanning itself remains elevated.
DiskVibe uses the signed-in user's existing Copilot profile (`%USERPROFILE%\.copilot`);
it does not collect credentials, require a Microsoft account, or introduce an app login flow.
Use **Copilot setup & sign-in help** in the Copilot pane's **⋯** menu for instructions and the official documentation.
**Re-check Copilot** is also in that menu. Both actions appear below the answer when a request fails.

1. **Missing CLI or PATH:** in a new PowerShell window, run `winget install GitHub.Copilot`.
   Open another new PowerShell window and verify `copilot --version`. If already installed but not found,
   add the folder containing `copilot.exe` to your user `PATH`, or set `COPILOT_CLI_PATH` to its full path.
   Restart DiskVibe after changing either environment variable.
2. **Installed but unable to answer:** run `copilot`, enter `/login`, and follow the GitHub sign-in prompts.
   Ask `What day is today?`, or test from PowerShell with `copilot -p "What day is today?"`.
   If that fails, check the network and Copilot access for that account. Update a WinGet installation with
   `winget upgrade GitHub.Copilot`, or use its original installation method; update DiskVibe too if incompatible.
3. **Return and retry:** choose **Re-check Copilot**. It starts a fresh CLI connection and checks sign-in,
   with a 30-second timeout; it sends no scan data, makes no AI query, and does not retry analysis automatically.
   A successful check does not guarantee that an AI query will work. Use **Review & summarize** for the selected
   analysis or **What changed? Ask Copilot** for a comparison, then review and confirm the new message.
   For a failed question, enter it again and choose **Ask**. Existing scan results stay available; no rescan is needed.

No Copilot client is started during app launch, scanning, browsing, comparing, payload preview, or
cancellation of the consent dialog. The explicit **Re-check Copilot** action starts one only to check CLI readiness and sign-in.
After a completed scan with automatic summaries enabled,
or a manually confirmed request, DiskVibe creates a fresh, tool-free Copilot session.
Manual requests send the **same immutable message instance** shown in the preview.
Authentication and runtime failures are shown in the guidance panel; local browsing continues.
**Cancel** aborts the actual inference turn; a three-minute timeout also applies.
Already-sent data cannot be recalled, and interrupted advice is labeled incomplete.

### The sharing boundary

The automatic option visibly discloses what is shared before scanning; the disclosure follows the selected
choice. Uncheck it to prevent automatic uploads; use **Review & summarize** instead when you want an
exact preview first.
Turning it off does not recall data already sent; use **Cancel** to stop an in-flight summary.
Both routes send the selected choice's analysis instructions and a bounded JSON snapshot. Every choice includes:

- Drive identifier, filesystem, total/free size, percent free, scan status, scope, capture time, scan method,
  skip/error and excluded-hard-link counts, plus the active scanner's accounting rules.
- Sizes are rounded, culture-invariant strings such as `11.3 GiB` (matching the app's tables), so
  answers never quote raw byte counts. Shares are rounded percentages.

Each choice then adds its own selection of folders, never more than 100:

- **Where did my space go?** Up to 100 folders sorted by recursive size descending, with direct size, recursive file
  count, incomplete flags and the nearest included ancestor (`includedIn`) to make overlaps explicit, plus a
  warning that nested recursive totals overlap and must never be added together. The root is excluded by
  default; including it consumes one of the 100 slots.
- **How is my space divided?** Up to 40 top-level folders with their share of the measured total and, for the six
  largest, up to 10 subfolders each with their share of the parent. Grouped remainders (count, size, share)
  and files stored directly in a folder (size, share, count) make each level add up to its parent.
  Whole-volume scans also include the volume's used space.
- **What can I review to free space?** Up to 100 non-overlapping folders that DiskVibe matched locally, by name and
  location, to well-known cleanup locations or identified as Git repository storage reviews, each with its category, size, share and file count; a
  description and safe manual step for each listed category; and the number and total size of all matches.
- **Explain this folder:** the folder's path, size, share of the scan and file count; up to 40 subfolders with
  their share of the folder and grouped remainders; files stored directly in it; and up to 60 deeper folders
  with `includedIn`.

Listed repositories in every analysis and current comparison rows include prepared `git` data:
remote status (`configured`, `none`, or `unchecked`), profile-masked common metadata directory, measured
logical storage size (unknown when not scanned), incomplete and shared-storage flags, and `backupVerified: false`.
No remote names, URLs or Git error details are included. These details are prepared before the AI request,
not discovered by Copilot; shared storage must not be summed across repositories or added to a containing folder.
Git metadata is not persisted in scan history, so comparisons describe current Git status, not historical changes to it.

A follow-up question resends exactly the JSON snapshot the conversation already shared (with the same
masking and root choices), the name of its analysis, the question, and up to 6,000 characters of the
earlier answer.

**What changed? Ask Copilot…** is available only while comparing and opens the same review dialog.
Starting a comparison also requests this summary automatically when Auto-summary is on. The message contains
comparison instructions and a bounded JSON comparison:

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
Aliases are consistent within a message and distinct between profiles. DiskVibe keeps the mapping locally
and restores profile names in displayed answers and suggested follow-up questions. Follow-ups mask those
names again in the question and earlier answer before sending; the approved JSON stays unchanged.
**This is not anonymization:** other sensitive folder names, custom profile locations, drive identifiers
and sizes remain visible. Automatic summaries always mask profiles and exclude the root.
For manual requests, review the entire preview before confirming. Changing a privacy control
regenerates the preview; confirming freezes that exact version.

Copilot runs in the SDK's empty mode with no tools. Configuration/instruction discovery,
skills, hooks, host Git operations, MCP apps, extensions, image generation, tool search, schedules,
memory and session telemetry are disabled. Because the CLI updates independently of DiskVibe, each session
confirms that the model is offered no tools before anything is sent, and refuses to send otherwise.
Every unexpected tool permission is explicitly rejected. Recommendations are selectable, natively formatted text
with no executable actions and no links to websites or files. The only link, **Show in map**, is added by DiskVibe
after it has matched a path in the answer, with its profile names restored, to a folder in the current scan.
Each choice's prompt asks for a short answer that opens with the takeaway, not the scan figures, states doubts
where they affect the advice, and ends with three follow-up questions. **Where did my space go?**, **What can I
review to free space?** and **Explain this folder** request prioritized steps with why each matters, the manual
action and what to check first; **How is my space divided?** requests shares of the measured total. **What changed? Ask
Copilot…** requests what grew most, then the same kind of steps only when growth is worth acting on; a cause taken from a
folder name must be worded as a guess.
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
one-summary-at-a-time gating, inert and depth-safe Markdown rendering, stable drive order and low-space
flags, drive-type icons and badges, storage classification (including hypervisor virtual disks), two-level map
click targets, live theme switching, permission rejection and Copilot CLI discovery order.
History tests cover saved scans surviving a new store instance without file names, largest-folder pruning and
its ancestor closure, retention, deletion and the persisted save switch, damaged history files, comparison kinds
with per-level change totals that add up exactly, unreadable folders reported as unknown rather than new or
removed, comparability warnings, the comparison summary's wording, threshold and non-overlapping folders, bounded
and masked comparison messages, and the native compare, explain and history-window flows.
Disk activity tests read the live PhysicalDisk counters (or require an explained PDH failure instead of zeros),
check that process counters attribute this process's own file I/O, parse disk and drive-letter identities,
average and peak scan reports without turning unreported values into zero, explain shared and virtual disks,
bound the monitor's history, and cover the start-page toggle, error notice, summary lines, graphs on request and narrow layout.
They also check when a disk counts as busy and slow, sustained entry and recovery, missing values, DiskVibe's own scans,
the wording for shared, virtual and unlettered disks, and that announcements happen only on a change.
They do not send scan data to an AI service or require a Copilot account.

An elevated, live-volume performance/compatibility run must be done on a Windows machine with
administrator access; synthetic fixtures cannot establish real-drive scan times or concurrent-change behavior.

Projects:

- `src\DiskVibe.Core`: scanner, analysis types, scan history and comparisons, immutable approved-message contract,
  overlap/redaction logic, disk activity sampling, disk-pressure states and scan activity reports.
- `src\DiskVibe`: WPF UI, consent dialog, scan history window, weighted interactive map, disk activity monitor,
  Copilot SDK adapter.
- `tests\DiskVibe.Tests`: local regression tests, including native STA UI coverage.