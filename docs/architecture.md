# Architecture

How OpenCfDrive turns an rclone remote into a cloud drive, and the rules the
code relies on. Many of them come from bugs, so read this before changing the
sync engine.

- [Overview](#overview)
- [The namespace model](#the-namespace-model)
- [Invariants](#invariants)
- [Detecting conflicts](#detecting-conflicts)
- [What tells a change](#what-tells-a-change)
- [Expected behaviour, not bugs](#expected-behaviour-not-bugs)
- [Why .NET and Explorer sometimes disagree on placeholder state](#why-net-and-explorer-sometimes-disagree-on-placeholder-state)

## Overview

OpenCfDrive is a sync client built on the Windows Cloud Files API (`cfapi`, the
API OneDrive uses, and the "Cf" in the name). It talks to the server only
through the [rclone Remote Control API](https://rclone.org/rc/), so it works
with any backend rclone supports.

```
Explorer, other programs
      │  list, open, save, rename, delete
      ▼
Cloud Files driver (built into Windows)
      │  callbacks and notifications
      ▼
OpenCfDrive.Service ──── HTTP ────► rclone rcd ────► your remote
      │        ▲
      │        └──── named pipe: status, stop, sync, transfers, watch ──── OpenCfDrive.exe (the app)
      ▼
SQLite state in %LOCALAPPDATA%\OpenCfDrive\state
```

- **`OpenCfDrive.Service`** registers the drive folder as a sync root, answers
  the Cloud Files callbacks (listing folders, downloading file data,
  acknowledging deletes and renames), watches the folder for local changes,
  and runs the background sync. It starts and supervises its own `rclone rcd`,
  unless the user runs one.
- **`OpenCfDrive.App`** is the notification area app. It edits the settings,
  starts and stops the service, shows its status and asks it to sync now
  over a named pipe, and updates itself. It starts the service again when it
  crashes, at most three times an hour. It tells a crash by the exit code
  (`ServiceRestarts`): a negative one, except -1 (what `Process.Kill` gives,
  as for the installer's `--stop`) and Ctrl+C's 0xC000013A. Its icon shows the drive's state,
  which the service sends over the same pipe as it changes (see
  [The notification area icon](#the-notification-area-icon)).
- **`OpenCfDrive.Core`** holds everything shared: the interop, the sync
  engine, the rclone clients, the store and the settings.

A drive is its folder. Each one in the settings has a service of its own
(`--drive <folder>`), with its own rclone, so one that fails or waits for its
server does not hold up another. What belongs to a drive goes by a hash of its
folder (`SyncStatePaths.NameOf`): the database, the logs, the pipe, the mutex
that keeps a second service away, and the name rclone gives its uploads, since
drives can share an rclone that the user runs. Two drives never have the same
folder or remote, nor one inside the other's (`DriveOverlap`): a file moved from
one to the other would be deleted by the first where the second has just put it.
The service refuses such a drive too, as the settings can be edited by hand.
In the app, `Drive` has what belongs to one: what is known of it, its start and
stop, its start again after a crash, and the user told of what nothing gets
over by itself. One
start, stop or save of a drive runs at a time, whatever the others are at.
`DriveList` has them all. It reads the settings file again at every look and
before every change, as it can be edited by hand: a drive whose folder is still
in it goes on as it is, saving one writes nothing of another, and one that is
not in it any more is stopped, as nobody would see that it runs. While the file
can't be read, the drives known stay, and nothing is started or saved. How
rclone runs is the same for all of them, so a change of that stops every drive
first, as an update does; if one does not stop, nothing changes and the others
start again. `TrayApp` shows them: one icon with the worst state of any
(`DriveIndicators.Rank`), and one window, about the drive chosen in it.

One added in the window goes to the end of the file and starts; no other is
touched. It gets a new database, unless its folder is still registered as this
remote's drive (`DriveChange`), as after the settings were lost. Removing one
stops it, unregisters its folder, takes it out of the file, and last deletes its
database, in that order: if a step fails, the drive is still in the settings and
is started again. A database left behind does no harm, since a drive added or
moved in the window to a folder that isn't registered starts with a new one. A
drive on a disk that isn't there can be removed too, as the disk may never come
back: its database stays, because the folder on that disk is this drive's still.
One whose folder a later drive in the file shares (edited by hand) is neither
removed nor moved: the other would run there next, and upload what is left. One
change of the drives runs at a time (`DriveList.AloneAsync`), because each is
checked against the others as they are.

The provider behaviour is modelled on Microsoft's
[CloudMirror sample](https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/CloudMirror),
the reference cfapi provider. Syncing behaves like Nextcloud's and OneDrive's
clients, and where a rule is copied from Nextcloud the text says so. Unlike
CloudMirror, which creates the whole namespace up front, OpenCfDrive fills each
folder on demand.

## The namespace model

- The remote is the source of truth, read one folder at a time, the first
  time each folder is opened. Nothing is crawled.
- A folder once listed stays fully populated. The background sync keeps it
  current: its runs list it, every run while it changes and less and less
  often while it does not; of the online-only folders (nothing downloaded or
  kept in them) a run takes ten at most.
  A folder a window shows is looked at as it is opened or refreshed, and every
  poll interval while it stays open, whatever it holds.
  Sync runs happen at start, right after the server is back, and on request.
- Local changes are recorded from the Cloud Files notifications and a file
  watcher, and sent to the server in one plan per sync run, which starts a
  second after the last change. The whole drive is read for changes at start,
  once an hour (Nextcloud's full local discovery), and at the next run after
  the watcher lost events (its buffer overflowed, or it stopped and was
  started again). What waits to be tried again after a failure is left to its
  wait by those reads. A local path is looked up in the store whatever its
  case, through an index of its own (`idx_files_local_path_nocase`), so a read
  of the whole drive costs one index search a file, not a pass over the table.
- When the server can't be reached, the drive is offline. It serves what is
  local and keeps local changes until the server answers.

The invariants below spell out how.

## Invariants

- **A drive folder belongs to one remote.** The state database says which
  (`SqliteMetadataStore.Remote`), and the service opens it only for that remote:
  with another, everything that remote doesn't have would be deleted here, and
  deletes still to be sent would go to the wrong server. The service doesn't
  start either when the settings can't be read; it never falls back to the
  default folder. A folder that Windows no longer has registered as a drive has
  to be empty, and starts with a new database (`DriveChange`): an old one would
  delete the files that stayed there and are gone from the server, and send
  deletes from back then. So moving the drive deletes the old folder's database,
  as Nextcloud does when a folder is removed.
- **The remote is the source of truth, read one folder at a time.** Nothing is
  crawled. The first enumeration of a folder by another process (Explorer,
  `dir`, file dialogs) raises `FETCH_PLACEHOLDERS` (population policy `FULL`),
  and `SyncRootConnection` answers it from a live, non-recursive
  `operations/list` of that one directory. It hands out every server entry
  that has no placeholder on disk, including known items whose placeholder is
  gone (after unregistering and registering again, for instance). The
  exceptions are an item the user deleted, moved or renamed whose change has
  not reached the server yet, and a new local file not uploaded yet where the
  server has one of its own (its upload keeps both). Items whose name Windows
  can't use are left out, and listed as not synced (`LeaveOutUnusable`). A server folder
  found on disk as a plain folder (unregistering leaves them so) is converted
  back into a placeholder with on-demand population, so it is listed when
  opened. The
  callback must always be completed. An unanswered request blocks the shell
  until cfapi gives up after 60 s with `ERROR_CLOUD_FILE_REQUEST_TIMEOUT`.
  The new items' rows are written to the state database in one transaction
  before the answer, and the database is kept as Nextcloud keeps its journal:
  WAL, with `synchronous=NORMAL`. A commit per row, each flushed to disk, made
  a folder of 10,000 files take 37 s to open; it now takes about 3 s, most of
  it Windows taking the placeholders.
- **Listed folders stay listed; the background sync keeps them current.** The
  answer sets `CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION`
  and the folder stays fully populated, as Nextcloud's and OneDrive's folders
  do. Windows lists it from disk from then on, and Explorer shows it as
  available: a folder not fully populated carries `OFFLINE` and
  `RECALL_ON_DATA_ACCESS`, which is the cloud icon. A fully populated folder is
  also what the platform needs before it lets a new name be created there; in
  a "partially populated" one it asks again and again until the create fails
  with `ERROR_CANT_RESOLVE_FILENAME`. Server changes in listed folders come from
  the background sync (`SyncScheduler`, copied from Nextcloud's sync runs): one
  run at start, one every 30 s (Nextcloud's `remotePollInterval`;
  `OPENCFDRIVE_REMOTE_POLL_SECONDS` overrides it), one right after the server
  is back, and one on "sync now" (below). A run first sends
  the deletes and renames kept from an offline spell, then lists the listed
  folders (the platform keeps that state on disk) one at a time, parents
  first, never recursively. Not all of them at every run. Nextcloud asks its
  server for one ETag and stops when that has not changed; a plain WebDAV
  server has no folder ETags (and no folder time that changes with what is
  below it), so nothing short of listing a folder says whether it changed.
  Listing every folder at every run is a request per folder every 30 s for
  good, which a drive with many downloaded folders turns into a constant
  stream. So each folder has its own wait (`FolderPollSchedule`): one whose
  listing comes back the same waits twice as long as before, from the poll
  interval up to 30 min (`OPENCFDRIVE_REMOTE_POLL_MAX_SECONDS`), each wait
  spread by a tenth either way; one whose listing changed, or that still has
  something to apply, or that is used here (a local change, a download),
  waits one interval again. "The same" is a fingerprint of the listing: each
  item's name, kind, size, time and hash, but not a folder's own time, which
  rclone reports as the time of the listing on remotes that keep none. The
  top folder is listed at every run. Coming back
  online makes it every folder's turn; a restart does too (the waits are kept in
  memory). A folder the server answers "not found" for was deleted or renamed
  there, or a folder above it was, and those above may not be due for a
  while: they are listed at once, nearest first, until one is found, and its
  listing removes what is gone. Of the folders that hold nothing local a run
  lists the ten that have been due the longest (`OnlineOnlyPerRun`): there can
  be thousands, and they are listed one at a time. What is changed here
  meanwhile is sent by the next run, so a run that has listed such folders for
  5 s stops as soon as another one waits. A folder the server answers with an
  error is tried again after one interval, then after twice as long each time,
  up to the same 30 min: otherwise ten that always fail would be all that a run
  takes. For the same reason one whose listing had the drive go offline comes
  after all others once it is back.
  Folders never opened are not listed until they
  are. The client never relies on server notifications.
- **"Sync now" is a task of its own, beside the runs** (`CheckNowAsync`). It has
  a run send the local changes, and lists every listed folder once, one at a
  time, in between the run's steps and beside its uploads, as the looks at
  folders a window shows do.
  - It is no folder's turn: when each is next listed, and how long it waits,
    stay as they are. It was every folder's turn once, and as a turn that finds
    nothing new doubles the wait, the more often it was asked for, the less
    often quiet folders were listed. There are two exceptions, both for what
    has to be tried again after one interval: a folder that could not be listed
    (one that fails again keeps the turn it has), and one where a changed or
    deleted file was found, which may be open in a program.
  - A folder the server no longer has is removed by the listing of the one above
    it. That it is still there after that is said as a problem by the run alone:
    a run's look and this one can both come before that listing.
  - It has no time limit. Each listing has (5 min), and without an answer from
    the server the drive goes offline, which ends it.
  - The app asks for it with `check`, which is answered once all folders were
    looked at; an upload can go on for hours after that. Closing the connection
    cancels it, between two folders: what a listing found is in the store before
    it is on disk. So there is never one that nobody waits for. `sync`, for
    scripts and tests, is answered once the local changes are sent too.
  - A folder renamed or deleted here, or in such a one, is not known to the
    server by that name until a run has sent it, and is looked at after that.
  - One at a time: another one waits, and then lists every folder itself, as the
    first may be past what has changed since.
- **A folder once listed is never given on-demand population again.** Versions
  up to 0.7.4 did that to online-only folders, to have Windows ask for them when
  they were next opened. Such a folder has its contents on disk but counts as
  not listed, and Explorer cannot delete it: the shell does not look into a
  folder Windows has not listed, tries to remove it as it is, is refused ("not
  empty"), and tells the user nothing. A start clears what those versions left
  (`TakeListedFoldersFromDisk`), but for a folder that has lost something it was
  listed with (registering the drive anew removes what is online-only): that
  one is still to be listed. Nextcloud's client also populates a folder on
  demand once, the first time it is opened, and keeps it current by its sync
  runs from then on.
- **A folder a window shows is looked at on its own** (`ShownFolders`), so it
  does not wait for its turn above. Cloud Files says nothing when a folder
  listed before is opened or refreshed, and marking every opened folder to be
  listed when it is next read is no way round that: Explorer cannot delete a
  marked folder (above), and while the service is not
  running, Windows does not let it be read at all, downloaded
  files included. So the service asks Explorer (`ExplorerWindows`):
  `ShellWindows` lists its windows, each tab as one, and each says when it has
  gone to a folder or been refreshed (`DWebBrowserEvents2`). A window opened
  from the navigation pane gives the folder's path too. The window shows what
  is on this PC at once, and Explorer is told when the look finds more.
  - A folder is looked at as a window opens on it or goes to it, unless it was
    listed less than 10 s ago; as it is refreshed; and every poll interval for
    as long as it is shown, as Nextcloud looks at its server. On a server that takes long to list a
    folder, it waits ten times as long as that took, up to 30 min. A look does
    not change how long the folder waits once its window is closed.
  - It is looked at once more when the last upload to it in a run is over, sent
    or failed, as if it was refreshed then. The upload itself looks up only its
    own file, and a look while it was under way can have shown what is gone
    with it: rclone's temporary file (`name.xxxxxxxx.partial`), where it sends
    a file under one and renames it at the end. One listing per folder and run,
    and none for a folder no window shows. Where a listing takes so long that
    the folder waits for its turn (above), the first such look comes at once
    (it may have been the upload that made the last one slow), and the next no
    sooner than that wait.
  - Looks are one at a time, the folder asked for last first, between the steps
    of a sync run and beside its uploads (which can take hours), but never
    beside another listing, or while the run sends renames, deletes or new
    folders (`_listingGate`): a listing from before one of those, applied after
    it, would bring back what it took away. What is renamed or deleted here but
    not sent yet, and what is being sent (`_beingSent`: the files of a folder
    moved in have no change of their own), a listing leaves alone. A folder
    that was itself renamed or deleted here is looked at after the run that
    sends that.
  - A look that finds the server gone, or is due while it is, is made after the
    first run once it is back, for an online-only folder too. F5 and the
    interval ask for it before that, so it does not wait for a large upload to
    end.
  - Explorer waits while it tells something, so that is only noted and worked on
    from another thread; and nothing of a sync, nor stopping the service, waits
    for Explorer. While it hangs, the folders known keep their turn, and no new
    ones are found. Where it is not there, no folder counts as shown. Other
    programs' windows (a file dialog, another file manager) are not known; that
    they read the folder is (next).
- **A folder any program reads is looked at too** (`FolderReads`), once each
  time, at most every 12 s. The program gets what is on this PC, at once, and
  Explorer is told when the look finds more. Cloud Files has no callback for it
  (`FETCH_PLACEHOLDERS` comes only for a folder not listed yet), but an oplock
  tells: each folder opened before is held open in a way that conflicts with
  listing it, with a read and handle oplock, and Windows asks the holder to let
  go when a program wants to list it. After a start, folders are followed from
  the first full run that has sent its uploads: what is read before is not told.
  - The program waits until it is let go. So a thread that does nothing else
    lets go first of all; what follows is done on others. Measured: 0.4 ms a
    folder, and two handles for each.
  - Two handles, as with one there is a moment between opening the folder and
    getting the oplock in which a program is refused ("being used by another
    process"): one that lists a folder all the time was, one time in six. The
    oplock is taken on a handle that keeps no one from anything, and only then
    is the folder opened again, by the one that conflicts, with
    `FILE_COMPLETE_IF_OPLOCKED` so that it does not wait for the first. None in
    100,000 was refused since.
  - Renaming a folder has Windows ask for every held one below it, one after
    another, and it refuses the rename ("access denied") if one is held again
    before it is through. Held again after a second, that was so from some
    1,500 up, each time. So after a change in any folder none is taken for a
    second, and when ten are asked for within 0.2 s all are let go, for 5 s:
    a folder with 3,000 below it is renamed in 0.1 s.
  - Windows sets no limit to the wait. If the service ends, Windows lets go for
    it; if it crashes, once the report of the crash is written, which programs
    that list the folders may wait for (not tried). If it is frozen, nobody does, and Windows freezes desktop
    programs in Modern Standby, some seconds after the screen went off. So
    nothing is held while the screen is off (`DisplayState`); then only the
    windows and the background sync have folders looked at. A service that is
    suspended by hand (a debugger, Resource Monitor) does block programs that
    list the folders, until it goes on or is ended. The screen is the PC's own:
    over Remote Desktop it may be off, and nothing held (not tried).
  - Which program reads is not told, so Explorer reading the subfolders of the
    folder it shows, a virus scanner or a backup have folders looked at as well:
    a program that goes through 3,000 opened folders has 3,000 listed, one after
    the other. They come after the folders windows show, and a folder just
    listed is not listed again. What is renamed or deleted here meanwhile is
    sent between two of them. Asking Windows for the long name of a file
    (`GetLongPathName`), or finding it by its exact name (`FindFirstFile`),
    reads the folders it is in, too.
  - A folder that is read is held again after 12 s, a little later than it may
    be looked at again: a program that reads it all the time is not told of just
    before that. One in which something changes is let go as well, which is no
    read, and held again after a second; what reads it in between is not told.
    One that is open in a program (a window on it, a command prompt in it)
    cannot be held, and is tried again every 12 s. The top folder never can:
    the file watcher has it open; every run lists it.
  - What the drive itself lists is not to count: it would have the drive look at
    folders on the server for nothing, and for a folder the server deleted,
    whose removal goes through it, again and again. A sync run and a look go by
    the store and by file, and list no folder that is held. Where one is listed,
    it is let go before, and held again only after it:
    - all of them for the hourly look at the whole drive (`LetGo`);
    - one (`LetGoOf`) for writing the state Explorer shows for a file, for which
      the shell lists the folder it is in, and, on a server that keeps no empty
      folders, for seeing whether one that is not listed there is empty here;
    - one with all below it (`LetGoUnder`) for removing a folder the server
      deleted, with the one it is in, where .NET looks it up; and for finding
      the files in a folder that was set to "Always keep".
      Not for as long as those are downloaded.

    Letting go of a folder changes the times that the one above it keeps of it,
    which Windows reports as a change there. So the one above goes first.
- **Fetch from the remote, fall back to the cache.** A listing that fails is
  answered with nothing new and no server comparison. The folder then shows
  what is already local, so nothing local is deleted. A folder with nothing
  here, never opened, is an error (0x80070184, no network), as on a network
  drive, and stays unlisted, so it is listed once the server answers. Not
  shown empty: a program that moves it to another disk would make an empty
  copy and delete this one, and the server's with it.
- **A slow server is not one that is gone** (`ServerConnection.RunAsync`;
  issue #33, a folder of 10,000 files that opened empty). A listing with no
  answer after 10 s has the server checked, as Nextcloud's
  ConnectionValidator checks it apart from the request that is slow: a
  request for one name in the drive's top folder (`operations/stat` with
  `filesOnly`, which never lists a folder: a PROPFIND of depth 0 on WebDAV, a
  HEAD on S3), so it stays small however big the folder is. No answer to it
  within 10 s (offline usually means rclone is up but keeps retrying an
  unreachable server): the listing is given up and the drive goes offline.
  An answer: the listing is waited for, up to 5 min from its start
  (Nextcloud's network timeout), in the background sync and for a folder
  Windows opens alike. Windows' request waits 50 s of that (Windows gives up
  at 60 s); past it the folder shows what is local for now (an error, if it
  was never opened and has nothing here), and the listing goes on: when it
  ends, what it found is handed out as placeholders and the
  folder is marked fully populated, so it opens with them. Explorer is then
  told the folder changed (`ShellNotify`, `SHCNE_UPDATEDIR`): placeholders
  made outside a request from Windows raise no change it sees, so a window
  open on the folder would keep showing it empty. The background sync tells
  it the same way of the files the server adds, and once what the server
  deleted or changed in a folder is applied there. A request for the
  folder meanwhile waits for the same listing, never a second one. Past
  5 min the listing is given up, a problem says so, and the folder is listed
  when it is next opened; the drive stays online.
- **A failed request can be a server that is down**
  (`ServerConnection.WhyFailedAsync`). A tunnel or a proxy in front of a server
  that is down answers in its place: Cloudflare with 530 ("error code: 1033"),
  others with 502. rclone passes that on as any failed request, in words that
  differ by backend, so there is no list of them here. Instead a listing, an
  upload, a delete, a rename or a download that fails without saying whether
  the server is there has the server checked, by the same small request as for
  a slow listing, one for all that fail at once. If the check fails too, the
  drive goes offline and the run stops: the icon shows that, and no folder or
  file counts as failed for it. An upload that fails so takes the drive offline when it
  fails, not when the others of its run have ended, and those that had not
  begun wait. If the server answers it, the failure is that item's own.
  A 403 is an answer: a server that does not allow the name asked for is
  there. A 404 is checked too: rclone's file server, which downloads come
  through, gives it for any file it could not open. Not checked: what already
  says that the server is gone, and a failure of this PC. Nextcloud's client
  ends a run when the top folder can't be listed or the network fails, and
  goes on after a server error in another folder; its `classifyError` notes
  that a 503 should have the server checked instead, as here.
- **Offline is a state, as in Nextcloud and OneDrive.** A request that cannot
  reach the server (no answer, or a failure, and a check that fails too; no
  connection to rclone; or rclone's own network error) puts the drive offline
  (`ServerConnection`).
  Until the server answers again, a folder never opened and an online-only
  file fail to open at once instead of waiting for the server, as a file does
  in Nextcloud, and nothing made here is lost: the runs send
  nothing and every local change waits, deletes and renames in the store's
  journal (`PendingChanges`, so they survive a restart, like Nextcloud's
  journal), with the items they change left alone by listings meanwhile. The
  first run once the server answers sends them in one plan.
  The server is checked again (the same request for one name) when Windows
  reports a network change, when the drive is used, and on Nextcloud's
  schedule: 62 s after going offline, then one more 62 s per failed check, at
  most 8 × 62 s. The app shows "Offline".
  The start asks what the remote can do, for which some remotes connect. It
  waits for that as for any request: a server that does not answer takes the
  drive offline, and the start goes on. The first full run that finds the
  server back asks again.
- **Changes made while the service was not running are sent when it starts**,
  as Nextcloud's local discovery finds them: what was renamed or moved is
  renamed there, edited and new files are uploaded, new folders created. Nothing
  is sent before that look at the drive is over, and no folder is listed for
  Windows: Explorer opens the top folder as soon as the drive is back, and the
  listing would bring back under its old name what was renamed, or take a new
  folder with that name for it. The look can take minutes on a big drive, so
  nothing waits for its end: a folder with anything in it shows what is on this
  PC, as offline. The top folder is not even asked for: registering, which every
  start does, marks it as never opened, and where it was listed before the start
  it is marked so again before the drive is connected. Told each time that
  it is not listed yet, Windows asked for it a hundred times and then kept a
  program waiting for 20 s more. The first run lists it, as every run does.
  Whether it was listed is read before registering, from the drive's entry in
  the folder above it: asked for the folder itself, Windows shows a plain one
  while no service is connected (`IsListedDrive`). Where the drive was
  unregistered meanwhile it is not marked: what was online-only is gone from
  the PC then, and a new file saved under such a name replaced the server's.
  Windows lets nothing new be made in a folder still to be listed.
  Files can be opened, written and saved all the while. But until the look is
  over, only a file at its place may be renamed, moved or deleted, to a name
  nothing else had, as programs do that to save one (`MayMove`). Refused are:
  - folders;
  - a file that was renamed while the service was stopped, or is in or goes to
    such a folder, or gets a name something else had;
  - what a change that waits since before the start has to do with: more may
    have been done there since;
  - what is in a new folder or goes to one, as that can be renamed without
    Windows asking.

  The server would be told of the second change without the first, and do it to
  another item: a file that was only there was lost so. The first such request
  waits 4 s, and is refused then like a folder never opened; those after it are
  refused at once, as Windows asks four times to delete one file. Windows does
  not ask about what is no placeholder: such a file or folder, renamed
  meanwhile, is sent as a new one, and one deleted is not told of. What was
  moved into such a folder while the service was stopped went along, so each one
  that turns up before the look is over is looked at once more
  (`_newFoldersAtStart`), and where something found is gone again by the end,
  the drive is read again.
  One never opened before has nothing to show. It waits 4 s
  (`StartLimit`; a window that waits 5 s counts as hung), then Explorer says
  that the cloud file provider is not running, and the folder fills in once the
  look is over, as with any slow listing. Explorer shows no text of a
  provider's own for this (`CF_SYNC_STATUS` was tried), so the app says it:
  the drive is "Starting", with how far the look is (`SyncActivity.Looked`: the
  files and folders looked at, of those in the store and on the disk). Where
  something is to get a conflict name and a program uses it, the next full run
  looks again, and nothing is synced until the name can be given; folders open
  meanwhile with what is on this PC, as offline, the icon shows it, and the user
  is told once the second look fails too. A look that fails for any other
  reason would fail again: the user is told, and the drive syncs without it
  (`LookAtStart`). Deletes are not taken from it:
  unregistering the drive removes every online-only file, and that must never
  delete them on the server. What is missing comes back from the server instead;
  the deletes made before the service stopped are in the journal.
- **What was renamed while the service was not running** is told by its
  placeholder, which keeps the server path it was last given (its file identity)
  wherever it goes. Where the server will have each item, once it was told what
  the journal holds, is compared with where the item is, and the renames that
  lead there are recorded as if Windows had reported them
  (`UnreportedRenames`). They come in an order the server can follow: the
  folder above an item is in its place first, and its new name is free. Where
  no order does that, what has the name here gets a conflict name: one of two
  items that took each other's names, a folder that has the name of one deleted
  meanwhile (which is still on the server), a folder that something with its
  name was moved into. A rename that changes only upper and lower case is
  not found, and one is left out if something was deleted or renamed at its
  names, above or below them since the start, before it was found, and so is what
  can only be renamed after it; the user is told.
- **New folders, empty ones too, are created on the server**
  (`operations/mkdir`) by the run after they are made, so Explorer's "New
  folder" renamed right away reaches the server under the name that stays. A
  folder moved in from outside the drive is reported alone, so what it
  holds is uploaded with it. Remotes without empty folders (rclone's
  `CanHaveEmptyDirectories`, false for S3 and other bucket stores) cannot hold
  an empty one: it stays here, and its absence on the server is not taken for
  a delete.
- **Free up space never drops the only copy of a change.** It removes the local
  copies of what the server has. A file with local changes it does not have yet
  stays, and is freed once it is uploaded; the platform's own refusal covers
  only what in-sync tells. A file is checked and freed through one handle that
  shares nothing, so no write comes in between, and one a program has open stays.
- **A placeholder's size is the platform's record, not the file's.** A save
  in place leaves the platform's record at the old size. A file it made
  bigger, once freed, downloads back only that much and zeros after it. The
  size is given again when a file is marked in sync after an upload and when
  it is freed, as Nextcloud does (`EditedPlaceholderContractTest`; the E2E
  scenarios C25, C29 and S25 fail without it).
- **A file set to "Always keep on this device" is on this PC all the while,
  also when the server changes it.** Windows refuses to drop a pinned file's
  data, even to replace it (0x80070188), and other files become online-only
  then. So, as Nextcloud does for every downloaded file, the new version is
  downloaded first, to a folder next to the state database (`KeptVersions`),
  beside the sync runs. Only then is the old one replaced: through one handle
  that keeps other programs out, the file is compared with what it was, unpinned,
  given the new size and time, pinned again and filled from that download, so
  the server isn't needed any more. The store has the new version before that
  last step, so a stop in the middle of it leaves a file that is known for what
  it is. If the download fails, the old version stays
  and it is tried again, after the same waits as an upload; the app lists it as
  not synced until then. Another version than the one that failed doesn't wait. A file
  that changes on the server while it is downloaded is downloaded again at once,
  up to 3 times, and isn't told as a failure (as Nextcloud's "File has changed
  since discovery" and its follow-up syncs). If a program has the
  file open, the download is kept for the next try. Kept is what is pinned
  itself or, unless it was freed up on its own, in a pinned folder. A file kept
  but not here (added by the server to a kept folder, or a download that failed)
  is downloaded by the next run. One the server has no more by its turn, or has
  in another version, is no failure to tell: its folder is listed again.
- **The downloads the client starts itself leave 1000 MB free** (`DiskSpace`,
  Nextcloud's limit), on the drive's disk and on the state database's, counting
  what the new versions under way are still to write. A file there is no room
  for is listed as not synced, and every run looks again. What a program asks Windows for
  isn't held back.
- **An edit of a kept file that the server changed too is copied aside at once,**
  as for any other file, and the conflict copy is uploaded. Nextcloud makes the
  copy after it has the server's version, but here that can be behind a long
  queue of downloads, and the edit would be only on this PC until then. The copy
  is made once until that version is in place or its download fails, not for
  each save meanwhile. Until then the file keeps the edit, and says it waits to
  upload, or why it can't be synced.
- **"Always keep on this device" downloads through a handle without data
  access.** A write handle is refused while a program has the file open
  sharing reads only, and refuses such a program for a moment after the file
  already shows as downloaded (`HydratePlaceholderContractTest`).
- **A file that becomes empty on the server needs a flag of its own.** Windows
  takes a new size of 0 as "leave it", unless the update says
  `CF_UPDATE_FLAG_PASSTHROUGH_FS_METADATA`. Without it the file kept its old
  size, was taken for edited here, and its failed upload removed the server's
  file (`UpdateFromRemote_ToAnEmptyFile_LeavesItEmpty`).
- **Local changes are sent in one plan per sync run, as Nextcloud's sync runs
  do.** Nothing is sent the moment it is reported. Cloud Files'
  `NOTIFY_DELETE` / `NOTIFY_RENAME` and the file watcher only record what
  changed (`LocalChanges`), and a run starts 1 s after the last change
  (`SyncScheduler`); the timer's full runs, "sync now" and back online send
  them too. The run plans every item once, read from the drive as it is then
  (`LocalChangePlanner`), and carries the plan out: moves and deletes in the
  order they were made, new folders (parents first), then uploads, three at a
  time. Changes the server made are applied after the plan, in the same run;
  one run at a time, so nothing of one runs beside anything else. Deletes and
  renames are written to the store's journal (`PendingChanges`) the moment
  they are reported and leave it once they reached the server, so one made
  just before the service stops, or while offline, still reaches the server.
- **Explorer is told of each item once it is sent, and of its folder after the
  last one** (`ItemsUnderWay`, `SHCNE_UPDATEITEM`). Marking an item in sync
  is not enough, so the arrows stayed until a refresh:
  - on the file, in a window opened from the drive's entry in the navigation
    pane (`::{NamespaceCLSID}\...`). Only a window opened by the
    folder's path sees the mark, so a test that opens the path proves nothing
    here.
  - on the folder, which Explorer shows as syncing while an item directly in
    it is not in sync, when the upload took a few seconds. It is told once per
    folder, not per item, as it really is syncing until then.

  A state written on an item (waiting to upload, or cleared) raises no change
  either, so Explorer is told of the item after each, as Microsoft's
  CloudMirror sample does. The message has Explorer look at the item alone: it
  does not have a folder listed. Nextcloud sends none of these for files in a
  Cloud Files folder.
- **Deletes and renames must be acknowledged.** `NOTIFY_DELETE` and
  `NOTIFY_RENAME` arrive *before* the operation, and the platform holds it until
  the provider answers `ACK_DELETE` / `ACK_RENAME`; without that the user's
  delete or rename hangs. Both are allowed, recorded for the next run just
  before; only until the look at the start is over, some are refused (see
  above). Windows refuses an answer with `0x8007018E` when it had already
  taken the request back, for example because the program that asked ended.
  Nothing failed then, so it's only logged. For placeholders these
  notifications are the source of truth: the file watcher reports a move
  between folders as delete + create, and its own delete and rename events for
  placeholders are ignored.
- **A new folder that is moved to another one takes along what was moved into
  it.** The folder is no placeholder until it is sent, so there is no
  notification, only the watcher's delete + create, and nothing says that the
  synced files in it went along: deleting the folder on the server would delete
  them. So before the delete of a folder is recorded, each synced item that was
  in it, by the reports or by what was sent already, is looked up by its file id
  (`LocalFileVersion.FindIn`), and one that is in a new folder elsewhere is
  recorded as moved there first (`LocalChanges.MovedWithFolders`). The same goes
  for an item that Windows reports there itself next. The file id is the file
  system's own number of the item, which stays with it wherever it is moved on
  the drive. If something is there again when the watcher's delete is handled,
  no delete is recorded: the server never had the folder, only what was moved
  into it. A run looks for such items too, before it plans: the watcher tells of
  the folder a moment after it was moved, and to a plan made in between, an item
  that is at neither of its names looks like one Windows refused to rename.
- **A delete is read from the drive when the run plans it.** It is reported
  before it happens, and it may not end in a delete:
  - A move out of the drive (Recycle Bin, another drive) is announced before
    Windows downloads the file to take it along. Deleting the server copy at once
    made that download fail and the move with it. `move` in a command prompt
    does the same with a whole folder: it is announced, then its subfolders are
    listed and its files downloaded, one by one. (Explorer reads a folder first,
    and moves it then.)
  - Replacing a file (an editor saving through a temp file, or delete then
    rename into place) reports a delete of the original.

  So the run deletes the server copy only if the path is empty. If a different
  file (another NTFS file id) is there, it was replaced: its upload (or the
  rename that put it there) updates the server copy, with no delete. If the
  same file is still there, the delete waits for a later run (the next
  download that completes starts one), and once nothing at or below it was
  listed or downloaded for 30 s the operation counts as failed and the server
  copy is kept.
- **Explorer leaves an empty folder where one with subfolders was,** in a cloud
  drive (seen on Windows 11 build 26300, with both of the shell's file
  operations, and with no delete callback registered too). It deletes the files
  at every depth, then tries each folder once, the outer one first. That one still has
  its subfolders, so it is refused, is not tried again, and the user is told
  that all went well. The run finishes it (`FinishFolderDeletes`): a folder
  reported as deleted, and of what is in it only folders after that, is removed
  here if it is the same one (by its file id) and empty, before the run is
  planned, so it is one delete on the server too. Where a file in it was deleted
  after it, it still had files when it was tried: a program tried `rd` on it,
  which Windows refuses, and the folder stays, unless it is tried again later.
  The journal keeps the id for this: after a restart nothing else tells that
  the folder there is the one that was deleted.
- **Windows may refuse a rename after it was reported,** too: the file it
  would replace is open, say. The same file id tells: a renamed item that is
  still at its old name, or was reported there later, was not renamed, and
  the server copy keeps its name. The same goes for a delete: where `del` was
  refused for a read-only file, or `rd` for a folder that is not empty, and the
  item is renamed after that, it is renamed on the server too, not deleted. The
  journal keeps the ids, so this is so after a restart as well; there a rename
  whose item is at neither name still counts, as it can have been deleted
  while the service was stopped; but not where the file it was to replace is
  still in the drive, by its id. A folder deleted before a restart is not deleted
  on the server if it is anywhere in the drive: it was renamed meanwhile.
- **Moves and deletes are made on the server in the order they were made
  here** (`LocalChangePlan.Steps`), so each finds the server as this PC was at
  that moment. A program that saves by putting the old file aside, the new one
  in its place, and deleting the old one, ends in the same way there; sent as
  moves first and deletes last, that delete took the new file. A step names
  the paths the item had here then. Which item of the server that is, the
  store says when the step is made, as all before it are recorded by then.
  - Two become one (a rename of what was renamed, a delete of what was
    renamed, a delete inside a folder that is deleted) only if nothing
    between them has to do with any of their names.
  - A rename that failed and could not be undone here holds every name it went
    through until its next try, and with them all later ones that have to do
    with those. One that was undone, and a delete that failed, is over (both
    are asked for once) and holds nothing.
  - `LocalChangePlannerTests.WhateverIsDone_TheServerEndsAsTheDrive` tries it
    on thousands of random histories, with failures and runs in between: the
    server must end up as the drive, and no step may write over or delete
    what it was not meant for.
- **A folder deleted with what is inside is one delete,** whatever was
  reported inside it and in whichever order, on the server too
  (`operations/purge`), as in Nextcloud and OneDrive. It goes with all that is
  in it there: also what another device changed or added since, and what this
  client never listed. Only the folder itself is looked at first: a file that
  has its name by now stays, and so does a folder of that name with something
  in it that this client never knew the server to have.
  Deleted while offline, the folder goes as it is on the server by the time
  that answers, so with what others put in it meanwhile. Its time can't tell of
  that: on a plain server (a disk behind WebDAV or SFTP) it changes only when
  something directly in the folder is added, removed or renamed, not when a file
  in it is edited or something changes in a subfolder; this PC's own uploads
  change it too; and S3 and the like have none. Nextcloud's server has a tag for
  it that changes with all that is below. Only listing the whole folder first
  would tell, which is not done: a folder deleted is a folder deleted.
  A delete, of a folder or a file, is asked for once. If the server is there and
  still has the item, whatever the reason, that is told, and it comes back here;
  asked again later, it would take along what others put there since. Whether a
  folder is still there is looked up also when the server says it is gone: Apache
  answers 207 when it left files behind, which rclone takes for done. A file
  renamed and then deleted is deleted under its old name, the one the server has.
- **A rename that changes only the case of a name goes through a name of its
  own** (`note.txt.opencfdrive-rename`). On a server that ignores case, the
  item itself is what is found at the new name, and rclone, moving it there,
  deletes that first. If the second move fails, the store knows the name the
  server has it under, and the next try goes on from there. It is not undone
  here, as the server would keep that name. Windows finds the
  item under both names, with the same file id, so whether it was renamed its
  own name on the drive tells (`LocalFileVersion.NameAt`).
- **The server path of an item is the one its row has,** not its path here:
  Windows ignores case and a server may not, and a change can be reported
  under the case a name had before. By the path here, an edit could make a
  second file beside the one edited. What has no row yet goes into its
  folder's server path, under the name the drive has it by. For the same
  reason a delete is done with by what replaced the file only if that has
  exactly its name.
- **A file moved out of the drive and back in elsewhere is reported as a
  delete and a new file.** A file appearing elsewhere with the file id of the
  deleted one is the same file moved, and becomes one server move instead of a
  delete and an upload. A renamed item the server never had is sent under its
  new name.
- **A file moved into another sync folder is moved out of the drive.** Windows
  says "target in scope" of a rename when the target is in any sync root:
  another drive, or OneDrive's folder. Only a target in this drive is a rename;
  the rest is a delete here. Taken for a rename, the first drive went on to
  send the file from the other one, to a path outside its remote's folder.
  Windows downloads what is only online before such a move and leaves ordinary
  files in the other drive, which sends them as new. With this drive's service
  stopped, it refuses to move what is only online.
- **In-sync alone does not prove a file unchanged.** The platform clears
  in-sync on most writes, but not all: an append that starts on a page boundary
  (to a downloaded 4 KiB file, say) leaves it set. So, like other sync clients
  (Nextcloud compares size and modification time with its journal), the
  provider also compares the file's size and write time with what they were
  when it was last in sync, and only a file that is in sync and matches both
  counts as unchanged. That is the server's size and time for a placeholder
  made from a listing or updated from the server (downloading and freeing up
  space keep both), and the file's own after an upload, since servers usually
  stamp their own time; the store keeps them.
- **A rename clears in-sync; the provider sets it again.** The platform clears
  a placeholder's in-sync state on every rename. The provider reads the state
  in `NOTIFY_RENAME`, before acknowledging, and once the rename has reached the
  server it sets the new identity together with `MARK_IN_SYNC`, but a file only
  if it was unchanged (see above) and has not been written since. Without the
  mark, the renamed file would look edited and be downloaded and uploaded again.
- **A folder in sync is one the server has under its name.** There's nothing
  else of it to send: what is done in it is sent by itself, though it changes
  the folder's write time. So a folder is marked whenever its rename has reached
  the server. Nothing else in the provider reads a folder's mark, but Explorer
  shows a folder without it with the sync arrows, for good. So a folder also
  gets the mark back each time it's listed, if no change of its own is waiting
  (`MarkFolderInSync`), as Nextcloud marks whatever it finds nothing to do for.
  What is in the folder isn't looked at: Explorer shows the arrows for that by
  itself, and all of it can be in sync while the folder's own rename waits.
- **Folders renamed** locally are moved on the server (`sync/move`), and every
  row and placeholder identity below it is re-keyed so files inside still open.
  A program can list such a folder for the first time before the move reaches
  the server (Explorer's navigation pane does, the moment it's renamed). The
  folder is then listed from the path the server still has, and its placeholder
  still names. Its entries go into the folder under its new name, and the move
  re-keys them with the rest. Such a listing and the move never overlap. A
  listing waits for a move that's under way, then lists the folder where it
  went. Answered with nothing, the folder would be marked fully populated and
  stay empty.
- **Downloads and moves don't overlap either.** A file renamed here, or in a
  folder renamed here, whose move hasn't reached the server yet, is read from
  the path its placeholder names, which the server still has. The move waits
  until that read has begun. A read that comes while the move is under way
  waits for it, then reads from where the move put the file. The move updates
  the placeholders only after it lets reads go. Marking a file in sync waits
  for a download of it that is still open, while a new identity doesn't
  (`RenamedFolderContractTest`).
- **A change to a file being downloaded waits for the download.** The drive
  connects with `CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH`, without which
  downloads come with no path and couldn't be told by their file. While a
  download runs, a change to that file (or a delete of its folder) is kept
  for later. When the download ends, sent or failed, the next run is asked
  for. What a download writes is no edit either way: it leaves the file in
  sync, which is what tells an edit.
- **A change reported again while it's being sent isn't lost.** It keeps its
  place, and the run that is sending the earlier one leaves it for the next
  run. An edit saved while the previous version is uploading is sent once that
  upload ends.
- **A file renamed, deleted or saved over while it is sent is a change right
  after it,** as in Nextcloud. The upload holds the file open for reading,
  sharing reads and deletes but not writes (`RcloneRcClient.UploadSharing`):
  a program that renames the file, deletes it, or saves over it as Word does
  (the file renamed away, a new one renamed to its name; `ReplaceFile` too)
  goes through, and one that writes into it is refused until the upload ends.
  So is a rename that replaces it in one step (`MoveFileEx` with
  `MOVEFILE_REPLACE_EXISTING`: cmd's `move /y`, .NET's `File.Move` with
  overwrite): Windows does not replace a file that is open, whatever it
  shares. Writes stay out because rclone checks the
  file's size and time as it reads and stops if they change ("source file is
  being updated"), and rclone's WebDAV deletes the server's file after an
  upload that failed (below).
  - The upload goes on with the version it opened. Its size, write time and
    file id are read from the upload's own handle, and the store records that
    version under the name it was sent as, also when the file has gone from
    that name meanwhile. The next run then sends the change as any other: a
    rename is one server move, a delete one server delete, a version saved
    over it one more upload.
  - Only the version sent is marked in sync or made a placeholder.
    The same handle that does it reads the file's id, size and write time
    first (`unchangedFrom`), and leaves anything else as it is, making sure
    its change is queued. A file whose upload ended while it was renamed (in
    the drive, found by its file id) is marked in sync under its new name
    once the rename reaches the server, if it is still the version sent.
    Nothing else is marked in sync by a rename alone: a file renamed with an
    edit not yet sent keeps that edit to send, though its id, size and time
    may be the store's.
  - What arrived is compared with the version sent where that version is
    now: renamed meanwhile, it is hashed under its new name. Deleted, only its
    size is compared.
  - `copyfile` opens the file again, by its path, after the engine has. If
    the file was renamed or deleted in between, the copy fails; when the path
    no longer holds the file the engine opened, that is the rename or the
    delete, not a failed upload (`LocalFileGoneException`).
  - Not copied from Nextcloud: it stops an upload whose file is removed half
    way, and sends no file younger than 2 s. Here the upload ends with the
    version it opened, and a run starts 1 s after the last change anyway.
- **Changes and deletes are applied after the reply.** `TRANSFER_PLACEHOLDERS`
  can only add entries, so the same listing is compared against the store (which
  holds the server's last known size and time, also after uploads). The next
  run, after its local changes, deletes locally the files deleted on the server, and
  changed files get `CfUpdatePlaceholder(MARK_IN_SYNC | DEHYDRATE)` with the
  new size and time. A local edit is first kept as a conflict copy (see
  [Detecting conflicts](#detecting-conflicts)), so this leaves out
  `VERIFY_IN_SYNC`, which would make the platform refuse a file edited
  locally. Instead the update refuses a file whose size or write time changed
  since the client looked at it (see
  [Putting the server's version in place](#putting-the-servers-version-in-place)).
  A plain local file is
  converted to a placeholder first. Only a file whose own upload or rename is
  still on its way is left for the next listing, because this listing may
  predate it. What a listing does not have is left too if this PC sent, made
  or renamed it less than 30 s before: not every server lists a file from the
  moment it has it, and the look once the uploads to an open folder are over
  comes right after them. The folder is listed again an interval later, and
  what was really deleted goes then.
  Deletes that come from the server are not sent back to it.
- **Placeholder updates need the Win32 handle.** `CfOpenFileWithOplock` returns a
  protected handle that `CfUpdatePlaceholder` and friends reject with `E_HANDLE`.
  `CloudPlaceholderService.WithWin32Handle` references it and passes
  `CfGetWin32HandleFromProtectedHandle` instead.
- **No Cloud Files handle asks for write access.** Placeholder updates don't
  need it, and Windows refuses it for a read-only file (git writes its objects
  so, and anyone can mark a file so). With it, a downloaded read-only file
  could neither take the server's version nor be freed up. Nextcloud opens
  its Cloud Files handles without it too (`CF_OPEN_FILE_FLAG_NONE`). The
  read-only attribute is the user's: it's kept, and a read-only file syncs
  like any other. That goes for deletes too: Windows refuses to delete what is
  read-only, so for what the server deleted the mark is cleared first, and put
  back if the delete fails (`LocalDelete`). A file with an edit that was not
  sent is never deleted, read-only or not.
- **Metadata-only updates use a handle without data access.** A Cloud Files
  handle (`CfOpenFileWithOplock`) to a placeholder that is not fully on disk,
  exclusive or not, with write access or not, makes the platform download all
  of it first. So a new identity, `MARK_IN_SYNC`, and a server change to a file
  that is not fully local go through a handle with only `WRITE_DAC` and
  `FILE_READ_ATTRIBUTES` (`WithMetadataHandle`; the second reads the file's
  id, size and time), and nothing is downloaded. Windows leaves both out of
  the sharing check.
- **A file is made a placeholder through a handle without data access.**
  Windows leaves such a handle out of the sharing check, so it keeps no
  program out; Nextcloud converts a file the same way. The Cloud Files handle
  it went through had write access then: it shares everything, but still
  refused, at once and without waiting, a program that opens the file without
  sharing writing (cmd's `echo >`, .NET's `File` methods), so an edit saved
  right after a file's first upload failed as "in use"
  (`ConvertToPlaceholder_KeepsNoProgramOut`). A folder is converted through
  the Cloud Files handle, as in Nextcloud.
- **A file not fully on disk is held too before a server change replaces it.**
  It holds nothing local: a program's write to it makes Windows download all
  of it first (see "A read returns once the whole file is downloaded" below).
  But a program that has it open
  can have a write waiting for that download, which could land between the
  check and the replace. The
  `WRITE_DAC`-only handle keeps no one out, so the file is first held by a plain
  handle that shares nothing and has `DELETE` access (`WithSoleHandle`), which
  is what makes Windows check sharing at all. It is refused while another
  program has the file open, as for a file fully on disk, and the next sync
  tries again. While it is held, another program's open is refused rather
  than made to wait (only the Cloud Files handle makes it wait). Nextcloud's
  handle for these updates has no access at all, so it keeps no one out.
- **Downloads are streamed in 4 MB chunks.** A `FETCH_DATA` range is handed
  over in several `TRANSFER_DATA` calls (each on a 4 KB boundary), so memory
  use stays at one chunk whatever the file size. A failed download is reported
  for the bytes that did not arrive. A zero-length failure is rejected, and the
  reading program would then wait for the platform's 60 s timeout.
- **Progress is reported as bytes arrive** (`CfReportProviderProgress2`, every
  256 KB or 250 ms, none after the last transfer, which Windows refuses). As
  Nextcloud reports it, the numbers are of the whole file: total is its size,
  completed is how far into it the download is. A program that reads a big
  file a piece at a time otherwise showed "0 of a small range" for each piece.
  The report is aimed at the requesting program's session, or this process's
  when the program runs in session 0 (Windows Installer reading a package).
  The callback log line names that session. Reporting also resets the
  callback's 60 s timeout.
- **A read returns once the whole file is downloaded** (hydration policy
  `FULL`, as Nextcloud and OneDrive register). With `PARTIAL`, which Microsoft
  documents as not supported and which Windows runs as `PROGRESSIVE`, a read
  was let through as soon as its bytes arrived and Windows finished the
  download a moment later. A program's write in between could lose the
  downloaded bytes: the file read back as zeros, then what was written. An
  on-access scanner (Defender's) that downloads a file when a program opens it
  hid this on a PC; CI runners have it off. Pinned by
  `UpdatePlaceholderContractTest.ARead_ReturnsOnlyOnceTheWholeFileIsHere`.
  The same goes for writes: a program's write to a file that is not fully on
  disk makes Windows download all of it first, so such a file holds nothing
  local (`AWrite_ToAFileNotFullyOnDisk_DownloadsAllOfItFirst`). With
  `PARTIAL` the write went in with nothing downloaded.
- **After an upload, one lookup.** The store keeps the server's own size and
  time, which most remotes stamp themselves, so the client reads them back with
  `operations/stat` on that one file, not a listing of its folder. Only a
  folder a window shows is listed as well, once its last upload is over (see
  `ShownFolders` above).
- **One remote listing per directory per second.** Enumerations by the provider
  process itself never raise the callback.
- **On-demand population is enabled on the root and every new directory**
  until it is first listed. The root is registered without
  `CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT`, and directory
  placeholders are created without
  `CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION`. A folder made here
  is converted to a placeholder fully populated: all it holds is local.
- **Directories are placeholders too.** Folders are handed out as *directory*
  placeholders (`FILE_ATTRIBUTE_DIRECTORY`, size 0). Plain
  `Directory.CreateDirectory` folders are invisible to cfapi.
- **One directory per answer.** `RelativeFileName` is a single name: the API
  rejects names containing path separators, so each `TRANSFER_PLACEHOLDERS`
  answer holds the entries of the one directory that was opened.
- **One placeholder per call.** `CfCreatePlaceholders` and each
  `TRANSFER_PLACEHOLDERS` call get one entry, the last call of an answer
  carrying its flags. Given several, Windows reports every one created, yet
  writes some unreadable ("The cloud file metadata is corrupt and unreadable",
  363): once one has a long identity (133 bytes or more for a file, 148 for a
  folder; the identity is the remote path), every later one with a shorter
  identity. Seen on Windows 11 26300, and reported on Windows 10 19044
  ([Microsoft Q&A](https://learn.microsoft.com/en-us/answers/questions/6057324/cfapi-cfcreateplaceholders-returns-s-ok-but-create)).
  Nextcloud also makes one per call. It costs little: on a test PC, for
  10,000 items, a folder listing for Windows took about 1.5 s (Windows waits
  60 s), and `CfCreatePlaceholders` took 9.6 s one per call against 5.5 s in
  slices of 64.
  - Temporary: the items earlier versions left unreadable are removed at
    each start (`UnreadableItemsCleanup`), before the file watcher starts.
    It looks up each database row's path, so nothing is listed; the
    lookups run in parallel (10,000 rows: 0.2 s, 50,000: 5 s, against
    2 s and 17 s one at a time, on 12 cores). An
    unreadable item can be neither opened, renamed nor deleted the usual
    way; opened for delete with delete-on-close, it goes (undocumented, so
    best effort: what is left is a problem). One whose data is on this PC
    is left. The folder's next listing makes it again, readable. Remove it
    once users have moved past those versions.
- **Registered with Explorer, not only the driver.** `SyncRootRegistrar`
  registers through `StorageProviderSyncRootManager.Register`. That does the
  Cloud Files driver registration (what `CfRegisterSyncRoot` does) and also
  adds the root to Explorer: a navigation pane entry with a name and icon, plus
  the "Always keep on this device" / "Free up space" menu (`AllowPinning`).
  - The id is `OpenCfDrive!<user SID>!<hash of the folder path>`, so every sync
    root, including the E2E's temp root, has its own entry and none can replace
    another.
  - Registering an existing id updates it in place, which is how upgrades
    re-apply policies. Roots registered by earlier versions through
    `CfRegisterSyncRoot` alone are upgraded the same way.
  - The name is the user's `DriveName`, else `OpenCfDrive` (or
    `OpenCfDrive - <folder name>`). The service registers at every start, so
    a new name takes effect when the app restarts it: the navigation pane
    entry keeps its CLSID and takes the new name. The running Explorer keeps
    showing the old name, in every window, until told: after registering, the
    service sends `SHCNE_UPDATEITEM` for `::{NamespaceCLSID}`
    (`ShellNotify.NavigationEntryChanged`). Windows refuses a name that
    starts with `@` (it reads it as a resource reference, `E_FAIL`), so such a
    name is never used.
  - A failed registration is tried twice more (it failed once on a fresh
    machine, and does now and then where several drives are registered at once).
    If Windows refuses all three, the drive fails: nothing is watched, sent or
    changed, its state is "Problem" and a notification gives Windows' reason.
    There is no second way to register that would leave a drive without its
    Explorer entry. A refused call can take the online-only files of a drive
    that was registered off the disk (they come back from the server when it is
    next registered).
  - Unregistering goes by that id: `GetSyncRootInformationForFolder` throws and
    `GetCurrentSyncRoots` does not list these roots. Registration state is read
    from `HKLM\...\Explorer\SyncRootManager\<id>`.
  - The shell's `Unregister` now and then returns, or throws "Element not
    found", while the entry stays: about one in fifty times with several roots
    registered and removed side by side. So the registrar checks the entry is
    gone and asks again, up to three times, and fails if it stays.
  - Only our own folders are unregistered (`IsRegistered`): those whose sync
    root Windows says is OpenCfDrive's (`CF_SYNC_ROOT_INFO_PROVIDER`; it says so
    whatever the drive's name is), or that are none and have our Explorer entry
    left. The settings can be edited by hand and name OneDrive's folder, and
    what goes from there, OneDrive deletes on its server.
  - Unregistering must leave an ordinary folder. Neither `CfUnregisterSyncRoot`
    nor the shell's `Unregister` reliably removes placeholders that only exist
    on the server, and orphaned ones can no longer be opened or even deleted
    ("The cloud file provider exited unexpectedly"). So the registrar
    re-registers the folder for a moment, connects a throwaway provider that
    only acknowledges deletes (not the sync engine, so nothing reaches a
    server), deletes those online-only placeholders, and unregisters again. It
    does not go beyond a link: that may lead to another drive, whose service
    would delete those files on its server.
    Running `--unregister` on a folder left behind by an earlier version cleans
    it the same way.
  - Never unregister to "reset" policies: unregistering permanently deletes
    every dehydrated placeholder in the tree.
- **"Free up space" / "Always keep on this device" are the provider's job.**
  Explorer and Storage Sense only set the unpinned / pinned attribute (the same
  as `attrib +U` / `attrib +P`). The engine's watcher includes attribute changes
  and frees the file (`CfUpdatePlaceholder` with `DEHYDRATE` and the file's
  size) or downloads it (`CfHydratePlaceholder`).
  - "Free up space" goes by the mark of each file itself, and no mark is ever
    taken off by the engine: that is Windows' part, and it does so when it
    downloads the file. Nextcloud's client does the same (`statTypeVirtualFile`
    in its `vfs_cfapi.cpp`). On a file that is on this PC the mark says that it is
    still to be freed. On an online-only one it says no more than that, and stays.
  - A file saved over without a download (truncated, or replaced by another one)
    keeps its mark, so its new version is freed once it is uploaded. An empty
    file that is on this PC keeps it too, and is freed after it is written to.
  - Each full run looks for marked files, by the attributes it looks up anyway for
    every file the store knows, and frees them. So it finds those Windows did not
    report: many marked at once (the watcher can lose some), or while the service
    was not running. It also tries again a file that could not be freed: one in
    use, or with changes that are not on the server yet. That is logged once, and
    the user is not told.
  - A folder's own mark frees nothing. Explorer marks everything in the folder
    with it, and `attrib +U` does with `/s /d`. Windows never takes it off, so if
    it counted for the files inside, each one opened later would be freed again
    and again. Windows gives it to the folders made in it, but not to files.
    In a kept folder it still says that what comes to it later is not kept.
  - "Always keep" stays on. The folders seen with it are known in memory only, so
    that a kept folder is not gone through at each change in it.
  - A file that comes to a kept folder later, from the server or moved in
    online-only, is downloaded by the next full run.

## Detecting conflicts

The rules are Nextcloud's, and OneDrive keeps both versions the same way. The
user-facing table is in the [user guide](user-guide.md#conflicts). A conflict
is a file that has local changes not yet sent to the server, while the
server's copy is no longer the one this client last saw.

The conflict copy's name is built the way Nextcloud's
`Utility::makeConflictFileName` builds it: the tag goes before the extension,
or at the end of a name without one (`.hidden`, `Makefile`). A name too long
to take the tag within Windows' 255-character limit is cut at its end to make
room (`ConflictCopies.Name`). Nextcloud doesn't do this, so its copy then
can't be made at all.

A conflict copy is a problem for the user to settle, and the app shows it as
one until then. As in Nextcloud's client
(`SyncEngine::conflictRecordMaintenance`), the name alone says what is one,
whichever device made it, and it counts until it's renamed or deleted:

- `UnsettledConflicts` keeps the copies found and drops those no longer on
  disk whenever it's asked. It's told of each rename and move here, so a copy
  that keeps its conflict name is followed, alone or with its folder, also
  while the server hasn't got the rename yet.
- It's told of each copy as it's made. At the start and after each sync run,
  those among the tracked items are added (`GetConflictCopies`, which an index
  of only those rows serves). That finds the ones from before a restart, and
  the ones another device made.
- A copy found on disk but not sent yet, after a restart offline, comes from
  the look at the whole drive.
- A new conflict is logged like any problem. It is counted and listed until it
  is settled, and there is no notification: both versions are kept.
- When the copy can't be made (another program keeps the file to itself), the
  file is marked as not synced instead, until it can be.

The client notices a conflict in two places:

- **When a folder is listed**, by the background sync or the first time it's
  opened. The listing is compared with what the client last saw for each file
  (see [What tells a change](#what-tells-a-change)).
- **Just before it changes the server**, for every kind of change (below).
  This covers an edit saved while the server copy changed and no listing
  happened in between, and a rename onto a name another device has just
  taken.

### Every change to the server

An upload, a delete, a rename or move, and a new folder all go through one
piece of code, `ServerChanges`, by one rule. Each change names the paths it
touches (`Guard`), and for each what it may be made over (`Before`) and what
the path holds once it is made (`After`):

| Change | Path | Before | After |
|---|---|---|---|
| Upload | the file | the version last seen, nothing, or the beginning of the version sent, left by a try that broke off | the version sent |
| Delete | the file | the version last seen | nothing |
| Delete a folder | the folder | a folder, whatever is in it | nothing |
| Rename or move | the new name | nothing; for a file moved over another here, also the version last seen there | the version last seen, or a folder |
| | the old name | a file or a folder (the server refuses otherwise) | nothing |
| New folder | the folder | no file | a folder |

1. **Look.** Each path is looked up (`operations/stat`, one request each). A
   path where the server refuses the change by itself (the source of a move)
   costs no lookup first.
2. **Act** if every path holds what the change may be made over.
3. **Otherwise, nothing is changed.** If every path already holds what the
   change leaves there, the change was made already (by an earlier try whose
   answer was lost, or by another device), and that counts as done. A path
   that holds neither, or the source of a move gone, is a conflict (a change
   made only in part is not, see 5), and the caller resolves it by one rule
   for each kind:

   | Conflict | What happens |
   |---|---|
   | Upload over a version not seen here | Both are kept: this PC's becomes a conflict copy, the server's takes the name ([Putting the server's version in place](#putting-the-servers-version-in-place)). |
   | Delete of a file changed on the server | The server's version is kept and comes back. In a folder that is deleted, it goes with the folder. |
   | Delete of a folder where the server has a file by now | The file is kept and comes here. |
   | Rename onto a name taken on the server by something this client did not see there | The moved item takes a conflict name (`a (conflicted copy …).txt`), here and on the server. Nothing is overwritten. |
   | Rename whose source is gone from the server | The rename is recorded; the server's delete comes through the next listing. |
   | New folder where the server has a file | The local folder takes a conflict name and is sent under it. |

4. **After a failure, look again.** An error doesn't say whether the server
   has the change. A change lost on its way (an error that quotes no answer of
   the server's) is looked at again and sent again, twice at most. Any other
   failure is looked at once: made after all (the answer was lost), a
   conflict, or nothing changed, and then the failure stands: an upload is
   tried again later (`UploadRetries`), a delete is told and over, and so is a
   rename once it is undone here. An unreachable server isn't looked at:
   the run stops and the drive is offline.
   For an upload, "the version sent" is the file as the upload opened it, not
   whatever is at the path by then: it can be renamed, deleted or saved over
   meanwhile. It is told by its content hash, read where that version is now
   (found by its file id), where the server keeps one. Else, or if it is no
   longer here, by its size and time, where the server keeps times and no
   longer has the version last seen. So an upload whose answer was lost is
   recorded as sent, and what was done to the file meanwhile goes next, as
   after any upload. If the server can't be looked at either (the network is
   gone), the client remembers which version it was (`_inDoubt`, until the
   service stops), and the next try begins with that look.
5. **A change made in part is finished, not a conflict.** A folder move is
   file by file on a remote that can't move folders (S3, Swift, B2): one that
   stops half way leaves some files under the old name and some under the new.
   When no path holds anything but what the change may be made over or what it
   leaves there, the change was begun before: it is made again, which moves
   what is left. Only a path that holds neither is a conflict. For a moved
   folder, what it leaves is "a folder of what is moved": a folder at the new
   name with no file other than the files moved (by name, size and hash or
   time), so a folder that another device made there with other files in it is
   a conflict, and nothing is merged into it. A folder can hold files this
   client never listed, though, which its move takes along: they count as
   moved too if nothing is left at the old name, or if this service began the
   move (it found the new name free) and they are not still at the old name
   as another version. After a failure, a change made in part stays failed.
   A folder's rename is undone here like any other then: what was moved shows
   up under the new name with the next listing, the rest stays under the old.
   One that waits (a rename that could not be undone here) is finished by its
   next try.

A move or a folder's delete has no time limit while rclone answers, as an
upload (below): a folder moved file by file can take long, and broken off by a timeout it would be left
half way.

A failed rename that could not be undone here holds back what is at or under
the names it went through for that run: an upload into a folder whose rename
failed would recreate the old folder on the server.

### Putting the server's version in place

What the local file holds goes only if it is still what the client decided
about: the server's content, or a version kept as a conflict copy. A save made
in between must not be thrown away, so the client notes the file's size and
write time when it looks at it, and the step that replaces the file checks
them again:

- The check and `CfUpdatePlaceholder` run through one handle
  from `CfOpenFileWithOplock(EXCLUSIVE)`, which shares nothing. The platform
  gives none while another program has the file open (then the file is "in
  use" and a later run tries again). While it's held, another program's open
  waits for it, so nothing can write to the file between the check and the
  update (`TheExclusiveHandle_IsNotGivenWhileTheFileIsOpen_AndKeepsOthersOut`).
  The handle that is not exclusive shares everything and is given even while
  the file is open elsewhere. The update's own USN check (`UpdateUsn`) can't
  serve: the platform refuses even the USN read just before the call, and
  Explorer states written on the file change it too.
- A file that changed meanwhile is left as it is and recorded as a local
  change again. The check before its upload then finds the server's newer
  version and keeps this one as a conflict copy too.
- When the server's version can't be put in place after the copy was made
  (the file was in use), the next try uses that copy again: a copy with the
  file's current size and write time (`ConflictCopies.KeptCopyOf`).
- A file made here and on another device under one name gets a row that names
  no version (`NoVersion`) until the server's is in place. The client may
  upload over the version a row names, so one named too early (the file is
  open in a program, or the service stops while the copy is made) would let
  the next save go over it. A listing takes no file for the server's version
  either, unless it is a placeholder that is in sync.
- When both sides hold the same content, what is recorded as in sync is the
  size and write time from before the content was compared, so a save made
  meanwhile still counts as an edit.

Known limits:

- On a remote without content hashes, a server change is recognised by size
  and modification time (a difference of 1 s or more), so a change that keeps
  both isn't seen there.
- The look and the change are two separate calls: rclone sends no conditional
  request (an `If-Match`, as Nextcloud's client does). A server change that
  lands between them, within one request, is overwritten by an upload or a
  rename, or deleted by a delete.
- An upload whose answer was lost is taken for another device's version, and
  becomes a conflict copy, on a server that keeps neither content hashes nor
  the file's time (plain WebDAV): nothing there tells whose it is. If the
  service stopped in the middle of an edit's upload, that goes for every
  server without content hashes, and for the part of a file that got to a
  server which writes files in place (`rclone serve webdav`): that part then
  takes the name, and the whole file is kept as the conflict copy.
- Between an upload and the look at what arrived, another device's version can
  land too. It's told from the one sent, unless the file was saved over here
  meanwhile: then it is taken for this client's, and the save goes over it.
- Two files swapped here (`a` to `tmp`, `b` to `a`, `tmp` to `b`) are sent as
  two moves, `a` to `b` and `b` to `a`. The first finds `b` still there, and
  `a` takes a conflict name instead of `b`; nothing is lost. Sending it
  through a temporary name on the server would keep the names.
- rclone doesn't refuse a new folder over a file of the same name on every
  remote (its WebDAV takes the server's 405 for a folder that is there), so a
  new folder is looked up first too; within that window it isn't covered.
- A file the client is still uploading, or has just renamed, is skipped by a
  listing that may predate that change. The check before the upload covers it.
- A file renamed or deleted here while it's being uploaded isn't a failed
  upload. That change was recorded too, and the next run sends it.
- A file saved over (renamed away, a new one renamed to its name) in the
  moment before rclone opens it, between rclone's look at the file and its
  open, makes rclone stop the upload, and rclone's WebDAV then deletes the
  server's file. On ownCloud and Nextcloud-type WebDAV remotes that moment
  also covers rclone's reading of the file for its checksum (`OC-Checksum`)
  before the upload. The next run uploads the saved version.

## What tells a change

The client works with any rclone remote, and remotes differ in what they can
tell about a file. So it asks once at start (`operations/fsinfo`, logged in one
line) and uses the most each one offers, the way rclone itself decides
(`RemoteCapabilities`, `FileVersions`):

- **The size first**, then **the remote's own content hash** where both sides
  have one, else **the time**. A server that writes the same content again (a
  re-upload, a copy) has not changed the file; an edit that keeps size and time
  has. The hash is the remote's own type (S3, Azure, Google Cloud Storage and
  Swift keep MD5; B2 and Box SHA-1; OneDrive QuickXorHash; Dropbox its own;
  Google Drive several, of which SHA-1 is used), read with the listing at no
  extra cost, and kept in the store with its type (`md5:…`). Remotes that keep
  none (plain WebDAV, FTP, SMB, HTTP, Mega, encrypted remotes) are told by size
  and time; so are a local disk and SFTP, where rclone would read every file to
  hash it. A file the remote keeps no hash for (on S3, one uploaded in parts by
  another tool) is told by its time.
- **Times to within the remote's precision**, at least a second. A remote that
  can't set file times (plain WebDAV) lists its own upload times, so a local
  and a server time never say "the same file" there.
- **Listings ask for no MIME types**, and on a remote where each file's time
  costs a request of its own (S3: one HEAD per file, one after another,
  measured), **folders are listed without times**, the first time too. With
  times, a folder of 10,000 files would take minutes to open at 50 ms a
  request, and Windows gives up after 60 s. Unchanged files are told by their
  hash, and only changed files, or ones without a hash, are looked up. Anything
  else listed shows the time of the listing, the best that can be shown without
  asking (`ListingTimes`). That time is kept as the placeholder's own, so an edit
  here is still told, and never as the server's. A sync run of unchanged
  folders is then one request per folder.
- **A local file is hashed only in a conflict**, with rclone
  (`operations/hashsumfile`, which makes any type, a remote's own included),
  and only when it's fully on disk. Local edits are told by size and time, as
  in Nextcloud.

rclone has no folder ETags or change feed through its API, so every listed
folder is still listed each run. IDs that would show a server-side rename as a
move exist on only some remotes, so they aren't used either.

## Expected behaviour, not bugs

- Files that already existed locally before the root was registered (for
  example, downloaded files left behind by a previous uninstall) stay normal
  local files. cfapi placeholders can't be created over an existing file, and
  CloudMirror behaves the same way. Edits to them are still uploaded by the
  watcher.
- Files added, changed or deleted on the remote show up in folders already
  opened within 30 s (the next background sync run), as with Nextcloud - but
  only while the folder keeps changing or is used here. One that has been quiet
  is listed less and
  less often, so a change there can take up to 30 min to show (the price of a
  server that cannot say cheaply that nothing changed), and longer on a drive
  with more than some 600 opened folders (below).
  In a folder that is open in Explorer they show within 30 s whatever it
  holds, as it is opened or refreshed with F5, and once the uploads to it are
  over.
  Another program that reads a folder (a file dialog, a script) gets what is on
  this PC, and has the folder looked at: what changed is there a moment later,
  but such a program shows it only when it reads the folder again. Folders never
  opened are listed when they are, and are empty while the server can't be
  reached.
- The background sync lists every folder that was ever opened, one at a time,
  every 30 s at most, and less and less often while its listing does not
  change. Those that hold something local (a downloaded, kept or edited file, a
  pinned folder, or the root) are all listed when they are due; of those holding
  only online-only placeholders ten a run at most, so on remotes that count
  requests (cloud APIs with quotas) any number of them means 20 listings a
  minute at most, and with more than some 600 one waits longer than 30 min for
  its turn. Which folders hold something local is worked out once per run, in
  one pass over the store with one attribute lookup per file (no handle
  opened).
- Offline, a file that was never downloaded can't be opened; only downloaded
  files (and ones kept with "Always keep on this device") are readable. Edits,
  new folders, deletes and renames made offline are sent once the server
  answers again.
- A conflict leaves a conflict copy next to the file ("name (conflicted copy
  date time).ext"), on the server too. A file open in another program is
  updated on a later run, which uses the copy already kept of that version
  (same size and write time) instead of making another.
- On S3 and other bucket stores, an empty folder exists only here until a file
  is put in it, because those stores have no folders of their own.
- A program that opens a file in the few milliseconds while the client works
  on it (makes it a placeholder, frees up its space) can get "being used by
  another process". Opening it again works. While a server change is put in
  place, an open waits for those milliseconds instead.
- **Only a remote's root is opened as an fs.** rclone opens a path given as
  the root of an fs by asking for it as a file first (WebDAV: a PROPFIND
  without a trailing slash). A server behind a TLS proxy can answer that with
  a redirect to `http://`, and rclone refuses it ("would send credentials in
  cleartext"). On such a server nothing at that path worked: a drive whose
  remote has a path (`remote:folder`) at all, and every folder rename
  elsewhere. So every request sends the remote's root (`remote:`) as the fs
  and the path on its own: listings, lookups, uploads, deletes and moves, and
  downloads (`/[remote:]/folder/file`). Where a folder must be the root (a
  folder move, `sync/move`; a remote's free space, `operations/about`), it is
  named with a trailing slash (`RcloneRcClient.AsFolderRoot`), which tells
  rclone it is a folder. A local path is left as it is.
- **A file is uploaded with rclone's copy of one file** (`operations/copyfile`),
  which reads the file itself. Sent as a stream (`operations/uploadfile`,
  rclone's `rcat`) rclone does not know its size: on a server that cannot take
  a stream (plain WebDAV, Nextcloud) it first makes a temporary copy of the
  whole file, and the file gets the time of its upload. `copyfile` does none of
  that, and rclone's own progress (`core/stats`) says what was really sent.
  - The file is sent whatever its size and time, without asking for the
    server's again (the engine has just compared them). Where the remote can
    rename (SFTP, FTP, SMB, a local disk), rclone sends it under a temporary
    name (`report.docx.1a2b3c4d.partial`) and renames it at the end, as rclone
    mount does, so an upload broken off leaves the server's file whole; sent
    in place, it left the file cut short. A server that refuses that rename
    (Windows' FTP server over a file that is there, unless it is set to allow
    it) would never get an edit, so files are sent in place from then on. While
    it is sent, a listing shows the temporary name as a file like any other, as
    it does to any rclone client; it goes with the next listing after the
    rename. rclone deletes the temporary file of an upload that fails or is
    stopped, so the service, when it stops, asks its rclone to quit
    (`core/quit`) and kills it only if it has not after 5 s. After a crash, a
    power cut or a lost connection the file stays, until the same version is
    sent again. Until it is sent it is held open for reading: a program can
    rename it, delete it or save over it meanwhile, but not write into it (see
    "A file renamed, deleted or saved over while it is sent" above).
  - The folder is given as a local remote with names as they are on disk
    (`encoding=Raw`). rclone's own encoding for Windows takes a full-width `？`
    or `：` for the `?` and `:` that Windows does not allow, and does not find
    the file.
  - What arrived is compared with what was sent: the size, and the hash where
    the server keeps one. The engine does that, not rclone (`IgnoreSize`,
    `IgnoreChecksum`), whose own check deletes the file from the server if it
    differs, even if another PC has put its version there since the upload. If
    it differs the upload has failed and is sent again later (below); nothing
    is deleted. What is there is written over only where it surely is from
    that upload: it has the file's own time where the server keeps times, or
    else is the beginning of the file (its first and last megabyte are
    compared), or the file is a conflict copy. Then the server's version goes
    into the store as the one known, so the retry is no conflict, not after a
    restart either. Anything else may be another PC's, and is a conflict as
    any other: it keeps the name, and this PC's is kept and sent as a conflict
    copy. So on a server that changes the files it takes and keeps no times,
    each edit becomes a conflict copy. A size or hash the server does not say
    is not compared, nor anything if it cannot be asked just then.
  - An upload has no time limit. The rclone that the service starts has none
    for its answers either (`--rc-server-write-timeout 0s`; its default is an
    hour, and one you run yourself keeps that). But rclone must be there:
    during an upload it is asked once a minute (`rc/noop`), and after five
    answers missed in a row the upload is given up and the drive is offline.
    The connection is kept alive, so one whose other end is gone fails.
  - rclone tries once (`LowLevelRetries` 1). What was lost on its way (an error
    that quotes no answer of the server's) is sent again at once, twice at
    most, by the engine: from the start, so the check of the server's version
    comes first each time. rclone's own tries would go over whatever another
    PC has put there meanwhile.
  - A WebDAV server is asked for a move once, too. rclone asks again by itself
    when the answer is lost, and a server written in Go (rclone's own,
    Caddy's) clears the new name for that before it finds the old one gone:
    the file or folder was lost there, and then here. How often rclone asks
    belongs to an opened remote, so moves go through the remote opened a
    second time (`remote,description=once,override.low_level_retries=1:`), or
    the one it wraps (crypt, alias). rclone knows `override.` since 1.71; an
    older one goes on asking again.
  - What fails for any reason but an unreachable server is sent again
    (`UploadRetries`), as Nextcloud does it: after 25 s, then five times as
    long each time, up to a day; 403 an hour at most, 413 and 415 a day. A
    change of the file, or "sync now", sends it at once. It goes with a run as
    any other change, so the check of the server's version comes first. The
    user is notified once the next try is a day away, or once a file last
    changed here a day ago has failed three times in a row; once for each
    reason. The file's own date is what tells that it has waited for a day:
    nothing is remembered for it, a PC that is off every night never gets to
    the long waits, and 403 has none. What is deleted here, or needs no
    upload after all, is no longer listed. A file renamed meanwhile is sent
    under its new name; one in a folder renamed meanwhile is sent once the
    whole drive is next read, within the hour. A file another program holds
    open is asked of the disk at each run, and sent once it opens. In memory
    only: the service looks for everything not sent when it starts.
  - A rename or a delete that fails while the server is there is told, and not
    tried again. The server keeps its item, and so does this PC: a deleted one
    comes back with the next listing, and a renamed one gets its old name back
    here at once. That can't be done when another item has that name by now,
    when a program has it open, or when what was done since would hit it there
    (`LocalChanges.AreInTheWayOfUndoing`): a file moved out of a folder that was
    deleted next would be deleted with it. Then a file that is all on this PC is
    sent under its new name as a file of its own. A folder, or a file not
    downloaded, which this PC may not have all of, waits instead: its rename is
    sent again after the same waits as an upload. Until it goes, what is at or
    under its names waits too (an upload into the folder would make the old one
    again on the server), and so does a rename or delete of what is above a path
    held.
  - rclone's WebDAV deletes the file on the server after an upload that failed,
    the version that was there before it included (rclone/rclone#3274). A
    test expects it, and fails with an rclone that does it no more.
  - An rclone that does not read this PC's files (it runs on another PC or in a
    container) is sent the bytes with `operations/uploadfile`. It is asked,
    until it says, for a file just made in the temp folder: the address does
    not tell, since a remote control elsewhere can be reached over `127.0.0.1`
    too.
- On a plain WebDAV server each file is uploaded in one request (rclone
  uploads in chunks only to Nextcloud and ownCloud), so a proxy's request
  limit caps the file size: Cloudflare's free plan refuses more than 100 MB
  with 413. The upload fails and the user is told.
- Every failed step (an upload, rename, delete, download, listing, or a server
  change that could not be put in place) is raised as
  `CloudSyncEngine.ProblemReported`, which the service logs as a warning.
- **A notification is only for what nothing gets over by itself.** Those are
  raised as `CloudSyncEngine.GivenUp` too: an upload the server will not take
  (413 and 415 at once), or that still fails a day after the file was changed, a
  rename or delete the server refused, what was renamed while the service was
  not running and could not be renamed on the server, a file that is not kept
  any more, and a watcher that stopped. The
  service counts them in its status (`ProblemsReported`, `RecentProblems`), and
  the app shows a Windows notification for each new one (`ProblemNotifier`):
  several at once in one, the same problem again after 30 minutes. It also
  notifies of a drive that
  does not sync until the user does something (`DriveSnapshot.NeedsTheUser`): a
  problem in its settings, no rclone, one that could not be started three times
  in a row (`RcloneDaemonState.NotStarting`), or a service that could not start
  the drive or keeps crashing.
- What is tried again shows on the icon and in the app's list instead, until it
  is over. A file that could not be sent is marked (`ItemStates`). What could
  not be brought here has no file to mark, so `OpenProblems` keeps it, in
  memory only and without a look at the disk when it is read, as there can be
  thousands: a folder that could not be listed is over with its next listing,
  a server change that could not be put in place with the next look at its
  folder that does not find it again, a failed run with the next full one.

## The notification area icon

A click on it opens a window of the drive's files (`TrayFlyout`), as
OneDrive's and Nextcloud's do; a right click its menu (`TrayMenu`).

The engine keeps each upload and download as it goes (`TransferLog`): those on
their way and the last 50 that ended, which it also keeps in the state database
(`Transfers`) for the next run. A file that only waits (offline, or the service
stopped) is not a line; its upload is one when it is sent. A line that cannot
be kept never fails the upload it is about.

- How far a download is, the engine knows itself (what it reports to Windows).
- How far an upload is, rclone says (`core/stats`): each `operations/copyfile`
  has a group of its own, which names it there. An upload sent as a stream has
  no number: rclone counts what it was given, not what it sent.

The app asks for the list with the pipe's `transfers` request, and only then
does the service ask rclone; once a second while that window or the Status page,
which has the same list (`TransferListBox`), is open, which asks the server
nothing. rclone has no request that waits for progress.

The icon shows the drive's state the way OneDrive's and Nextcloud's do: the
plain icon when everything is synced, otherwise a badge in its corner
(`TrayIcons`, drawn at the size Windows asks for). `DriveIndicators.Of`
decides which one:

| State | When | Badge |
|---|---|---|
| Up to date | connected, nothing being sent or downloaded | none |
| Syncing | starting (until the changes made while the service was stopped are found), sending local changes, or downloading | blue arrow |
| Warning | something could not be sent or brought here and is not over, or conflicts are not settled | amber "!" |
| Problem | a settings, rclone or service problem: nothing syncs | red cross |
| Offline | the server can't be reached | grey icon, line through |
| Paused | the service isn't running | grey icon, pause sign |
| Not set up | no remote chosen | grey icon |

The engine counts what it is doing (`CloudSyncEngine.Activity`, a
`SyncActivity`):

- the steps of the current plan of local changes not yet done;
- the downloads under way (`SyncRootConnection.ActiveDownloads`);
- the changes the last plan kept while offline;
- the files marked as not synced, which `ItemStates` keeps with Explorer's
  state. A file stops counting once it syncs, changes again, or is gone;
- what could not be brought here from the server (`NotReceived`): the kept files
  whose download failed, and what `OpenProblems` keeps. It has a number of its
  own, as nothing made on this PC is unsent for it, which is what the app warns
  of before a drive is removed;
- the conflicts not settled yet (see
  [Detecting conflicts](#detecting-conflicts));
- how far a "sync now" is (`Checked`): the folders it has looked at, of all
  opened here. Folders and not time, as nobody knows before how long each
  takes. The app shows it only for one the user asked it for
  (`IDrive.Progress`, which the start's percentage shares with it), and draws
  both with `DriveBar`.

It raises `ActivityChanged` at each change.

A change lasting a second would be missed by the app's 15 s status refresh, so
the app doesn't wait for one:

- It opens a `watch` request on the pipe while the service runs. The service
  answers with a `ServicePulse` at once and another at each change: its state,
  this activity and its problem count.
- Pulses are numbered, and so are full statuses (`Revision`). The app keeps
  whichever of the two is newer (`ServiceStatus.With`).
- A pulse with a new state, a new problem to notify of, or another number of
  files not synced or of conflicts makes the app read the full status.
- When the service ends, the watch ends with it. The app then looks at once,
  and watches the next service.

## Why .NET and Explorer sometimes disagree on placeholder state

Windows has a per-process filter (`RtlSetProcessPlaceholderCompatibilityMode`)
that hides placeholder bits (`ReparsePoint`, `Offline`, `Sparse`) from
applications that aren't in the Windows system directories. The three values
are `PHCM_APPLICATION_DEFAULT` (0), `PHCM_DISGUISE_PLACEHOLDER` (1), and
`PHCM_EXPOSE_PLACEHOLDERS` (2). A .NET process outside `C:\Windows` often gets
disguised attributes (`0x20` Archive), while PowerShell 5.1
(`C:\Windows\System32`) or `fsutil` see the real `0x420` (Archive +
ReparsePoint) with tag `0x9000601A`.

This does *not* mean the placeholder is broken. `QueryState` uses the native
`GetFileAttributesExW` and `GetFileInformationByHandleEx` APIs (the same path
the service uses), and Explorer reads the identity independently through
`cfapi.dll`.

Overlay icons, such as OneDrive's `FileSyncShell64.dll` and Google's
`drivefsext.dll`, come from a separate mechanism (`ShellIconOverlayIdentifiers`)
and work whatever the attribute mask. OpenCfDrive has no overlay DLL
registered, so Explorer shows its files with default icons and no cloud badge.
Their state shows in Explorer's Status column.
