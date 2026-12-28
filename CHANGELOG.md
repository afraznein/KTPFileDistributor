# Changelog

All notable changes to KTP File Distributor will be documented in this file.

## [Unreleased]

## [1.5.0] - 2026-12-28

Never installed separately from 1.4.0: one install and one restart cover both.

### Changed
- **A held delete waits until its warning has reached Discord.** The hold used to run from when the delete was
  seen, whether or not anybody could be told, so with the relay down a delete was applied everywhere in silence.
  It now runs from when Discord accepted the warning. Until then the delete is not applied and the warning is
  posted again every 30 s. With Discord off or not configured it waits for good, and the service logs that at
  startup; `DeleteHoldMinutes: 0` still deletes at once. `delete-holds.json` gains `announcedAtUtc`. A hold written
  by an older version is warned about again and gets a new full hold. An older binary ignores the field and
  applies a hold at its `dueUtc`, so check that file before rolling back.
- **`--resend` shows what it would send.** `--dry-run` lists every match and how many targets accept it, and writes
  nothing. More than 5 files need `--yes`. The list is no longer cut at 50.
- **A target without `hostKeySha256` is refused by default.** `RequireHostKeys` is now on unless `appsettings.json` turns
  it off. The target is named at startup and in each batch's embed with the key it offered, and the other targets
  are sent to as usual. The error says whether the pin is missing or wrong.

## [1.4.0] - 2026-12-27

### Fixed
- **An argument the program does not know no longer starts a second distributor.** Anything but `--resend`
  and `--verify` used to fall through to the service, so a typo or a `--version` probe started a second
  watcher beside the real one. It now prints the usage and exits 64 before anything is built. That includes
  .NET configuration switches (`--environment`, `--AppSettings:...`); use `appsettings.json` or environment
  variables. An empty option value is refused too: `--verify --prefix ""` read the whole tree. `--version` and
  `--help` exist.
- **A second service refuses to start.** The service holds `distributor.lock` in `StateDirectory` for its
  lifetime and exits 75 when it cannot take it. The lock is taken before the host is built. A `StateDirectory`
  where the lock file cannot be created or opened stops it at startup.
- **The service reads its configuration from the install directory**, not from the directory it was started in.
  The unit starts it in the install directory, so nothing changes there; a copy started from a shell used to
  miss the configured `StateDirectory`, and with it the lock.
- **A null in `last-sent.json`, or any fault in the target-address check, no longer stops the service.** It is
  logged and distribution goes on.
- **The delete warning goes out before the rest of the batch.** It used to be posted after every upload in
  the batch had finished, so a host that was down used up part of the hold it announces.
- **A target moved under the same name is no longer treated as holding what the old one held.**
  `target-addresses.json` records each target's host, port and base path; when one changes, its entries in
  `last-sent.json` are forgotten. Nothing is sent because of it: the next change event for a path sends it.
  The first start of this version takes the configured addresses as the ones the record was made at, so
  an upgrade forgets nothing. The formats of `last-sent.json`, `delete-holds.json` and `retry-queue.json` are
  unchanged, and an older binary ignores the new files.
- **`--verify` and `--resend` no longer open the running service's state files.** Building the whole
  distributor to learn one path could move an unreadable state file aside.
- **A resend request is readable by the service whatever the caller's umask.** One written by root under a
  tight umask was dropped as unreadable after the operator had been told it was queued.

### Changed
- **A skipped same-bytes change is in the ledger**, as `unchanged`, and the journal line no longer says that
  every target holds the bytes. It says they have not changed since the last send or the service start.
- **A retry pass that repeats the ledger's last line is not written again.** A host that was down
  added a line every 5 minutes. The journal still has every pass.
- **The recovered and dropped embeds say how often each pair failed and since when.**

## [1.3.1] - 2026-12-05

### Fixed
- **A held delete stays in `delete-holds.json` until its release has been recorded.** It used to be
  taken out of the file before the release batch ran, and that batch can wait minutes for the batch
  gate. A restart or failure in between lost the delete with nothing reporting it, and the file stayed
  on the fleet. The hold is now removed only after the batch's ledger line and retry-queue entries are
  written; an interrupted release runs again on the next pass or after a restart. A path whose hold was
  cancelled and placed again meanwhile keeps the new hold and is not deleted early.
- **A held delete that no target receives is no longer announced as fleet-wide, or reported as "the
  file came back" at release.** When every enabled target filters a path out (the documented way to
  stop distributing a per-instance file), the hold embed lists it under "No target receives this path,
  nothing is deleted", and at release it is reported the same way instead of as a cancelled hold.
  "Came back" is now decided from whether the file exists. The ledger line carries `noTargetHolds`.

## [1.3.0] - 2026-12-05

### Fixed
- **Targets are served side by side.** SSH.NET's connect and upload calls block, so the per-target
  tasks ran one after another: a batch to 25 targets took 25 transfers end to end, a host that was
  down held every target listed after it for its whole retry budget, and `MaxConcurrentUploads` did
  nothing. Each target now starts on its own and connects on a dedicated thread; transfers are still
  capped by `MaxConcurrentUploads`.
- **A delete hold that cannot be saved no longer drops the batch.** A failed save of
  `delete-holds.json` used to throw out of the batch before any upload went out. The hold (or its
  cancellation) now stands in memory, the error is logged, and the rest of the batch is sent.
- **An unreadable state file no longer stops the service.** An empty or malformed
  `retry-queue.json`, `delete-holds.json` or `last-sent.json` threw at startup, and `Restart=always`
  looped the service into the same file. It is now moved aside as `<file>.unreadable-<utc>`, an error
  is logged, and that state starts empty.
- **A file that cannot be snapshotted is retried.** A file the service could not read (a mode-600
  copy, a full snapshot directory) was reported once and never sent. It now goes into the retry queue
  for every target that takes it. A file gone without a delete event is still left alone.
- **A watcher error other than a buffer overflow no longer rebuilds the watcher.** An unreadable
  subdirectory raised the same error on every rebuild, and each rebuild was another window of lost
  events. The watcher is now kept; the error is logged and alerted as before.
- **`--verify` reads the install directory's `appsettings.json` wherever it is run from,** and a run
  that compares nothing (a prefix matching no watched file, or files no target takes) exits 1 instead
  of reporting a clean fleet.
- **Re-running `install.sh` no longer replaces the live `appsettings.json`** with the published one,
  which carries a placeholder relay and the default patterns.
- **A `chmod`, `chown` or `touch` no longer re-pushes the file, and a recursive one no longer
  re-pushes the tree.** inotify reports attribute changes as `Changed`, so a `chown -R` on the watch
  tree sent every file to every target, overwriting newer copies on the instances. A `Changed` event
  is now skipped for each target already holding those exact bytes: the md5 each target last
  confirmed is kept in `last-sent.json` in `StateDirectory`, and a file no target has confirmed yet is
  judged by the size and mtime it had at startup (a chmod or chown moves neither). The skipped paths
  are logged. A real content change, a new file, a rename, and a file that cancels a held delete still
  go out. The one case still sent: a `touch` of a file no target has confirmed since this version was
  installed. `last-sent.json` starts empty, so that window closes path by path as files are sent.
- **A (target, path) pair that keeps failing no longer posts a red embed every retry pass.** It is
  still retried every `RetryIntervalMinutes`; Discord hears once when it first fails and once when it
  lands ("recovered", green) or is dropped. The "already alerted" mark is kept in `retry-queue.json`,
  so a restart does not alert again; a queue written by an older version alerts once on the first
  pass. Each retry pass still writes its ledger line: the ledger is the record of attempts and is not
  a notification channel.
- **A retry pair whose path is now filtered out for its target is dropped.** Adding an
  `excludePatterns` entry for a per-instance file, the documented remedy, used to leave its pairs
  retried for ever without ever being sent.

### Added
- **`--resend <path|prefix>`.** Sends every watched file under the prefix to every target that
  accepts it, regardless of what the targets hold. It leaves a request in `StateDirectory` that the
  running service carries out within about 30 s as a `resend` batch, through the same filters, batch
  gate, held-delete rules and host-key pins. An empty prefix and one that matches nothing are refused.
  "Touch it to resend" no longer works for a file the targets already hold; the shutdown and
  watcher-error embeds now point to `--resend`.
- **The unit file and `install.sh` now match the data server.** The service runs as `ftpuser` (the repo said `dod`, which does not exist there), and the unit can write only its `logs/` directory beside its private `/tmp`: FastDL is written over SFTP, by `sshd`. `install.sh` refuses to run if the service user is missing and no longer re-owns an existing watch tree.
- **Uploads no longer truncate the live remote file.** Each file is written to
  `<path>.ktpdist-tmp` beside the target and renamed over it with the OpenSSH `posix-rename`
  extension; the temp file is removed on failure, and the old file's mode is copied first. A
  transfer that died after its retries used to leave a truncated file on that host, and a map
  load or FastDL fetch during any write could read a partial one.
- **Batches run one at a time, and upload-or-delete is decided from the local file at batch
  start.** Two batches used to overlap, so a retried delete from an older batch could land after
  a newer upload of the same path and leave the host without a file the source has.
- **Every host gets the same bytes.** Each file is copied once to a private snapshot and hashed
  at batch start, and that copy is what is sent. A file whose size or mtime moves during the
  copy is left for a later batch (named in the embed as deferred). Before, each host re-read
  the live source when its turn came.
- **Watcher overflow is less likely and no longer silent.** `WatcherBufferSize` defaults to
  64 KB (the framework default is 8 KB), and a watcher error posts a Discord alert saying
  changes around that time may not have been sent.
- **A directory moved into the tree from outside now distributes its files**
  (`EnumerateNewDirectories`, on by default). inotify reports only the directory. A directory
  renamed inside the tree is deliberately not enumerated, and nothing is deleted for it.
- **A file that vanishes under a pending change is no longer deleted fleet-wide.** Only a real
  delete event (or the old name of a rename) deletes remotely; otherwise the file is left on
  every host and named in the embed.
- **A delete no longer reads as a 0-byte upload in Discord.** Each line says `UPLOADED` or
  `DELETED`; a batch with a delete gets its own title and colour. A long file list now ends
  `(+N more file(s))` rather than a bare `...`.
- **SSH host keys can be pinned.** `hostKeySha256` per target; a mismatch refuses the
  connection without retrying. Empty accepts any key and logs the offered fingerprint once;
  `RequireHostKeys` refuses unpinned targets. The live `servers.json` has no pins yet.
- **A missing `servers.json` no longer writes an example file.** It used to write two enabled
  fake targets into the install dir, which crash-loops under the unit's read-only `/opt` and,
  outside the unit, loads as real config on the next start. It now starts with zero targets.
- **Changes still debouncing at stop are named** at Warning and in the shutdown embed.
- **An unreachable host no longer holds upload slots.** Targets connect before taking a
  `MaxConcurrentUploads` slot.

### Added
- **Push ledger.** One JSON line per batch in `push-ledger.jsonl` (in `StateDirectory`, default
  the install dir's `logs/`): paths, operation, md5 of the bytes sent, held and cancelled
  deletes, and each target's result. The embed shows the short md5 of each upload.
- **Retry queue.** Failed (target, path) pairs are kept in `retry-queue.json` and retried every
  `RetryIntervalMinutes` (5) until they land, or until a later change overtakes them.
- **`--verify`.** A read-only drift check of the tree against every target, by md5.
- **Held deletes.** Deletes, renames included, are held `DeleteHoldMinutes` (10) with a Discord
  warning naming the paths, and cancelled if the file comes back. Holds survive a restart.

### Changed (deploy notes)
- **A delete now reaches the fleet about 10 minutes later than before.** Anything that relies
  on a delete landing promptly, such as the two-pass un-distribute procedure, must wait out the
  hold. `DeleteHoldMinutes: 0` restores the old behaviour.
- Batches no longer overlap, so a host that is down makes every batch, and every batch queued
  behind it, wait about 94 s with the shipped retry settings (three 30 s connects, two 2 s pauses).
  Targets run side by side, so several down hosts cost one such wait, and the healthy ones get the
  batch meanwhile.
- **`--verify` with neither `--prefix` nor `--server` is refused unless given `--all`.** Each remote
  md5 is a full download, so an unscoped run reads every map off every instance.
- **`install.sh` refuses to run over an existing install unless given `--reinstall`.** Updates stay
  binary-only.
- **The unit no longer grants write access to `/var/www/fastdl`.** Before installing it, check that
  the live `appsettings.json` puts neither `StateDirectory` nor `SnapshotDirectory` under that path;
  after the restart, confirm one FastDL push lands. Takes effect only when the unit is reinstalled.
- Temp-and-rename replaces a remote symlink at the target with a regular file, leaves the new
  file owned by the SFTP user, and needs write permission on the destination directory. Check
  the targets for symlinks and directory permissions before deploying.

### Changed
- **The FastDL target now names what may be published instead of what may not.** Its filter
  becomes `"includePatterns": ["*.bsp", "*.wad", "*.mdl", "*.spr", "*.wav", "*.tga", "*.bmp",
  "*.txt", "*.res", "*.ztmp"]` and drops `excludePatterns` entirely. A deny-list gates only the
  extensions somebody had already thought of, so anything added to `WatchPatterns` afterwards
  publishes itself to the public docroot the moment it lands — which is exactly what `*.tga` did
  on 2026-09-13, unnoticed because it happened to be a legitimate client download. An allow-list
  stops a new extension at FastDL until a human adds it. **Nothing about what is published
  changes today:** the live deny-list is `*.cfg`, `*.ini`, `*.so`, `*.dll`, `*.dylib`, `*.log`,
  `*.amxx`, `*.sma`, and of those only `*.cfg`, `*.ini` and `*.amxx` are in `WatchPatterns` at
  all, so today's effective set is exactly the list above minus `*.ztmp` — which nothing watches
  either. ⚠️ The cost runs the other way and is real: an asset type missing from the list
  silently never publishes and clients just 404, so re-check the list whenever `WatchPatterns`
  widens. `*.ztmp` is listed although nothing watches it, because those are compressed FastDL
  assets and a later `WatchPatterns` addition must not be blocked by this list.
  `servers.example.json`, `README.md`, `CLAUDE.md` and the `service-dev` skill updated together;
  `PerServerFilterTests` now reads the shipped example and asserts the allow-list property
  against it, including an invented extension that must not publish and two controls that must.
  ⚠️ **Config only — the live `/opt/ktp-file-distributor/servers.json` is off-repo and still
  carries the deny-list.** The service reads it at startup, so the change takes effect on the
  next restart, not on merge.
- **`*.tga` added to the default `WatchPatterns`,** matching the live data-server config since
  2026-09-13. Maps list sky textures (`gfx/env/*.tga`) in their `.res` files as client downloads,
  so without it a new map's skybox never reached the game servers or FastDL. `.jpg` and `.sc`
  stay out: the tree's copies are the stock manual images and event scripts.
- **The unit mounts the watch tree read-only** (`ReadOnlyPaths=` instead of `ReadWritePaths=`).
  The service only reads it. Takes effect only when the unit file is reinstalled and
  `systemctl daemon-reload` runs; a binary-only update leaves the old unit in place.
- **Docs:** the update procedure now backs up the live binary, `servers.json` and
  `appsettings.json` to `/root/deploy-backups/` with `cp -a` and md5s before replacing anything;
  the `.amxx` examples are now a `.bsp`; the skill no longer says this service pushes `.new`
  plugin files; the README no longer calls the relay a webhook.

## [1.2.2] - 2026-09-12

### Fixed
- **A server a per-server filter excludes from a whole batch rendered as a real, instant
  upload in Discord.** `UploadToServerAsync` returns early for that server without ever
  connecting, and set only `Success = true` -- indistinguishable in the embed from an
  upload that genuinely finished in `Duration = 0.0s`. With the FastDL entry's
  `excludePatterns` on `*.cfg`/`*.ini`, every config-only push showed FastDL as a 0.0s
  success. `ServerUploadResult` now carries a `Skipped` flag, set on that early return;
  the embed renders a skipped server as `- {ServerName} skipped (filtered)` instead of a
  duration, and the `Servers` field and `DistributionResult.GetSummary()` name the skip
  count separately from the success count (e.g. `24/24 successful (1 skipped)`) rather
  than folding it into "successful" with no distinction. `AllSuccessful` still treats a
  skip as non-failing -- a batch whose only non-uploads are filtered-out skips is not a
  partial failure. `TotalBytesTransferred` now multiplies by servers that actually
  uploaded, not by `SuccessCount` (which included skips and so overstated bytes moved) --
  this closes the fully-skipped case only; a server whose filter drops just part of a
  batch still bills for the whole batch's bytes, a separate pre-existing gap this does
  not touch.

## [1.2.1] - 2026-09-12

### Fixed
- **`WatchPatterns` never actually replaced the compiled-in default.** `AppSettings.WatchPatterns`
  defaulted to `new() { "*.*" }`, and .NET's configuration binder *adds* configured list items onto
  an existing `List<T>` default rather than replacing it. So a configured list of, say, 11 extensions
  bound to 12 entries — the 11 configured plus the original `"*.*"` still sitting at index 0 — and the
  service watched every single file in the tree regardless of what `appsettings.json` said. This has
  been true since 1.0.0: the live service has logged `Patterns: *.*, *.amxx, ...` since at least
  2026-07-31. It is how a `sed` backup and `sed`'s own temp file were both replicated to every fleet
  server on 2026-08-06, and how a `.staging` ban-list file went out on 2026-08-09. The default is now
  an empty list, which `PatternMatcher.MatchesWatchPatterns` already treats as "match everything" — an
  unconfigured deployment behaves exactly as before, and a configured one now genuinely narrows.
- The default `WatchPatterns` example in `appsettings.json`, `README.md` and `CLAUDE.md` was missing
  `*.spr` and `*.ini`, both of which the fleet has been distributing in production (sprites reach
  FastDL — see the `xrain2.spr`/`flare1.spr` note already in the README's FastDL section — and `.ini`
  addon configs like `discord.ini`/`hltv_recorder.ini`/`plugins.ini` reach the game servers, which is
  why the FastDL example already excludes it). Narrowing `WatchPatterns` down to the pre-1.2.1 example
  list would have silently stopped distributing both. Added `*.spr` and `*.ini` and the corresponding
  entry to "Supported File Types".
- **Per-server `includePatterns`/`excludePatterns` (1.2.0) were invisible at startup.** The only signal
  was target *names*; the per-file "skipped" line is Debug level, and a typo like `excludePattern`
  (singular) deserializes to an empty list with no error from `System.Text.Json` — the filter fails
  open, silently. Each enabled target's include/exclude lists are now logged at Information level at
  startup, and a pattern in a shape the matcher can't honour (anything with a `*` other than `*.ext` or
  the literal `*.*` — e.g. `maps/*`, `**/*.cfg`, `*.cfg*`) logs a startup warning, since each of those
  falls through to the exact-path branch and matches nothing. Both the startup logging and the shape
  check tolerate a `null` list and a `null` element inside one (either is possible from hand-edited JSON;
  `ServerConfig.Accepts` already tolerated the same null-list case) — this runs unconditionally on every
  start, so a crash here would take the whole service down rather than fail to match one file later.

### Note
- **This narrows what is distributed, and the live evidence says the narrowing is exactly right.**
  Measured on the data server's own `distributor-*.log` history (18,088 `Distribution` lines is the
  control that the grep reads the logs at all): every extension ever actually distributed is `ini`
  9,016 · `amxx` 60 · `txt` 14 · `cfg` 11 — all four already in this list. The only other things `*.*`
  ever caught are exactly the junk it should never have caught: `bak-rot-20260806` (12), three `sed*`
  editor temp files (11, across two directories), and `.ktp_ac_bans.ini.staging` (3). **The live
  `appsettings.json`'s `WatchPatterns` is already this exact 11-entry list**, so after this fix the
  effective set is unchanged from what has actually been shipping — this PR removes `*.*` and changes
  nothing else about what is distributed.
- `*.amxx.new` (the plugin/module `.new` → 03:00 swap pipeline) was checked and is not a concern here:
  `.new` appears 0 times in the same log history, because that pipeline stages over SSH via
  `stage-wave.py`, never through this service's watch directory.
- 🔴 **A gap this list inherits rather than creates, worth recording rather than leaving as a surprise
  for whoever finds it next:** the watch tree currently holds 203 `.tga`, 74 `.jpg` and 51 `.sc` files
  that match no pattern, live or proposed, so none of them have ever been distributed and none will be
  after this change either. `.tga` and `.sc` in particular look like real DoD client assets. Whether
  they're meant to ship is an operator call, not something this PR decides — flagging it here so it's
  a known gap rather than a rediscovery.

## [1.2.0] - 2026-09-11

### Added
- Per-server `includePatterns` and `excludePatterns` in `servers.json`. A path
  a server does not accept is neither uploaded to it nor deleted from it, and
  that includes the delete a rename issues for the old name. Both default to
  empty, which is exactly the old behaviour, so an existing `servers.json`
  needs no change. When nothing in a batch applies to a server, the service
  does not connect to it and reports it as succeeded.
- The patterns use the same rules as `WatchPatterns`, now kept in one shared
  `PatternMatcher`: `*.ext` matches at any depth, case-insensitively; `*.*`
  matches everything; any other pattern must equal the whole watch-relative
  path.
- The recommended FastDL entry now carries `"excludePatterns": ["*.cfg", "*.ini"]`.
  The FastDL docroot is public over both HTTP and FTP, and server configs
  (which can hold `rcon_password`) have no reason to be there. Neither
  extension is a client download.
- `KTPFileDistributor.Tests` (xUnit), run by CI on every PR.

### Note
- Filters apply from the moment they are configured; they do not clean up.
  Files a server already holds that now match its excludes stay there until
  someone removes them by hand, because deletions for those paths are no longer
  sent to that server.

## [1.1.4] - 2026-08-09

### Fixed
- A failed delete no longer reports success. `DeleteFileAsync` caught every
  exception and logged a warning, so the per-server result stayed
  `Success = true` and the Discord embed said the batch landed while a server was
  still holding the stale file. Delete failures now propagate into the same retry
  loop uploads use; a server that cannot delete ends the batch red. Retrying is
  safe — re-uploads overwrite, and the `Exists` guard makes the delete idempotent.
  Delete events have been live traffic since the 1.1.3 rename fix, so this was no
  longer a dormant path.
- Both operations are now wrapped **per file**, so one failure no longer aborts
  the rest of the batch for that server. Letting the exception propagate (the
  first shape of this fix) traded a lie for a worse defect: every file ordered
  after the failure was dropped, on every retry, and `FileWatcherWorker` does not
  re-queue — so a single undeletable file would block unrelated pushes to that
  host indefinitely. The pass now applies what it can, retries while attempts
  remain, and fails with the offending paths named rather than just counted. The
  per-file catch is guarded on `client.IsConnected` for **latency, not
  correctness** — the batch replays either way, since `failed.Count > 0` reaches
  the same disconnect/delay/replay the outer catch would use. What the filter
  avoids is grinding the batch tail against a half-open socket at up to
  `ConnectionTimeoutSeconds` per file while holding one of five semaphore slots.
- The README asserted the **pre-1.1.4** delete behaviour, inverted on all three
  counts — that delete failures are not retried, do not fail the server, and that
  the operator should trust the log over the Discord embed. The embed is now the
  correct signal, so that line pointed the operator away from it. This is the
  residue of removing the CHANGELOG line making the same claim without removing
  the README text it was documenting.
- Shutdown is no longer logged as an upload failure. A cancellation raised in the
  file loop was caught by the attempt-level handler ("attempt N failed,
  retrying") and, on the final attempt, swallowed into a normal failed result.
- The Discord embed summarises a per-server error instead of pasting it whole,
  and truncation now reports how many servers it dropped. Naming failed paths
  made each line 3-5x longer, and `Server Details` is capped at Discord's 1024;
  with 25 targets a failure that hits every host — one bad file mode is enough —
  showed ~5 servers behind a bare `...` that read as a short list. The per-server
  error is also flattened before truncation: the `(+N more)` count is derived from
  newlines, so one embedded newline made the very number this added go negative.
- Cancellation now ends the batch quietly rather than as an error with a stack
  trace. ⚠️ **A stop mid-batch leaves no Discord record of the partial
  application** — `DistributeAsync` throws before it can populate `ServerResults`,
  and `ChangeDebouncer` has already cleared the pending set, so nothing re-queues.
  The log line says so explicitly.

### Removed
- `ChangeDebouncer.PendingCount` — declared, never read. `_pendingChanges.Count`
  is already logged from `AddChange` for the same information.

### Documentation
- **FastDL `dod/` path rule documented in the README.** The rule existed only in the
  agent-facing skill and `CLAUDE.md`; it had never reached the operator-facing doc, even
  though this service is the thing that writes to FastDL and one wrong `remoteBasePath`
  reproduces the 404-on-disk bug silently for every asset forever. Added the canonical
  `/var/www/fastdl/dod/<game-relative-path>` form, the `curl -sI` verification, and the
  fastdl-root sanity check.
- README `WatchPatterns` example now matches the shipped `appsettings.json` (was missing
  `*.res`, `*.mdl`, `*.wav` — copying it verbatim silently stopped distributing models
  and sounds, exactly the FastDL client-download assets).
- Documented the 1.1.3 rename behavior and the 1.1.2 path-traversal rejection, both of
  which shipped with a README version bump only.

- Stated the `servers.json` location and that a missing file auto-generates an example and
  starts the service with zero targets.
- `SYNC_NEW_SERVER.md`: replaced production IPs with the placeholder tokens this repo's
  `CLAUDE.md` already mandates (the file predates that convention), and added the two
  missing fleet hosts — including Chicago's 4-instance port range, which the doc's
  `27015 … 27019` loop idiom does not cover.
- Corrected the watch-directory "default" (it's the configured value, not the compiled-in
  one), switched the directory-structure example from `amxmodx` to this stack's `ktpamx`,
  and removed an orphaned `.gitignore` comment asserting that a tracked public file
  contains production credentials.

---

## [1.1.3] - 2026-07-18

### Fixed
- **Renames never removed the old remote copy (FD-01).** `OnFileRenamed` only turned the *new* path into a `FileChangeEvent`; the old filename was logged and dropped, and `ChangeDebouncer` keys purely on `RelativePath`, so the old name never got a delete on its own. Renaming a watched file left the old copy on every fleet server and FastDL indefinitely, with no cleanup path — anything still referencing the old name (a stale `server.cfg` exec line, a cached FastDL link) kept serving it. `OnFileRenamed` now emits a `Deleted` event for the old path alongside the new-name event. It also handles a rename to a non-watched name (e.g. `.amxx` → `.amxx.disabled`): the new name no longer matches a pattern, so only the delete of the old copy fires.
- **One bad server blanked out the whole batch's result (FD-02).** `CreateSftpClient(server)` ran inside `UploadToServerAsync`'s outer `try` — which has only a `finally`, no `catch` — before the retry loop's try/catch. A missing/malformed `privateKeyPath` throws while constructing `PrivateKeyFile`, so that fault propagated past all per-server isolation, faulted `Task.WhenAll` in `DistributeAsync`, and skipped `result.ServerResults = …` entirely: the batch produced no per-server results and no Discord notification, even for servers that had already finished successfully, and it repeated every batch. Client construction is now wrapped in its own try/catch that records a normal failed `ServerUploadResult` and returns, so one bad server no longer discards the batch.

---

## [1.1.2] - 2026-04-02

### Fixed
- **Async void crash risk in ChangeDebouncer** — `OnTimerElapsed` was `async void`, meaning unhandled exceptions would crash the entire service. Refactored to `async Task` with explicit fire-and-forget wrapper and try/catch.
- **Path traversal in remote upload** — `BuildRemotePath` did not validate relative paths. A path containing `../` could escape the server's base directory. Now rejects traversal patterns.
- **Generic exception catch in `EnsureRemoteDirectoryExists`** — Bare `catch` swallowed all exceptions including fatal ones. Now catches only `SshException` and `IOException`.

---

## [1.1.1] - 2026-03-03

### Changed
- Shutdown Discord notification now uses embed format (orange) matching the startup embed style, instead of plain text

---

## [1.1.0] - 2026-01-10

### Added
- Multi-channel Discord support via `AdditionalChannelIds` config option
- `GetAllChannelIds()` helper method for iterating all configured channels
- Error handling per-channel (one failure doesn't block others)

### Changed
- Discord notifications now sent to all configured channels (primary + additional)
- Improved logging to show which channel failed on errors

---

## [1.0.0] - 2025-12-18

### Added
- Initial release
- FileSystemWatcher-based directory monitoring
- SFTP file distribution to multiple servers in parallel
- Support for password and SSH private key authentication
- Configurable file patterns (*.amxx, *.bsp, *.txt, *.bmp, *.cfg, *.wad, *.res, *.mdl, *.wav)
- Debounced file change batching to prevent redundant uploads
- Automatic retry logic for failed uploads
- Discord notifications via webhook relay
- Serilog-based logging (console + rolling file)
- systemd service integration for Ubuntu 24.04
- Self-contained Linux x64 deployment support
- Automatic remote directory creation
- File deletion synchronization across servers
