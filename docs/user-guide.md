# User guide

This guide covers setting up OpenCfDrive, using it every day, and what it does
when something goes wrong. The [README](../README.md) has the short version.

- [Requirements](#requirements)
- [Installing](#installing)
- [Connecting your remote](#connecting-your-remote)
- [The app](#the-app)
- [Settings](#settings)
- [Several drives](#several-drives)
- [How syncing works](#how-syncing-works)
- [Offline](#offline)
- [Conflicts](#conflicts)
- [Updates](#updates)
- [Uninstalling](#uninstalling)
- [Where things are kept](#where-things-are-kept)
- [Good to know](#good-to-know)

## Requirements

- 64-bit Windows 10 version 2004 (build 19041) or later, or Windows 11.
- [rclone](https://rclone.org), plus a remote configured in it. OpenCfDrive
  runs rclone but doesn't include it. You can install rclone yourself, or have
  OpenCfDrive download it for you.
- A normal folder on this PC for the drive. A folder inside OneDrive, or inside
  any other synced folder, isn't supported.

## Installing

Each [release](https://github.com/dkgs2000/OpenCfDrive/releases/latest) comes
with two installers, for each kind of processor: `x64` for most PCs (Intel and
AMD), and `arm64` for PCs with an ARM processor (Windows on ARM). **Settings →
System → About** shows which you have, under **System type**.

- `OpenCfDrive-<version>-x64-setup.exe` (or `-arm64-setup.exe`), the
  recommended one, which updates itself later.
- `OpenCfDrive-<version>-x64.msi` (or `-arm64.msi`), a plain Windows Installer
  package. The `.exe` installs this same MSI.

Both install for your user only, into `%LOCALAPPDATA%\Programs\OpenCfDrive`.
They need no administrator rights, add an **OpenCfDrive** entry to the Start
Menu, and include .NET.

To update by hand, run a newer installer over the one you have. You don't need
to close OpenCfDrive first. The installer closes it, and afterwards starts it
again, so the drive goes on syncing.

The installers aren't code-signed yet, so Windows SmartScreen may warn before
running them. Choose **More info → Run anyway**.

## Connecting your remote

### 1. Get rclone

OpenCfDrive looks for rclone in this order and uses the first one it finds:

1. the `rclone.exe` chosen on the General page;
2. the one on `PATH`, for example after `winget install Rclone.Rclone`;
3. a copy it downloaded from rclone.org when you pressed **Download rclone
   from rclone.org** on the General page. The download is checked against the
   release's published SHA-256 checksums and saved in
   `%LOCALAPPDATA%\OpenCfDrive\rclone`.

### 2. Create a remote

Set up the remote with rclone's own wizard. It asks for the server's details
and, for services like Google Drive or OneDrive, opens the browser so you can
sign in. rclone's documentation has a page for each provider.

```powershell
rclone config
```

If you're using the copy OpenCfDrive downloaded, run that one instead:

```powershell
& "$env:LOCALAPPDATA\OpenCfDrive\rclone\rclone.exe" config
```

### 3. Choose it in OpenCfDrive

OpenCfDrive opens after it's installed. On the **Settings** page, choose the
remote from the list, which comes from rclone's config. A path inside the
remote works too, as in `myremote:backup`. If you added a remote after opening
the app, press **Refresh list**.

Press **Save**. The sync service starts rclone, then the drive. The drive
appears in Explorer's navigation pane, at `%USERPROFILE%\OpenCfDrive` unless you
chose another folder.

For a second remote, or another folder of this one, add another drive: see
[Several drives](#several-drives).

### Using an rclone you run yourself

By default OpenCfDrive runs rclone itself. To use an `rclone rcd` you run
yourself, choose **I run rclone rcd myself**, and enter its address and the
login you start it with. Start it with `--rc-serve` and a login. rclone reads
the login from `RCLONE_RC_USER` and `RCLONE_RC_PASS` too, which keeps the
password out of the process list:

```powershell
$env:RCLONE_RC_USER = "opencfdrive"
$env:RCLONE_RC_PASS = "<a password of your own>"
rclone rcd --rc-serve --rc-addr 127.0.0.1:5572
```

Don't start it with `--rc-no-auth`. It lets any program on your PC use every
remote in your rclone config, and read the config's secrets. OpenCfDrive saves
the password encrypted for your Windows user.

## The app

The app lives in the notification area, behind the arrow next to the clock.
Drag its icon onto the taskbar to keep it in view.

The icon shows how the drive is doing, as OneDrive's does. Point at it to see
the state and what it's doing, for example "Sending 3 changes and downloading
1 file."

| Icon | Means |
|---|---|
| The plain icon | Up to date: connected, with nothing to send or download. |
| A blue arrow | Syncing: starting, sending your changes, or downloading. While it starts, the app shows how far it is: it looks for what you changed while it was stopped. Folders already show what is on this PC; one you never opened may show an error until then, and fills in by itself. You can open, edit and save files meanwhile, but some things may fail with "The cloud file provider is not running": renaming, moving or deleting a folder, moving a file into a new folder, and renaming, moving, deleting or (in some programs) saving a file that you renamed or moved shortly before the start, or whose folder you did. Try again once it has started. |
| An amber "!" | Something couldn't be synced, in either direction, or is in [conflict](#conflicts). The app lists each, with what went wrong or what to do, until it's over. Explorer marks files that couldn't be sent **Couldn't sync**, and conflict copies **Conflict copy**. |
| A red cross | Nothing syncs: a problem with the settings, rclone or the sync service. |
| Grey, with a line through | Offline: the server can't be reached. Your changes wait for it. |
| Grey, with a pause sign | The sync service isn't running. |
| Grey | Not set up yet: choose your remote in Settings. |

- **Click the icon** to see the drive's files: first the problems, if there
  are any (files that couldn't be synced, and conflicts), then those being
  uploaded or downloaded now, with how far they are, and the last 50, newest
  first, with the reason for one that failed and when it's tried again: after
  about 25 seconds, then 2 minutes, 10 minutes, 1 hour, 5 hours and a day. One
  the server finds too large is tried again after a day. Changing the file, or
  **Sync now**, tries it right away. Click a file to show it in Explorer. The
  buttons below open the drive folder, check the server (**Sync now**) and open
  the app (**Status**); the gear opens its settings. Click anywhere else, or
  press Esc, to close it.
- **The icon's menu** (right-click) says how the drive is doing, leads to the
  files not synced and the conflicts while there are any, opens the drive
  folder, checks the server at once (**Sync now**, described under Status
  below), starts, stops or restarts syncing, and shows the log.
- **Closing the window** only hides it. **Exit** in the icon's menu closes the
  app, and syncing carries on in the background.
- The installed app **starts when you sign in** to Windows. You can turn that
  off on the General page.
- **If the sync service crashes,** the app starts it again at once. After
  three such restarts within an hour it leaves the service stopped and tells
  you; start it again from the menu. A service you stop, or that
  the installer stops, stays stopped. The app's error log (see
  [Where things are kept](#where-things-are-kept)) notes each crash with
  Windows' code for it. While the app is closed, nothing restarts the service.
- **A notification comes only for what won't get over by itself:**
  - an upload the server won't take (for example "413 Payload Too Large" from a
    server that refuses big uploads), or one that still fails a day after you
    changed the file. You're told once, and again only if it fails for another
    reason or after a restart;
  - a rename, move or delete the server refused;
  - a drive that doesn't sync until you do something, such as one with a
    problem in its settings, or whose rclone is gone.

  Several at once come as one. Click it to open the app. Everything else shows
  on the icon only, for as long as it lasts: the drive being offline, files that
  are tried again, folders that couldn't be checked, and
  [conflicts](#conflicts).

The window's pages are listed on its left. The drive's state icon, name and
remote sit at the top of the list, above **Add a drive** (see
[Several drives](#several-drives)). The window opens as big as its pages need
on the screen where you clicked the icon. You can make it smaller: text wraps
and pages scroll. The window, the icon's menu and its flyout are light or dark as
Windows' app mode is (**Settings → Personalization → Colors**, on Windows 11),
and switch as soon as you change it. To keep them always light or always dark,
choose **Theme** on the General page. Windows 10 has no dark mode for them.

**Status** shows:

- **How the drive is doing,** with the icon's picture, a sentence on what
  it's doing, and buttons to open the drive folder, to check the server at
  once (**Sync now**, described below), and to start, stop or
  restart syncing. Before a remote is chosen, a button takes you to Settings,
  and when rclone can't be found, to General; when something is wrong, another
  takes you to Troubleshooting. An update ready to install shows above it.
- **Not synced,** while there are any: the files and folders that couldn't be
  synced, what went wrong, and when each is tried again.
- **Conflicts,** while there are any: the [conflict copies](#conflicts) you
  haven't renamed or deleted yet. Click one to show it in Explorer.
- **Files,** once there are any and while the sync service runs: those being
  uploaded or downloaded now, with how far they are, and the last 50, newest
  first, as a click on the icon shows them. Click one to show it in Explorer.
- **Drive:** the folder, the remote, what kind of storage it is and where it
  points (for example `s3 (AWS), region eu-west-1` or
  `crypt over gdrive:secret`), the space used and free, if the server
  reports it, how many items the drive tracks and how much it has downloaded,
  and how many folders it asks the server about in the background (those you
  have opened on this computer), with how many of them are due in the next
  minute.
  It never shows passwords, keys or tokens.
- **Recent activity:** uploads, downloads, deletes and warnings, newest first.
  Point at a line to read all of it.

**Sync now**, on the Status page and in the icon's menu, makes the drive send
your changes and ask the server about every folder it keeps up to date, right
away instead of at their next turn. Use it when you know something changed on
the server and don't want to wait. You can press it while the sync service runs
and the drive is connected. While it works, the button says **Checking the
server**, and so does the icon when you point at it. A bar with a percentage, on
the Status page, in the list of drives and in the window at the icon, shows how
many of the folders it has checked. It can pause at a folder that takes the
server long. There's no time limit: a drive with many folders takes as long as
it takes. Your files are sent meanwhile, and a large upload can go on after it's
done. **Cancel** beside the button, or in the icon's menu and window, ends the
check after the folder it's at; uploads and downloads go on, and the folders
still get their usual checks. Pressing **Sync now** doesn't change when those
come. When it's done, what changed on the server shows in the folders and under
Recent activity. If the server can't be reached, the drive goes offline, and the
Status page says why.
Pressing **Sync now** while it's offline tries the server again at once. If the
check itself couldn't finish, a message says so.

**Settings** holds the drive's remote, folder and name. Changes take effect when
you press **Save**; **Discard changes** puts back what's saved. Below them you
can [remove the drive](#several-drives).

**Troubleshooting** shows:

- **Sync service:** whether it's running and since when, its version, and
  whether the drive is registered with Explorer and connected.
- **rclone:** who runs it, which `rclone.exe` and version, where it listens,
  whether it's running (or being restarted, and why), and whether the chosen
  remote is in rclone's config.
- **Logs and settings:** where the service's log, rclone's log and the
  settings file are, with buttons to open them.
- **Report a problem,** which opens a new issue on GitHub.

**General** holds the app's own settings, and how rclone runs. The app's own
(starting at sign-in, new versions, the theme) take effect as you choose them.
How rclone runs takes effect when you press **Save**, which restarts syncing.

**About** shows:

- **The version,** with links to the project on GitHub, its release notes and
  this guide.
- **Updates:** whether the version is up to date, and the buttons to check for
  updates and install one.
- **Credits:** rclone (and the version this PC runs), .NET, SQLite and
  C#/WinRT, with their licenses and the full third-party notices.
- **The license:** OpenCfDrive's MIT License.

## Settings

On the **Settings** page:

| Setting | What it does |
| --- | --- |
| Drive folder | Where the drive lives: a normal folder, not one inside OneDrive or another synced folder. Default: `%USERPROFILE%\OpenCfDrive`. |
| Name | The drive's name in Explorer's navigation pane. Leave it empty for the default: **OpenCfDrive**, or **OpenCfDrive - *folder name*** for a folder with another name. Changing it restarts the sync service, which renames the drive in place. A name can't start with `@`, because Windows refuses it. |
| rclone remote | The remote to show, such as `myremote:` or `myremote:backup`. |

On the **General** page:

| Setting | What it does |
| --- | --- |
| rclone | **OpenCfDrive runs it** (the default), or **I run rclone rcd myself** at the address you give. |
| rclone program | A specific `rclone.exe`. Leave it empty to use the one on `PATH`, or else the downloaded copy. |
| rclone config file | A specific `rclone.conf`. Leave it empty for rclone's own default (`rclone config file` tells you where that is). |
| Start OpenCfDrive when I sign in | On by default for the installed app. |
| Check for new versions | Checks GitHub every 10 hours and downloads new versions. On by default. |
| Theme | **System** (the default) is light or dark as Windows' app mode is. **Light** or **Dark** keeps the app so. Dark needs Windows 11, and a high contrast theme keeps its own colors. |

Settings are saved in `%LOCALAPPDATA%\OpenCfDrive\settings.json`. Developers
and scripts can override some of them with environment variables (see
[Development](development.md#configuration)). The app tells you when one is
set.

**Changing the drive folder or the remote.** A drive folder belongs to one
remote, because its placeholders describe that remote's files. So the app only
moves the drive to a folder that is new or empty, and to switch to another
remote you also need such a folder. The old folder is unregistered and stays as
a normal folder with the files you'd already downloaded. The app asks first, and
says how many changes there aren't synced yet: edited and new files stay in the
old folder, but a delete or rename that wasn't sent yet is dropped. To use the
old folder for a drive again, empty it first.

If the settings name another remote than the one the folder belongs to (after
editing them by hand, for example), nothing is synced and the app says so: files
that the other remote doesn't have would be deleted here. Choose the folder's
own remote again, or a new, empty folder. A remote has to keep its name in
rclone's config while a drive uses it.

**If the settings can't be read,** no drive is started, and the app doesn't
save over the file. Correct it and choose **Start syncing**, or delete it and
set up each drive again with the same remote and folder, the first on the
Settings page and the others with **Add a drive**: it then goes on where it was.

## Several drives

You can have a drive for each of your remotes, or for several folders of one.
Each has its own folder and entry in Explorer, and syncs on its own: if one
server is down, the other drives go on. How rclone runs, updates, the theme and
starting at sign-in are the same for all of them.

**To add one,** choose **Add a drive** on the left of the window, and a remote.
A folder and a name are suggested; change them if you like, and press **Add
drive**. The drives you have aren't touched. Before that nothing is saved, and
what you typed stays there while you look at another page. The first drive keeps
its name, **OpenCfDrive**, until you give it another on its Settings page.

**Two drives can't share files.** What you move from one drive to another is
uploaded to the second and deleted from the first; if both show the same files,
it's deleted where it was just put. So a drive is refused if its folder or its
remote is another drive's, or inside it or around it: `nas:` and `nas:work`, for
example. OpenCfDrive can't tell that **two rclone remotes with different names**
lead to the same place, such as two for one server, or a `crypt` or `alias`
remote over another. Take care not to use those for two drives. Two drives can't
have the same name either.

**Sign in once for each drive** where the service allows only one use of a
sign-in at a time, as Box and Jottacloud do: make an rclone remote for each, with
`rclone config`, rather than two drives on folders of one remote. Otherwise the
drives can sign each other out.

With several drives:

- **The window** lists them on its left, each with its state and remote. Status,
  Settings and Troubleshooting are about the one you choose there; General and
  About are about the app.
- **The icon** shows the worst state of any. Point at it to see how each drive is
  doing, the worst first, as many as fit; a click on it lists them all.
- **A click on the icon** shows the files of the drive that needs you first, or
  else the first one. Choose another at the top.
- **The icon's menu** has a line for each drive, which leads to what you can do
  with it.
- **Notifications** say which drive they are about.

**Moving files between two drives** works as between two disks: online-only
files are downloaded first, then everything is uploaded to the other drive. The
first server deletes the files right away, so until they are uploaded this PC
has the only copy. For big or important files, copy them instead, and delete the
originals once the other drive shows them as synced.

**To remove a drive,** press **Remove drive** on its Settings page. The app
first says what becomes of its files, and how many changes aren't synced yet, or
that it can't tell because the drive is stopped. Then the drive stops and
disappears from Explorer. Nothing is deleted on the server or in rclone's
config. The folder stays as a normal folder with the files you'd downloaded and
those not uploaded yet; the online-only ones are only on the server then. Empty
the folder to use it for a drive again. If the drive is on a disk that isn't
plugged in, plug it in first: its online-only files can't be removed otherwise,
and can't be opened later. If the disk is gone for good, remove the drive all
the same.

## How syncing works

- **The server is the source of truth.** The first time you open a folder,
  OpenCfDrive lists it from the server. A folder that holds something local
  (a downloaded, kept or edited file, or a pinned folder) is then kept up to
  date in the background, and right after the server comes back from being
  offline. It is checked every 30 seconds while it keeps changing or you work
  in it. Each time a check finds nothing new, the next one comes twice as
  late, up to every 30 minutes, so a drive with many downloaded folders does
  not question the server all day; a change there, or your own change or
  download in it, brings it back to every 30 seconds. So a change someone
  else makes in a folder that has been quiet can take up to 30 minutes to
  show here, unless you press **Sync now** (above), which asks about all of
  them right away, or open the folder: one that is open in Explorer is checked
  as you open it, when you press F5, once your uploads to it are done, and
  every 30 seconds while it stays open.
  Folders you opened before but have no downloaded files in are checked the
  same way, ten every 30 seconds at most. With more than about 600 of them, a
  change can take longer than 30 minutes to show.
- **Folders you have never opened are not read** until you open them. The drive
  is never crawled.
- **Your changes go to the server.** That includes new files, edits, deletes,
  renames, moves and new folders, empty ones too.
- **Changes made while OpenCfDrive wasn't running** are found and sent when it
  starts. What you renamed or moved is renamed on the server, edited and new
  files are uploaded, and new folders are created. If two folders took each
  other's names, or a folder took the name of one you deleted meanwhile, one of
  them gets a [conflict name](#conflicts).
  Deletes made while it was off are not sent: the missing files come back from
  the server instead. Neither is a rename that only changes upper and lower
  case.
- **Files are downloaded when opened.** **Free up space** removes the local copy
  and keeps the file online. **Always keep on this device** downloads it and
  keeps it local: when the file changes on the server, the new version is
  downloaded by itself, and the old one stays until it's here. These downloads
  leave 1 GB of your disk free: a file that doesn't fit is downloaded once there
  is room, and until then the app lists it as not synced. On a folder, both
  apply to everything inside, and keeping a folder also downloads what is added
  to it on the server. Freeing up space is done once: a file you open later stays
  on this PC again. (One that a program saves over without opening it first is
  freed again after its upload.) A file with an edit that hasn't been uploaded
  yet, or that is in use, stays until it's uploaded and closed; the next sync
  frees it then.

## Offline

When the server can't be reached, the drive goes offline and the app shows
**Offline**, and why. There is no notification: the drive goes online again by
itself once the server answers. The same goes for a server that is down behind a
proxy or a tunnel (such as Cloudflare's) that still answers with an error, and
for a server that refuses everything, for example after its password changed.
While it's offline:

- folders you opened before show what is already on this computer, and one you
  never opened gives an error, because what is in it isn't known here;
- files you downloaded open as usual, and files that were never downloaded
  can't be opened;
- edits, new files, new folders, deletes and renames are kept, even across a
  restart. They're sent once the server answers again.

OpenCfDrive checks for the server again when Windows reports a network change,
when you use the drive, and on a schedule: about a minute after going offline,
then less often the longer it stays offline, up to about every 8 minutes.

## Conflicts

**OpenCfDrive never throws away a local change.** A conflict happens when a
file has changes here that haven't reached the server yet, and the server's
copy changed in the meantime. In that case:

| On the server | Here | What happens |
| --- | --- | --- |
| changed | edited, not sent yet | Both are kept. The server's version keeps the name. Your version is saved as `name (conflicted copy 2026-11-03 175504).ext`, using the time of your edit, and that copy is uploaded too. A name too long for Windows to take the tag is shortened at its end to make room. If the remote keeps content hashes and both sides now hold the same content, it's not a conflict: the file is simply in sync. |
| changed, and the file is set to **Always keep on this device** | edited, not sent yet | As above, but the file keeps your version until the server's is downloaded. If that download fails, the file shows as not synced until it works. |
| deleted | edited, not sent yet | Your file is kept and uploaded again. |
| folder deleted | files inside edited, not sent yet | Those files and their folders are kept and uploaded again. Everything else in the folder is removed. |
| changed | deleted | Your delete isn't sent, and the server's version comes back. |
| files inside changed or added | folder deleted | The folder is deleted on the server with everything in it. |
| a new file | a different new file at the same path | Both are kept, yours as a conflict copy. Files with the same content hash, or the same size and time, count as the same file. (On a remote that can't set file times, such as plain WebDAV, the times never match.) |
| unchanged | a file moved or renamed over another one (**Replace the file in the destination**) | Not a conflict: the server's file is replaced too. |
| changed, or a new file or folder at the name | a file or folder renamed or moved to that name | Both are kept. Yours takes a conflict name (`name (conflicted copy …).ext`), here and on the server, and the server's keeps the name. |
| deleted | renamed or moved | The rename is dropped: the server's delete comes through. Anything edited inside is kept, as above. |
| a file | a new folder with the same name | Both are kept. Your folder takes a conflict name. |
| unchanged | edited | Not a conflict: your edit is uploaded. |

The app shows a conflict as a problem until you settle it: the icon gets its
amber "!", and the icon's window, its menu and the Status page list the copy.
There is no notification, as both versions are kept. This holds for every
conflict copy in the folders you have opened, also one that another device made,
or that the Nextcloud app left there.

To settle it, look at both versions, and then:

- **to keep the server's version,** delete the copy;
- **to keep yours,** delete the other file and give the copy its name;
- **to keep both,** give the copy a name of its own.

The copy is on the server too, so other devices see it, and settling it on one
settles it on all.

When a rename, a move or a delete fails on the server (in a folder you can only
read there, say), the app tells you once and doesn't try again. The item goes
back to where it was: a renamed or moved one at once, a deleted one with the
next look at the folder. A renamed folder, or file that isn't downloaded, that
can't go back, because something else has its old name by now or a program has it
open, keeps its new name. It waits, with what is in it, until the server takes
the rename. (Some remotes, S3
for one, move a folder file by file. If that stops half way, the files already
moved stay under the new name.)

Where the remote keeps content hashes (S3, Google Drive, OneDrive, Dropbox, B2
and others), OpenCfDrive uses them to tell whether a file really changed. On
remotes without them (plain WebDAV, FTP, SMB, SFTP and others) it goes by size
and modification time, so a server change that keeps both the same isn't
noticed there. And if the server copy changes in the split second between
OpenCfDrive's last check and its upload, the upload overwrites it.

## Updates

The installed app updates itself from this project's GitHub releases:

1. It checks for a new release 3 seconds after it starts, then every 10 hours,
   unless **Check for new versions** is off. Time asleep counts: if a check
   falls due while the computer sleeps, it runs within a minute of waking.
   **Check for updates** on the About page checks right away.
2. A new version downloads in the background into
   `%LOCALAPPDATA%\OpenCfDrive\updates`, and is checked against the size and
   SHA-256 that GitHub lists for it.
3. Once it's ready, the app tells you with a notification, at the top of the
   Status page, on the About page and in the icon's menu. It tells you again each time it starts until you
   install it.
4. **Restart and update** stops syncing, installs the update with a progress
   bar, and reopens the app, which starts syncing again.

If a new version is out but can't be downloaded, a notification says so once
for that version. Click it to open the release page and install it from there.

If an update fails to install, the app offers it again with the installer's log
(`updates\install.log`).

Only the installed copy updates itself. A copy you built yourself shows why it
doesn't. Version 0.1.0 has no updater, so install the next version by hand
once.

## Uninstalling

Uninstall from **Settings → Apps**. That:

- closes the app and stops the sync service and rclone;
- removes the sign-in start and the rclone that OpenCfDrive downloaded;
- unregisters every drive, which removes it from Explorer.

A drive's folder stays as a normal folder with everything you'd downloaded.
Your settings and the sync state in `%LOCALAPPDATA%\OpenCfDrive` stay too.
Sign out or restart Explorer if the drive's entry stays in the navigation pane.

Upgrading keeps the drive's registration and your settings.

## Where things are kept

| What | Where |
| --- | --- |
| A drive | `%USERPROFILE%\OpenCfDrive`, or the folder you chose |
| The app | `%LOCALAPPDATA%\Programs\OpenCfDrive` |
| Settings, with every drive's | `%LOCALAPPDATA%\OpenCfDrive\settings.json` |
| Sync state (one database per drive) | `%LOCALAPPDATA%\OpenCfDrive\state\opencfdrive-<hash>.db` |
| Sync service log | `%LOCALAPPDATA%\OpenCfDrive\logs\opencfdrive-<hash>.log` (**Troubleshooting** opens it) |
| rclone's log | `%LOCALAPPDATA%\OpenCfDrive\logs\opencfdrive-<hash>-rclone.log` |
| App error log | `%LOCALAPPDATA%\OpenCfDrive\logs\OpenCfDrive.App.log` |
| Downloaded rclone | `%LOCALAPPDATA%\OpenCfDrive\rclone` |
| Downloaded updates | `%LOCALAPPDATA%\OpenCfDrive\updates` |

OpenCfDrive never writes its own state inside the drive folder, and never puts
it on the server.

The rclone that OpenCfDrive runs listens only on `127.0.0.1`, on a free port,
and needs a login that is made up for each run. Windows ends it whenever the
sync service ends, and OpenCfDrive restarts it if it stops on its own.

The sync state is what tells a file you edited from one that changed on the
server. If it is missing or damaged, the drive doesn't start and the app says
so, because old files could go over newer ones otherwise. If **Restart syncing**
in the icon's menu doesn't help, choose a new, empty drive folder in Settings.
The old folder stays as a normal folder, so copy over what you edited there and
was not uploaded yet.

## Good to know

- **Files that were already in the folder** before the drive was set up stay
  normal local files. Their edits are still uploaded. Windows can't turn an
  existing file into an online-only one.
- **A folder open in Explorer** shows what is on this PC right away, and is
  checked on the server as you open it, whenever you press F5, and once your
  uploads to it are done. What changed there appears by itself a moment later,
  as soon as the server has answered.
  While it stays open it is checked again every 30 seconds (less often on a
  server that takes long to list it).
- **A folder another program opens** (an "Open" or "Save as" window, another
  file manager, a script) is checked on the server then too. The program shows
  what is on this PC right away; many show what changed only when you refresh
  them or open the folder again. While the screen is off, only the background
  check looks for changes.
- **Many opened folders do not mean many listings.** Folders that do not change
  are listed less and less often (see above), and of those that hold nothing on
  this computer at most ten every 30 seconds, however many you have opened. But
  a program that goes through the whole drive (a virus scan, a backup, a search)
  has each folder you opened before checked on the server, one after the other.
- **On S3 and other bucket stores**, an empty folder exists only on this
  computer until you put a file in it, because those stores have no real
  folders.
- **Names Windows can't use.** Other systems allow names that Windows doesn't,
  for example with a `?` or `:` in them, or a dot or space at the end. Such
  files and folders are left out of the drive and stay on the server as they
  are. The app lists them as not synced. Rename them there to see them here. If
  you delete the folder they are in, they go with it.
- **Deleting a folder** deletes everything in it on the server, also what this
  computer never showed. If you delete it while offline, it's deleted once
  you're back online, with everything others put in it in the meantime. On
  Backblaze B2 that includes the old versions B2 keeps of those files. On SFTP
  a link to another folder is followed: the files it points to are deleted too.
- **"Being used by another process."** A program that opens a file at the
  exact moment OpenCfDrive applies a server change to it can see this error.
  Opening the file again works.
- **Big files on a plain WebDAV server** are uploaded in one request each
  (rclone uploads in parts only to Nextcloud and ownCloud). A proxy in front
  of the server may refuse large requests: Cloudflare's free plan refuses
  anything over 100 MB with "413 Payload Too Large". OpenCfDrive tells you
  which file it couldn't upload. Raise the proxy's limit, or let uploads to
  the server bypass it.
- **Sync states in Explorer's Status column.** OpenCfDrive shows a per-file
  sync state in Explorer's Status column:
  - **Waiting to upload** - the file has a local edit that has not reached the
    server yet; cleared once the upload succeeds.
  - **Conflict copy** - the file is a conflict copy kept beside a server
    version that changed at the same time. It stays marked, also after it is
    uploaded, until you rename or delete it.
  - **Open in another program** - the file can't be read while that program has
    it open; it's uploaded once it's closed
  - **Couldn't sync** - the last sync attempt for the file failed; the reason
    is shown, and the state clears on the next success for that file.
- **No cloud badge on file icons.** OpenCfDrive shows the online/offline state
  and the sync state in Explorer's Status column, not as an overlay on each
  icon. The Status column is what tells you whether a file is online-only,
  downloaded, or waiting on the server.

Something not working? Open an
[issue](https://github.com/dkgs2000/OpenCfDrive/issues) and attach the sync
service log and rclone's log. Issues are public, and the logs hold the names of
your files and folders: take out what you don't want to show.
