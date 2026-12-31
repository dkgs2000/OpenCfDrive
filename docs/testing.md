# Testing

OpenCfDrive has two kinds of tests: unit and contract tests, run by
`dotnet test`, and an end-to-end suite of PowerShell scripts. Both need only
the .NET SDK and rclone, on a developer machine or on CI. None of them needs an
elevated shell.

- [Unit and contract tests](#unit-and-contract-tests)
- [End-to-end tests](#end-to-end-tests)
- [What every run does](#what-every-run-does)
- [Backend-agnostic by construction](#backend-agnostic-by-construction)
- [Scenario matrix](#scenario-matrix)
- [Mount checks](#mount-checks)
- [Where runs keep their files](#where-runs-keep-their-files)
- [Code coverage](#code-coverage)
  - [How the end-to-end suite is measured](#how-the-end-to-end-suite-is-measured)

## Unit and contract tests

```powershell
dotnet test .\OpenCfDrive.slnx
```

`OpenCfDrive.Tests` covers the interop layout, the SQLite store, settings, the
sync scheduler, how often each folder is listed, conflict copies, the updater, the app's window, and contract
tests against the real Cloud Files API and a real rclone. The tests find `rclone.exe` next to the
build output or in a parent folder (the repository root, for instance), else on
`PATH`. A test that needs rclone or the Cloud Files API is skipped, with the
reason, when it's missing.

`ServerDownContractTests` covers a server that is down while a tunnel or proxy
in front of it still answers with an error: folders, uploads, deletes and
downloads that fail then put the drive offline once, with no problem per item.

`ServiceStartTests` starts the built service with settings it must not make a
drive with (another remote's folder, a file that can't be read). It stops
before it registers the folder.

The contract tests register throwaway drives under
`%TEMP%\opencfdrive-<test>\<id>` and remove them at the end. A test run that
crashed leaves its drives registered, and Windows now and then keeps one it was
asked to remove. So before any test runs, the test assembly removes the drives
earlier runs left (`LeftoverTestDrives`): only in those folders, and only
once the folder is gone or untouched for an hour, so a test run going on
beside it keeps its own. The end-to-end suite's drives and your own are never
touched.

`MainFormLayoutTests` opens the app's window, unseen, for each state the drive
can be in (not set up, up to date, syncing, offline, rclone missing, your own
`rclone rcd`, an update ready, long names), and with two and five drives. It does
so on each screen scale the
PC has, with normal and larger text, light and dark, at the size the window
opens at and at its smallest. On every page it checks that no text is cut off, every button
fits its words, nothing overlaps or sticks out, inputs keep room to type, cards
have no empty rows, and the activity list keeps some lines. It also checks that
the spacing follows the screen's scale, that text reads on its background in
both modes, that an open window switches when Windows does, keeping what
is typed, that a theme chosen is saved and stays when Windows
changes, that with several drives each button is about the drive chosen, and
that a drive is added and removed only as the user asked. A
question to the user is answered by the test; one it does not expect fails it,
so no dialog opens on your screen. To look at the pages yourself, set
`OPENCFDRIVE_UI_PICTURES` to a folder before `dotnet test`. The tests then save
a picture of each page there.

## End-to-end tests

The end-to-end tests live in `scripts\tests`. All runs share one implementation
(`E2E-Common.ps1`) and one scenario matrix (`E2E-Scenarios.ps1`). Each run
(`E2E-Run.ps1`) registers a real Cloud Files sync root with Explorer. Runs
differ in the server: `-Backend webdav` (the default), `-Backend s3` (a plain
S3 server with a bucket mapped to the drive), or one of those below.

For these two the server is rclone's own: `rclone serve webdav` or `rclone serve s3` over a
folder in the run's temp folder, in a process of its own. It isn't the
client's rclone. The client reaches it only over HTTP, through its own rclone,
as it would any server.

An HTTP server (WebDAV, S3, OneDrive) is reached through the tests' own proxy
(`scripts\tests\E2E-Proxy.cs`, built at the start of the run), as a user's
server may be behind a reverse proxy. The proxy passes every request on as it
came, and a scenario can have it hold the listing of one folder (a server that
answers, but is slow to list) or the upload of one file (a file still on its
way). The scenarios' own server-side rclone goes to the server itself. Its
log is `proxy.log` in the run's temp folder.

```powershell
.\scripts\tests\E2E-Run.ps1                  # WebDAV
.\scripts\tests\E2E-Run.ps1 -Backend s3      # S3
.\scripts\tests\E2E-Run.ps1 -Backend webdav-apache  # Apache in Docker
.\scripts\tests\E2E-Run.ps1 -Backend sftp-openssh   # SFTP (OpenSSH) in Docker
.\scripts\tests\E2E-Run.ps1 -Only "S0*,C11"  # only some scenarios
```

### Against Apache

`-Backend webdav-apache` runs against Apache's own WebDAV server instead:
the official image, with its stock configuration and only what WebDAV and a
login need added. It needs Docker, and the image has to be there already
(`docker pull httpd:2.4`); a run downloads nothing. The container is paused for
the scenarios that take the server offline, so none of them is skipped, and it
is removed at the end. Its log is `server.log` in the run's temp folder.

With `OPENCFDRIVE_E2E_HTTPD` set to the `httpd.exe` of an Apache for Windows,
that one is run instead of the container. CI does this with the Apache its
Windows machines come with, since they can't run Linux containers.

### Against SFTP

Two backends run against an SFTP server in Docker. A run downloads
nothing, so the image has to be there already:

- **`-Backend sftp-openssh`:** OpenSSH from Ubuntu's packages, with the
  configuration they install and one user. Build the image once:
  `docker build -t opencfdrive-e2e-openssh -f scripts\tests\E2E-OpenSSH.Dockerfile scripts\tests`
- **`-Backend sftp-rclone`:** rclone's own server, `rclone serve sftp`, from its
  official image (`docker pull rclone/rclone`).

As with Apache, the container is paused for the scenarios that take the server
offline, so none of them is skipped, and removed at the end. Over SFTP rclone
makes a hash by reading the whole file, so the client uses none, and the
scenarios expect none. No proxy stands in front of an SFTP server, so the
scenarios that slow the server or hold an upload (S37, S38, C35) are skipped.

CI's Windows machines can't run Linux containers, so there both run without
Docker:

- `OPENCFDRIVE_E2E_WSL` names a WSL distribution that has OpenSSH set up as the
  image has it. `E2E-Setup-Wsl.ps1` makes one, on WSL 1.
- With `OPENCFDRIVE_E2E_RCLONE_SFTP` set, `sftp-rclone` is the rclone on this PC.

### Against OneDrive

`-Backend onedrive` runs against
[microsoft-onedrive-mock](https://github.com/pubkey/microsoft-onedrive-mock),
which answers as OneDrive's own API does and keeps everything in memory. The
client reaches it through rclone's own OneDrive backend (its `tenant_url` names
the mock), so no Microsoft account is needed.

It's the one server here that finds files and folders by their IDs, not by
their paths. rclone remembers the IDs of folders for such a server, and what
goes wrong with that can't show on the others (issue #96).

It needs Node, and the mock from npm, which this gets once:

```powershell
.\scripts\tests\E2E-Setup-OneDrive.ps1 -Folder C:\onedrive-mock
$env:OPENCFDRIVE_E2E_ONEDRIVE = "C:\onedrive-mock"
.\scripts\tests\E2E-Run.ps1 -Backend onedrive
```

`E2E-OneDrive.cjs` starts it, and says what it adds to the mock for rclone.

### Against a real server

`-Backend remote -Remote "myremote:"` runs the scenarios against an
rclone remote you already use, with your rclone config (`-RcloneConfig` picks
another file). The config is only read. Nothing outside one new folder,
`opencfdrive-e2e-<date>-<time>`, is touched, and that folder is deleted at
the end:

- The folder is made and deleted from the remote's root, naming it. Some
  servers redirect a folder path without a trailing slash to `http://`, which
  rclone refuses because it would send the password in clear.
- For a WebDAV remote the folder becomes the remote's root for the rclones the
  run starts (`RCLONE_CONFIG_<NAME>_URL`), so the drive is a remote's root, as a
  user's usually is. Other remotes get the folder as a path. `-RemoteAsPath`
  gives a WebDAV remote the folder as a path too (`myremote:opencfdrive-e2e-…`),
  for a drive set up on a remote with a path.
- What the server keeps (hashes, empty folders, file times) is read from
  `rclone backend features` instead of assumed.
- The scenarios that take the server offline (S18, S31, S33, C24, C30) are
  skipped: only a server the run started can be paused. So are those that slow
  it or hold an upload (S37, S38, C35), and the one that puts 10,000 files on
  it (S39).

While it runs, a drive of yours on that remote shows the folder too.

```powershell
.\scripts\tests\E2E-Run.ps1 -Backend remote -Remote "myremote:"
```

### Two drives at once

```powershell
.\scripts\tests\E2E-TwoDrives.ps1
```

A run of its own, with two drives in one settings file: a service for each, as
the app starts them, each with its own rclone, and each on a server of its own
(`rclone serve webdav`). It checks what only two drives can show:

- each shows its own server's files and sends to its own server;
- a file moved from one drive to the other changes servers;
- while one drive's server is down, or its service was killed, the other goes on
  as before, and the first catches up afterwards;
- the uninstaller's command stops and unregisters both, and nothing is lost.

`Test-Installer.ps1` does the last with the real installer.

## What every run does

`E2E-Run.ps1`, on any server:

1. Builds the solution, then starts a disposable server process and a private
   `rclone rcd --rc-serve` (the client's rclone).
2. Seeds the server, starts the service, and waits for the namespace.
3. Reads and edits `alpha.txt` and `docs\readme.txt`, and checks the bytes on
   both sides.
4. Runs the scenario matrix and prints a PASS / FAIL / SKIP table. Every
   scenario uses its own names, and all of them run even if some fail.
5. Checks the service log markers, and that engine state stays outside the sync
   root and off the server. It also checks that:
   - unregistering and registering the folder again (which drops online-only
     placeholders but keeps the store) lists a folder from the server again
     when it's opened;
   - rclone never received a recursive listing during the whole run;
   - with its database damaged, or gone, the drive doesn't start, says why, and
     leaves the server alone;
   - after a final unregister, the drive folder is a normal folder that
     deletes cleanly.

## Backend-agnostic by construction

The client only ever talks to rclone. The harness talks to the server the way
another user or app would: through a **separate rclone process** (the CLI) that
shares only `rclone.conf` with the client's rclone. It never uses the backend's
own protocol and never uses the client's rclone.

Nothing notifies the client of server-side changes. The servers are plain, with
no change notifications, and the client relies on none. It finds server changes
by listing the folders it has (its background sync), and when a folder is
opened for the first time. The same matrix passing on WebDAV and on S3 is the
evidence that the client depends on rclone alone.

In the E2E service, the background sync runs only when a scenario asks for a
run, through the service's `sync` control request, which is answered once the
run has finished. So each scenario sees exactly the server calls it caused. The
30 s schedule itself is unit-tested (`SyncSchedulerTests`). One thing is looked
at without a run: an opened folder that a window shows or a program lists. A
script that lists such a folder can cause a listing on the server a moment
later (see S44).

That request lists every folder the client keeps current. The timer's own runs
list only those that are due: a folder whose listing came back the same waits
longer each time. How long, what brings a folder back, and what a run does
about a folder the server no longer has are unit-tested against a server that
counts what it is asked (`FolderPollScheduleTests`). The `sync-scheduled`
control request starts a run as the timer does, so a scenario can show that
such a run leaves an unchanged folder alone (S36); with the E2E's interval of
a day no folder listed before is due.

## Scenario matrix

**Two ways to save.** Programs save a file in one of two ways, and the
scenarios use both. Many replace it with a new file (.NET's
`File.WriteAllText`, or a temp file renamed over it); over a placeholder that
leaves a plain file. Others, Notepad among them, write into the same file,
which stays a placeholder whose size Windows keeps a record of. The edit
scenarios below are run both ways where the two take different paths.

**Server side (`S01`–`S44`).** Another app changes the server.
The scenario then has the client run its background sync, lists the folder as
Explorer does, and expects the local side to match:

- add a file; in an existing folder; nested folders
- update a file that is downloaded; one never opened; same size, only the time
  changes
- delete a file (downloaded or not); delete a folder with files
- rename a file; move a file to another folder; rename a folder
- a 3 MB binary file (byte-exact); 40 files at once
- both sides edit the same file: both are kept, the local edit as a conflict
  copy that is uploaded too (the local edit saved both ways)
- the server deletes a file that has an unsynced local edit: the edit is kept
  and uploaded again (saved both ways; saved in place, it also opens whole
  after Free up space)
- the server deletes a folder while a file in it has an unsynced edit: that
  file stays and goes back, the rest of the folder goes
- the client deletes a file the server changed meanwhile: the server's version
  comes back
- the client and the server add different files at the same new path: both
  are kept
- a folder once listed shows as available (no cloud icon) and still gets what
  the server adds
- files and folders with Arabic names, added and renamed on the server
- "Always keep on this device" on a 300 MB server file: one request for the
  whole file, streamed in 4 MB chunks, byte-exact, and the service's memory
  stays far below the file size
- the server changes a file set to "Always keep on this device" and adds one to
  a kept folder: both are downloaded without being opened, and stay kept (S41)
- the server adds files to a folder that holds a downloaded file and is open in
  Explorer, in a window opened by its path and in one opened from the drive's
  entry in the navigation pane: each shows up after F5, with no sync run (S42;
  skipped where no Explorer window can be opened)
- a file changes on the server after its folder was listed, and nothing lists
  the folder again: reading it by its path gives the whole new version at its
  new size, with no error, for a file that grew and for one rewritten at the
  same size; an edit of it then is uploaded with no conflict copy, and a sync
  run afterwards finds nothing changed (S43)
- offline (the server process is paused, so requests hang as on a lost
  network): an opened folder lists its local entries at once, the first
  listing of a folder never opened waits for the server in vain and puts the
  drive offline, that folder is an error, and back online (using the drive checks
  the server) it lists the server
- content hashes, where the server keeps them (S3 here; the WebDAV server
  keeps none, so the same scenarios check the fallback): both sides making the
  same edit is no conflict; the server writing a file again with the same
  content leaves it local; opening a folder for the first time sends no
  per-file request, and a sync run of a folder listed before sends none for
  an unchanged file (counted from rclone's request log, which the S3 run
  keeps with `--dump headers`)
- a slow server (WebDAV and S3, through the proxy): a folder whose listing
  goes past 10 s has the server checked. It answers, so the listing is waited
  for, the folder opens with its files, and the drive stays online. Past
  Windows' wait (50 s) the folder is an error and the listing goes on; when
  it ends, the folder fills in from it, without being listed again
- a folder of 10,000 files opens in full, from one listing (issue #33)

**Client side (`C01`–`C41`).** A local action in the
drive, after which the server is expected to match:

- add a file; in an existing folder; in new nested folders
- edit a file never opened; save a file by replacing it, the same size and
  shorter
- edit a downloaded file in place, as Notepad does, the same size, shorter
  and longer: it's uploaded, and after Free up space it opens
  whole, not cut at its old size
- delete a file; delete a folder with files
- rename a file; move a file to another folder; rename a folder (files inside
  still open); rename a folder never opened and list it at once, as Explorer
  can: it and the folder inside it show their files, and a file
  in it opens, before the rename has reached the server
- move a file out of the drive, like the Recycle Bin does (a server delete)
- save through a temp file that replaces the original
- copy or move a file in from outside the drive
- a 3 MB binary file (byte-exact); 40 files at once
- a file open locally is changed on the server, then saved, with no listing in
  between: the check before the upload sees it, and both versions are kept
- rename a file, then edit it: the edit is uploaded (a rename isn't mistaken
  for a server change)
- make a new file and rename it while its first upload is on its way (the
  proxy holds it), as Explorer's New is followed by typing a name: the rename
  goes through, the file is sent once, and the server ends up with the new
  name only (C35; WebDAV, S3 and OneDrive)
- append to a downloaded file that ends on a page boundary: the edit is
  uploaded
- create an empty folder; create one and rename it right away (Explorer's New
  folder: only the final name reaches the server); create one, let a sync run
  pass, then rename it: the server has it under the new name; move a folder
  with files and a subfolder in from outside the drive. On S3, which keeps no
  empty folders, an empty folder stays here and is never taken for deleted
- folders and files with Arabic names, and a rename
- offline: a delete and a rename made while the server can't be
  reached are kept and reach the server once it answers; nothing comes back
  meanwhile. An edit saved in place offline is uploaded once it answers
- a folder once opened gets what the server changes from "sync now", also when
  it holds nothing local, and never counts as not listed again (S35); failed
  listings fall back to what is on disk, and an unopened folder is listed when
  Explorer opens it
- a program that lists an opened folder has it looked at on the server, without
  a sync run (S44). The scenario only lists the folder, for up to 60 s. While
  the screen is off, or where Windows does not say that it is on, the client
  follows no program's reads: S44 is then a SKIP that says so.
  `FolderReadsTests` has what matters most about it: programs that list, change,
  rename and delete folders notice nothing, also where 2,000 are held below the
  one that is renamed. `OwnFolderReadsTests` has what the drive itself does with
  the folders it holds, which is not to count as a read: going through a marked
  folder, removing one the server deleted, seeing whether one is empty. Both run
  on plain folders, also on a PC in use
- a folder with subfolders, opened before, deleted as Explorer deletes (the
  shell's file operation, which does other than `Remove-Item`): gone here and
  on the server, and it stays gone (C36). `FolderDeleteContractTests`
  has the other cases: flat, empty, never opened, with a downloaded or a
  read-only file, `rd /s`, a refused `rd`, offline, deleted twice, marked by an
  earlier version, and renamed after a refused delete, with a restart in between
- the old name of a renamed folder, on a server that finds folders by ID:
  an empty folder inside it stays (C37); a new folder under the old name, with a
  file, is made next to it, after a rename here (C38) or on the server (C40);
  deleting such a folder, made here (C39) or on the server (C41), leaves the
  renamed one alone
- what is renamed or moved while the service is stopped is renamed on the server
  at the next start, also when a program opens the drive's top folder at once or
  the look for the renames fails at first: `RenamedWhileStoppedContractTests` on
  a real drive, and `UnreportedRenamesTests` with random moves on a model of one.
  Folders open at once meanwhile, one never opened is an error after 4 s and
  fills in later, and the start says how far it is. What was renamed is not
  renamed or deleted again before that is found, and other files can be; after
  the drive was unregistered, no new file replaces one that is only online
- a scheduled sync run does not list again a folder holding a downloaded file
  whose listing did not change, and a server change there waits; "sync now"
  lists it and brings the change (S36)
- Explorer item states cover waiting to upload (cleared after a successful
  upload), conflict copy (kept after it is uploaded), and a failed sync. A file
  that only came from the server never gets one
- Free up space on a file with an unsynced edit: it stays until it's
  uploaded, is freed then, and opens whole again
- what the app's icon shows, read the way the app reads it: the
  service's `watch` answer on its control pipe, a line at every change. While
  a new file is sent (the server paused mid-upload) the service reports it
  as sending, and once it's on the server, nothing left to do. Offline, an
  edit is reported as waiting for the server (S33)

**No needless work.** Every scenario also declares the most it may cost:
uploads, bytes downloaded, server renames, deletes and lookups. The harness
counts every call the client made to rclone (from rclone's debug log, so
nothing the client leaves unlogged is missed) and the bytes Windows asked it to
download. It fails the scenario if the cost went over, or if the scenario
logged an error. For example, renaming a file must cost exactly one server
move: no download, no upload. Each move may also have rclone read its own
config once (`config/get`, for the kind of remote), which asks the server
nothing. rclone may be told to forget the folder IDs it remembers
(`fscache/clear`) only on a server that finds folders by ID. The results table
shows what each scenario cost.

Where the cost differs by server, the scenario says so. On S3 a sync run looks
up the time of each file it finds new or changed (a listing with times would
pay a request per file, changed or not), and a conflict hashes the local file
first (`Get-Budget -TimeLookups`, `-HashesLocal`).

## Mount checks

`E2E-Run.ps1` also checks the mount itself:

- enumerating the sync root is fast (the regression guard for the 60 s cfapi
  time-out)
- `docs` is a directory placeholder and `beta.txt` a dehydrated placeholder; a
  plain read downloads it and the bytes stay
- a lookup for a missing name returns immediately
- the root has an Explorer (`SyncRootManager`) entry
- `attrib +U` (Free up space) on a file, and on a folder with all that is in it
  as Explorer does, removes the local copies; `attrib +P` (Always keep on this device) downloads without opening
- an Explorer window can be opened at the sync root

Whether a file is downloaded is checked by waiting on Windows' attribute change
notifications for it (`Wait-ForAttributes`), not by polling: Windows marks a
file downloaded a moment after the read that downloaded it returns.

## Where runs keep their files

The sync root defaults to `%TEMP%\opencfdrive-e2e[-<backend>]\drive` and is
removed at the end, so the tests never touch your own folders. Pass `-SyncRoot`
to mount somewhere else, or `-KeepRegistration` to leave the mount in place.

Artifacts (the service log, rclone log and summary, and with `-Coverage` the
coverage report) stay in that `%TEMP%` folder. The harness only stops rclone processes it started itself, matched by
that folder, never another rclone running on the machine.

On CI, the Test workflow runs the suite on every server its `e2e` job names
(`.github/workflows/test.yml`) and keeps each
job's logs as an artifact (see [Development](development.md#ci-and-releases)).

If the service or the unit tests' host crashes on CI, the job keeps a
full dump of it (`scripts\tests\CI-CrashDumps.ps1`, through Windows Error
Reporting's LocalDumps) with that build, as the `crash-dumps-<job>` artifact,
and prints what Windows logged: the faulting module and exception code, and for
.NET the exception and its stack. Each job first crashes a probe on purpose to
check that dumps are written, and warns on the run if they are not. The service
now and then dies on CI without a word in its logs; this is how to see why.

## Code coverage

Coverage is there to find code that no test runs. There's no minimum to reach,
and no percentage fails CI. CI measures it for both kinds of tests:

- **Unit and contract tests:** coverlet (`coverage.runsettings`) counts lines
  and branches. The job sums them up on the run's page and keeps the report
  (`coverage.cobertura.xml`) in its `unit-test-results` artifact.
- **End-to-end suite:** Microsoft's `dotnet-coverage` counts the lines of the
  service each end-to-end job runs. Each job keeps its report in its
  `e2e-<backend>-logs` artifact.

The **Code coverage** job runs after the others and combines their reports on
the run's page. For each assembly it shows the lines the unit tests run, the
lines the end-to-end suite runs, and the lines either runs. Below that come the
files with the most lines no test runs. A line counts as run if any report ran
it, so the numbers stay true after a job fails: that job's lines just don't
count, and the summary names it.

To measure it yourself:

```powershell
dotnet test .\OpenCfDrive.slnx --settings coverage.runsettings
.\scripts\tests\Coverage-Summary.ps1
.\scripts\tests\E2E-Run.ps1 -Coverage
```

An end-to-end run with `-Coverage` prints its own summary at the end and
leaves its report in its temp folder (`%TEMP%\opencfdrive-e2e` above). To
combine reports, name a group for each with `Name=`. Each group gets a column,
and folders give their newest report:

```powershell
.\scripts\tests\Coverage-Summary.ps1 -Path "Unit=OpenCfDrive.Tests\TestResults", "E2E=$env:TEMP\opencfdrive-e2e*"
```

The two tools count the same lines, but for about twenty that only Microsoft's
tool counts: the initial values of auto-properties
(`{ get; init; } = string.Empty;`) and a few lines of lambdas. Microsoft's
reports have no branches, so the combined summary shows lines only.

### How the end-to-end suite is measured

The scripts start the service as a process of its own, more than once a run,
and always end it by killing it, as Uninstall does. A tool that writes what a
process ran when the process exits, as coverlet does, would get nothing. With
`-Coverage` the scripts:

1. Get `dotnet-coverage` with `dotnet tool restore`. Its version is pinned in
   `.config\dotnet-tools.json`, which Dependabot updates like the NuGet
   packages.
2. After the build, instrument `OpenCfDrive.Core.dll` and the service's own
   DLL in its `bin` folder (`dotnet-coverage instrument`), after copying the
   originals aside. The settings are in `scripts\tests\E2E-Coverage.xml`.
3. Start a collector in the background (`dotnet-coverage collect
   --server-mode`). Instrumented code writes what it runs straight into memory
   it shares with the collector, so a killed process loses nothing. Every
   service process of the run counts, including the restart and the
   `--unregister` calls.
4. At the end, have the collector write `coverage.cobertura.xml`
   (`dotnet-coverage shutdown`), then put the original DLLs back. If a run is
   stopped before that, the next build puts them back. Instrumented DLLs still
   work without a collector, but the service then waits about 10 s at start.

Measuring adds a few seconds to a run: instrumenting and starting the collector
take about 3 s, and the scenarios run as fast as without it. The scripts turn
off the tool's usage data (`DOTNET_COVERAGE_TELEMETRY_OPTOUT`). The tool's own
logs are the `coverage-*.log` files in the temp folder.
