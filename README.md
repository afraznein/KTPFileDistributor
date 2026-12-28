# KTP File Distributor

A .NET 8 Worker Service that monitors a directory for file changes and automatically distributes them to multiple game servers via SFTP. Version history is in [CHANGELOG.md](CHANGELOG.md).

## Features

- **File System Monitoring**: Watches a configured directory for file changes (create, modify, rename, delete)
- **Debounced Uploads**: Batches rapid file changes to avoid redundant uploads
- **Parallel Distribution**: Uploads to multiple servers simultaneously with configurable concurrency
- **SFTP Support**: Secure file transfer with SSH.NET (password or private key authentication)
- **Discord Notifications**: Reports distribution results through the KTP Discord relay (a shared-secret `X-Relay-Auth` header, not a Discord webhook)
- **Retry Logic**: Failed uploads retry within the batch, then from `retry-queue.json` until they land
- **Held Deletes**: Every delete is held `DeleteHoldMinutes` (10 by default) after its Discord warning was accepted, and waits when it cannot be; restoring the file cancels it
- **Structured Logging**: Serilog-based logging to console and rolling log files
- **systemd Integration**: Native support for running as a Linux systemd service

## Supported File Types

Plugins (`.amxx`) and modules (`.so`) are deliberately not watched: they ship through `stage-wave.py`, not the distributor.

- `.bsp` - Map files
- `.txt` - Text/configuration files
- `.bmp` - Spray images
- `.cfg` - Config files
- `.wad` - Texture files
- `.res` - Resource files
- `.mdl` - Model files
- `.spr` - Sprites
- `.wav` - Sound files
- `.tga` - Skybox and other client textures
- `.ini` - Addon configs (`discord.ini`, `hltv_recorder.ini`, `plugins.ini`, ...); keep this
  out of any web-served target's `includePatterns` — see the FastDL section below

## Requirements

- .NET 8 Runtime (or self-contained deployment)
- Ubuntu 24.04 LTS (or other Linux distribution)
- SSH/SFTP access to target game servers

## Installation

### Building

On Windows, run the build script to create a self-contained Linux deployment:

```powershell
.\build-linux.ps1
```

This creates a `publish` folder with all required files.

### Deploying to Linux

1. Copy the `publish` folder itself (not just its contents) to your Linux server.
2. Run the installation script, either from the directory that contains `publish/` (as below) or
   from inside `publish/`; it finds the published files from both. It refuses to run over an
   existing install unless given `--reinstall`, and never replaces an existing `appsettings.json`.

```bash
chmod +x publish/install.sh
sudo ./publish/install.sh
```

The unit runs as `ftpuser`, as on the data server, and `install.sh` refuses to run if that user
does not exist. Beyond its private `/tmp`, the unit can write only `/opt/ktp-file-distributor/logs` (where the state files
live by default); the watch tree is read-only to it. The localhost FastDL target is written over SFTP,
so by `sshd`, which this sandbox does not cover.

### Configuration

#### appsettings.json

```json
{
  "AppSettings": {
    "WatchDirectory": "/home/dod/distribute",
    "WatchPatterns": ["*.bsp", "*.txt", "*.bmp", "*.cfg", "*.wad", "*.res", "*.mdl", "*.spr", "*.wav", "*.ini", "*.tga"],
    "IncludeSubdirectories": true,
    "DebounceDelayMs": 5000,
    "MaxConcurrentUploads": 5,
    "UploadRetryCount": 3,
    "RetryDelayMs": 2000,
    "ConnectionTimeoutSeconds": 30,
    "WatcherBufferSize": 65536,
    "EnumerateNewDirectories": true,
    "SnapshotDirectory": "",
    "RequireHostKeys": true,
    "StateDirectory": "",
    "PushLedgerEnabled": true,
    "RetryIntervalMinutes": 5,
    "DeleteHoldMinutes": 10
  },
  "Discord": {
    "Enabled": true,
    "RelayUrl": "http://your-relay:3000/reply",
    "AuthSecret": "your-secret",
    "ChannelId": "your-channel-id",
    "AdditionalChannelIds": ["second-channel-id"],
    "NotifyOnSuccess": true,
    "NotifyOnFailure": true
  }
}
```

The settings after `ConnectionTimeoutSeconds` can be left out; the values shown are the defaults.

| Setting | What it does |
|---------|--------------|
| `WatcherBufferSize` | Watcher event buffer in bytes (framework default 8 KB). On Linux the kernel's `fs.inotify.max_queued_events` is the other limit. Dropped events are never recovered, so a watcher error posts a Discord alert (at most one per 5 minutes) saying changes around that time may not have been sent. |
| `EnumerateNewDirectories` | When a directory is created in or moved into the watch tree from outside, queue the matching files already in it. inotify reports only the directory, so with this off a moved-in directory distributes nothing. A directory **renamed inside** the tree is not enumerated (renaming to park it would otherwise push a duplicate tree everywhere) and nothing is deleted for it: its files stay on every host under the old path, and the new path is not sent. Copy files; don't move or rename directories. |
| `SnapshotDirectory` | Where each batch's private copy of its files goes (empty = system temp, which is private under the unit's `PrivateTmp`). A setting inside the watch tree is refused and falls back to temp. |
| `RequireHostKeys` | Send nothing to a target without `hostKeySha256`. On by default. Such a target is named at Error when the service starts and shows as FAILED in the embed of every batch it should have had, with the key it offered; the other targets are sent to as usual. What it missed waits in the retry queue until it is pinned and the service restarted. `false` accepts any key from an unpinned target and logs it once per process. |
| `StateDirectory` | Where `push-ledger.jsonl`, `retry-queue.json`, `delete-holds.json`, `last-sent.json`, `target-addresses.json`, `distributor.lock` and pending `--resend` requests live. The service does not start when it cannot create or open the lock file here. Once that file exists, a directory that has become read-only does not stop it: each failed save is logged as an error. Empty = the install dir's `logs/`, which the unit already makes writable. A path inside the watch tree is refused (it would be distributed). |
| `PushLedgerEnabled` | Append one JSON line per batch to `push-ledger.jsonl`: time, kind (`change`, `retry`, `hold-release`, `resend`), each path with its operation and the md5 of the exact bytes sent, held and cancelled deletes, `unchanged` paths (a change event that was not sent because the bytes had not changed), and each target's result with the paths that failed there. The embed shows the first 8 hex digits of each md5. |
| `RetryIntervalMinutes` | Failed (target, path) pairs are kept in `retry-queue.json` and retried this often until they land. Discord hears about a pair once when it first fails (the batch's own red embed, or a "not landing" embed from the retry pass) and once more when it lands or is dropped; the passes in between are silent. That "already alerted" mark is kept in `retry-queue.json`, so a restart does not alert again. That embed says how often the pair failed and since when. Every pass writes a journal line; the ledger gets one too, unless the pass landed nothing and repeats the ledger's last line. A pair is dropped when a later change overtakes it (the local file now calls for the other operation), its target leaves `servers.json`, or the path is now filtered out for that target (`excludePatterns`, `includePatterns`, `WatchPatterns`). `0` turns retries off. |
| `DeleteHoldMinutes` | Every delete, renames included, is held this long after Discord accepted a warning naming the paths and when they apply (one channel accepting it is enough). Until one is accepted the delete is **not applied**: the warning is posted again every 30 s and the hold starts when it gets through, so with the relay down deletes wait for as long as the outage lasts. With Discord turned off or not configured they wait for good, and the service says so at Error when it starts. Putting the file back at the same path cancels it. Holds are on disk, so a restart neither loses nor hastens one, and a hold leaves the file only after its release batch has been recorded (a target that missed the delete is then in the retry queue). `0` applies deletes at once, without waiting for a warning (the pre-hold behaviour). |

`WatchPatterns` is the global gate: a file whose extension isn't listed is dropped before
it reaches the debouncer. An empty list — the compiled-in default — or the literal `"*.*"`
matches everything. **Configuring it in `appsettings.json` replaces the compiled-in default
outright; it does not add to it.** (Before 1.2.1, the compiled-in default itself was
`["*.*"]`, and .NET's configuration binder *adds* configured list items onto an existing
default rather than replacing it — so any configured list silently grew a permanent, hidden
`"*.*"` entry and every deployment watched every file regardless of what was written here.)
Each server can then narrow what it receives with `includePatterns` and `excludePatterns` in
`servers.json` (below).

⚠️ That "replaces outright" guarantee is about the *default*, not about layering multiple
configuration sources on top of each other. If a second source — an `appsettings.{Environment}.json`
or an `AppSettings__WatchPatterns__N` environment variable — sets its own `WatchPatterns` entries,
the same additive binder behavior applies *between* those sources: an override array shorter than
the base one replaces matching indices but leaves the base's extra tail entries in place. This
deployment only uses a single `appsettings.json`, so it doesn't hit that case today — but don't
assume "replaces outright" survives adding a second source without checking the resulting list.

When the list was narrowed (1.2.1), it was checked against every extension the live service had
ever distributed, from `distributor-*.log`. The only things the old `"*.*"` catch-all picked up beyond
it were junk: a `.bak-rot-*` backup, `sed`'s editor temp files and a `.staging` file (counts in the
1.2.1 CHANGELOG entry). `.amxx` has since been removed on purpose — plugins ship through
`stage-wave.py` and the `.new` → 03:00 swap, which stages over SSH and never passes through this
service.

⚠️ **This list is not exhaustive of the watch tree, only of what needs distributing.** The tree can
hold files that match no pattern here (`.jpg` and `.sc` have been seen), and they are never sent.
Whether such a type should ship is an operator call; if it should, add its extension here rather than
reaching for `*.*`.

#### servers.json

Create a `servers.json` file in the application directory — `/opt/ktp-file-distributor/servers.json`
for the standard install, otherwise alongside the binary. If it's missing the service does **not**
fail: it logs a warning and starts with **no** distribution targets, which otherwise reads as a
healthy startup. It writes nothing; copy `servers.example.json` to start one.

```json
[
  {
    "name": "Dallas 1",
    "host": "192.168.1.100",
    "port": 22,
    "username": "dod",
    "password": "your-password",
    "remoteBasePath": "/home/dod/server/dod",
    "enabled": true
  },
  {
    "name": "Chicago 1",
    "host": "192.168.1.101",
    "port": 22,
    "username": "dod",
    "privateKeyPath": "/home/dod/.ssh/id_rsa",
    "privateKeyPassphrase": "optional-key-passphrase",
    "remoteBasePath": "/srv/dod",
    "enabled": true
  }
]
```

**Server Configuration Options:**

| Field | Required | Description |
|-------|----------|-------------|
| `name` | Yes | Display name for logging and Discord notifications |
| `host` | Yes | SFTP hostname or IP address |
| `port` | No | SFTP port (default: 22) |
| `username` | Yes | SFTP username |
| `password` | No* | Password for password authentication |
| `privateKeyPath` | No* | Path to SSH private key for key authentication |
| `privateKeyPassphrase` | No | Passphrase for encrypted private keys |
| `remoteBasePath` | Yes | Base path on server where files are uploaded |
| `enabled` | No | Whether to include this server (default: true) |
| `hostKeySha256` | No | The target's SSH host key fingerprint as `ssh-keygen -lf` prints it (`SHA256:...`). A mismatch refuses the connection. Left empty, the target is refused too unless `RequireHostKeys` is off, and the refusal names the fingerprint it offered: check that against the host before pasting it here. |
| `includePatterns` | No | Only paths matching one of these are sent to this server (default: empty, meaning everything) |
| `excludePatterns` | No | Paths matching any of these are never uploaded to, **or deleted from**, this server. An exclude beats an include. (default: empty) |

*Either `password` or `privateKeyPath` must be provided.

**Per-server patterns** follow the same rules as `WatchPatterns`:

- `*.ext` matches that extension at any depth, case-insensitively (`*.cfg` matches `overviews/dodserver.cfg`).
- `*.*` matches everything.
- Any other pattern must equal the whole path relative to the watch directory, with `/` separators, e.g. `addons/ktpamx/configs/plugins.ini`.
- There are no other wildcards. `maps/*` is a literal name and matches nothing.

Filters apply to deletions as well. If you delete an excluded file from the watch tree, the copy on that server stays, because the server was never meant to have one. So when you add an exclude, remove any matching files the server already holds by hand, once.

**Every enabled target's `include`/`exclude` lists are logged at startup, at Information
level** — `journalctl -u ktp-file-distributor` right after a restart is the way to confirm a
filter actually loaded, since a typo'd key (`excludePattern` instead of `excludePatterns`)
deserializes to an empty list with no error from `System.Text.Json`, and previously nothing
surfaced that. A pattern in a shape this matcher can't honour — anything with a `*` other than
`*.ext` or the literal `*.*`, e.g. `maps/*`, `**/*.cfg`, `*cfg` — logs a startup warning, because
each of those falls through to the exact-path branch and matches nothing, silently, forever.

#### Per-instance files — exclude them on every game target

A few paths under the watch tree hold a value that is **different on every instance**:
`configs/servernamedefault.cfg` and `configs/servername.cfg` each carry that instance's
`hostname`. The copy sitting in the watch tree is one instance's, so a single touch of it
renames every other server, and the distribution reports success because nothing here knows
the file is per-instance. The watch tree looks consistent while it is armed, since the source
agrees with whichever instance it was taken from. `configs/servername.cfg` reached all 24
fleet instances this way before anyone noticed.

⚠️ **Which of the two is loaded decides the blast radius, and it is not obvious from the
names.** On this fleet `dodserver.cfg` execs `configs/servernamedefault.cfg`, and every exec of
`configs/servername.cfg` is commented out — so flattening the first renames every server at the
next `changelevel`, while flattening the second changes nothing a player can see. Check which
file is actually exec'd before ranking an incident, and re-check it per deployment.

⚠️ **Order matters, because the exclude also gates deletions.** Add the exclude to every game
target **first**, confirm it is loaded in the running service, and only then remove the source
copy from the watch tree. Removing the source first deletes the file on every server.

⛔ **And the exclude is not in effect because you wrote it to `servers.json`.** `Program.cs`
reads that file once at startup and the bound list is a singleton, so an edit does nothing
until the service restarts. The startup log lines above are the only proof a filter is live;
an edit that has not been through a restart is inert, and removing the source in that state is
the fleet-wide deletion this section exists to prevent.

🔑 **The startup banner is a claim; a probe carrying a control is the proof.** After the
restart, change an excluded path and create a throwaway path that is *not* excluded. The
excluded file must not move and the control must reach every target — without the control,
"nothing moved" and "the watcher is dead" are the same observation.

➡️ **Remove the sources one at a time, least valuable first.** The delete path and the upload
path share `FilesForServer`, so removing the source of a file nothing loads tests the filter
where a wrong answer costs nothing. Verify the fleet, then remove the one the servers actually
exec. Done in that order, the file that matters still has a source if the filter does not hold.

#### FastDL target — name what may be published, never what may not

**Give the FastDL entry an `includePatterns` list, not an `excludePatterns` one.** The
FastDL docroot is public: nginx serves it, and it is also the FTP root. Everything that
reaches it is published, and a `dodserver.cfg` can carry `rcon_password`.

```json
"includePatterns": ["*.bsp", "*.wad", "*.mdl", "*.spr", "*.wav", "*.tga", "*.bmp", "*.txt", "*.res", "*.ztmp"]
```

A deny-list fails **open**: it gates the extensions somebody thought of on the day they
wrote it, and every extension added to `WatchPatterns` afterwards is published the moment
it lands, with no decision and no signal. That is not hypothetical — `*.tga` joined
`WatchPatterns` on 2026-09-13 and reached the public docroot the same day because no
exclude named it. It happened to be a legitimate client download (map skyboxes), which is
exactly why nothing looked wrong.

An allow-list fails **closed**: a new `WatchPatterns` extension reaches the game servers
and stops at FastDL until someone adds it here, which makes publishing a decision instead
of a side effect. The cost is that the list has to be maintained — an asset type missing
from it silently never publishes, so check this list whenever you widen `WatchPatterns`.

`*.ztmp` is in the list on purpose: those are compressed FastDL assets and clients fetch
them. Dropping it from the list stops downloads without any error.

The game servers still receive everything, because the filter applies only to the entry
that carries it.

⚠️ **Patterns match a whole extension**, so a backup such as `dodserver.cfg.bak-<date>`
matches neither `*.cfg` nor anything in the list above. Under the allow-list that means it
is *not published* — which is the right answer, and the opposite of what the old deny-list
did with it. Keep backups out of the watch tree regardless.

⚠️ **A binary older than 1.2.0 ignores both keys without complaint.** Rolling back below it
publishes the entire watch tree to FastDL even though `servers.json` still carries the
filter, and the startup log is the only place that shows it.

#### FastDL target — the `dod/` path rule

**The FastDL entry's `remoteBasePath` must end in `/dod`** (i.e. `/var/www/fastdl/dod`).
The game engine appends `dod/` to every asset request it makes, so a `remoteBasePath`
of `/var/www/fastdl` puts files on disk that **every client 404s on** — and the upload
genuinely succeeded, so the logs and the Discord embed both report green SUCCESS.
Nothing distinguishes this from a working deploy. This has bitten twice in production
(`xrain2.spr` and `flare1.spr`, both 2026-05).

The canonical asset path is `/var/www/fastdl/dod/<game-relative-path>`. So a server
asset at `serverfiles/dod/sprites/foo.spr` must land at `/var/www/fastdl/dod/sprites/foo.spr`,
**not** `/var/www/fastdl/sprites/foo.spr`.

Verify any newly-distributed asset (expect `200`):

```bash
curl -sI http://<DATA_SERVER_IP>/dod/<game-relative-path>
```

Sanity check the FastDL root — it should contain only `dod/`, `demos/` (the HLTV portal
alias), and `cstrike/` if applicable. Anything else at the top level is a misdeploy:

```bash
find /var/www/fastdl -maxdepth 1 -type d
```

**Path traversal:** relative paths that escape the watch directory (containing `../`)
are rejected outright and fail that server's batch with a `Relative path contains
traversal:` message.

## Usage

### Managing the Service

```bash
# Start the service
sudo systemctl start ktp-file-distributor

# Stop the service
sudo systemctl stop ktp-file-distributor

# Check status
sudo systemctl status ktp-file-distributor

# View logs
sudo journalctl -u ktp-file-distributor -f

# View application logs
tail -f /opt/ktp-file-distributor/logs/distributor-*.log
```

### How It Works

1. Place files in the watch directory (configured value: `/home/dod/distribute`; the compiled-in default, used only if `appsettings.json` omits the key, is `/srv/ktp/sync`)
2. The service detects changes and waits for the debounce period (default: 5 seconds)
3. Multiple changes to the same file are deduplicated (only the latest version is uploaded)
4. After the quiet period the batch starts. Only one batch runs at a time. Each file is copied once to a private snapshot and hashed, and every server gets that copy. A path that exists is uploaded whatever event queued it. A path that is gone is deleted only if its last event was a delete (or the old name of a rename); a file that vanished under a pending change, say because its directory was moved out, is left on every host and named in the embed. A file whose size or mtime moves during the snapshot is left for a later batch (its own write events bring it back).
5. Each upload is written as `<path>.ktpdist-tmp` beside the target and renamed over it, so a reader never sees a partial file and a failed transfer leaves the old copy, not a truncated one. The old file's mode is copied to the new one.
6. A Discord notification is sent with the distribution results. Each file is labelled `UPLOADED` or `DELETED`, and a batch that deletes anything has its own title and colour.

### Automatic Features

- **Watch directory creation**: If the watch directory doesn't exist, it's automatically created
- **FileSystemWatcher recovery**: a buffer overflow rebuilds the watcher; any other watcher error (a subdirectory the service cannot read, for one) is logged and alerted, and the watcher keeps running, since a rebuild would only hit the same error. Both mean events may have been lost: `--verify` shows what is missing
- **File deletion sync**: When files are deleted in the watch directory, they're also deleted on remote servers, after a Discord warning and then the `DeleteHoldMinutes` hold (10 minutes by default); restoring the file inside the hold cancels it. Delete failures are handled exactly like upload failures (since 1.1.4): the file is recorded, the rest of the batch still applies, the batch is retried, and on exhaustion the server is marked failed with the offending paths named. The Discord embed is the signal — before 1.1.4 it reported success for a server still holding the file, which is why this line used to say the opposite.
- **Rename handling**: Renaming a watched file uploads it under the new name and deletes the old remote copy. Renaming to a non-watched extension deletes the remote copy without re-uploading. Both are destructive remote side effects — a rename in the watch directory removes the old file from every server whose `includePatterns`/`excludePatterns` accept that path.
- **Remote directory creation**: Remote directories are automatically created as needed during upload
- **Startup/shutdown notifications**: Discord notifications are sent when the service starts and stops. A stop with changes still inside the debounce window names them, at Warning in the journal and in the shutdown embed: they were not sent, and nothing will send them until they change again or are sent with `--resend`.
- **Unreachable hosts**: a target connects before it takes one of the `MaxConcurrentUploads` slots, so a host that is down spends its timeouts without blocking the healthy ones. Targets are served side by side, so the healthy ones get the batch while a down one is still timing out, and several down hosts cost one wait, not one each. Because batches run one at a time, a down host still makes each batch last until its retries run out (about 94 s with the shipped settings: three 30 s connects and two 2 s pauses), and every later batch waits behind it.
- **Temp-and-rename uploads differ from the old in-place overwrite**: a remote symlink at the target path is replaced by a regular file (the old upload wrote through it), the new file is owned by the SFTP user, and the SFTP user needs write permission on the destination directory, not just the file. A transfer cut off with the connection leaves `<path>.ktpdist-tmp` behind until the next upload of that path.

### What editing the watch tree does

Only bytes go out. A `chmod`, `chown` or `touch` that leaves a file's bytes alone does **not** resend it,
even recursively over the whole tree. inotify reports those as changes, so before this the service
re-pushed every file a recursive `chown` touched, overwriting newer copies on the instances. Now a
change event is skipped for each target already holding those exact bytes: the md5 each target last
confirmed is kept in `last-sent.json` (a target whose host, port or `remoteBasePath` changes in
`servers.json` counts as holding nothing), and a file no target has confirmed since this version started
is judged by the size and mtime it had when the service started. One case still sends: a `touch` of
a file no target has confirmed since this version was installed moves its mtime, so it goes out. A file that
cancels a held delete, a new file, and a rename always go out. To send a file on purpose, use `--resend`.

A skipped change posts nothing to Discord. The journal names the paths, and the ledger line lists them
under `unchanged`. It says only that the bytes have not changed since they were last sent, not that every
target still holds them: `--verify` answers that.

Three hazards remain, and they are deliberate:

1. **Removing a file deletes it on every target that accepts it** (after the `DeleteHoldMinutes`
   hold). To un-distribute a per-instance file, fix the instances first, then remove the source.
   A delete of a path every target filters out is still held, but the warning lists it under
   "No target receives this path" rather than as fleet-wide, and nothing is sent when it runs out.
2. **A rename is a delete of the old name**, held 10 minutes like any delete. Renaming `foo.cfg` to
   `foo.cfg.bak` to park it deletes `foo.cfg` fleet-wide. Copy, never move or rename, inside the tree.
3. **A file ships only on an event, never by enumeration.** A file copied in while the service was
   stopped, or one whose event was lost, stays unsent until it changes or is resent. `--verify` shows
   what is missing.

### Sending a file again (`--resend`)

```bash
sudo -u ftpuser /opt/ktp-file-distributor/KTPFileDistributor --resend maps/dod_caen2.txt
sudo -u ftpuser /opt/ktp-file-distributor/KTPFileDistributor --resend maps/ --dry-run   # list, send nothing
sudo -u ftpuser /opt/ktp-file-distributor/KTPFileDistributor --resend maps/ --yes       # everything under maps/
```

`--dry-run` lists every match with the number of targets that accept it, and writes nothing. Without it the same
list is printed first, and more than 5 files are refused until the command is run again with `--yes`: the argument
is a plain prefix, so `--resend dod` also matches `dodserver.cfg`. ⛔ Use `--dry-run` on 1.5.0 or later only: 1.4.0
refuses it, but 1.3.1 and older ignore it and queue the resend.

Sends every watched file whose path starts with the argument to every target that accepts it, whether
or not the targets already hold those bytes. The command leaves a request file
in the state directory; the running service picks it up within about 30 s and sends it as a normal
batch (kind `resend`), so the same `WatchPatterns`, per-target `includePatterns`/`excludePatterns`,
batch gate, held-delete rules and host-key pins apply, and the result posts to Discord. It reads the
install directory's `appsettings.json` wherever it is run from. An empty argument is refused (no
whole-tree resend), and so is one that matches nothing. Run it as the service user so the request
file is the service's to remove. To cancel a queued resend, delete the `resend-request-*.json` it names
before the service picks it up. This is a fleet-wide deploy of those paths: run `--verify --prefix`
first if the instances might hold newer copies.

### Other arguments, and a second copy

With no arguments the program runs the service; that is what the unit does. `--version` and `--help`
print and exit. Anything else (a typo, an option without its value or with an empty one, a .NET configuration switch such as
`--environment`) prints the usage and exits 64 without starting anything. Configuration comes from
the install directory's `appsettings.json` and environment variables only, wherever it is run from.

A second service on the same `StateDirectory` logs "another distributor is running" and exits 75. The
lock is released when the process ends, even if it is killed, so `distributor.lock` never needs deleting.

### Checking the fleet against the tree (`--verify`)

```bash
sudo /opt/ktp-file-distributor/KTPFileDistributor --verify --prefix maps/ [--server "KTP - Atlanta 1"]
sudo /opt/ktp-file-distributor/KTPFileDistributor --verify --server "KTP - Atlanta 1"
sudo /opt/ktp-file-distributor/KTPFileDistributor --verify --all      # the whole tree on every target
```

Reads the install directory's `appsettings.json` and `servers.json`, wherever it is run from, md5s every watched file in the
tree, and compares it with the copy on each enabled target that accepts it: `MISSING`, `SIZE` or
`MD5`, one `DRIFT` line per pair, then a per-target summary. It only reads, locally and over SFTP;
it writes nothing, opens none of the service's state files, posts nothing, and can run while the service runs. Exit code 0 = no drift,
2 = drift, 1 = a target could not be checked, or nothing was compared (a prefix that matches no
watched file, or files no target takes). Prefixes are case-sensitive. A remote md5 means downloading
that file, so an unscoped run reads every map from every instance, including ones hosting a match:
it is refused unless you pass `--all`. Prefer `--prefix` or `--server`.

### Directory Structure

Files in the watch directory are uploaded to the same relative path on each server. For example:

```
Watch: /home/dod/distribute/maps/dod_example.bsp
Remote: /home/dod/server/dod/maps/dod_example.bsp
```

See [CHANGELOG.md](CHANGELOG.md) for version history.

## License

MIT License - See LICENSE file for details.

## Author

**Nein_** ([@afraznein](https://github.com/afraznein))

Part of the [KTP Competitive Infrastructure](https://github.com/afraznein).
