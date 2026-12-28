# KTPFileDistributor - Claude Code Context

> **IPs here are placeholders** — this repo is public. Real addresses resolve in
> the private root context (`KTP Git Projects/CLAUDE.md` § IP Addresses),
> which is deliberately not in any git repository.

**REQUIRED: Before modifying, building, or deploying this service, invoke the `service-dev` skill** (`.claude/skills/service-dev/SKILL.md`). It carries the SFTP fan-out gaps you must not reintroduce, the FastDL path rule, and the build/deploy/verify checklist; do not edit the Services code without it loaded.

**A design that ships as a document is NOT done** — every proposal in a docs-only PR becomes a
tracked board item in the same act (operator ruling 2026-09-14). See `DESIGN_DOCS_ARE_NOT_DONE.md`.

## Launch-time setup: the commit-sweep guard

Once per clone, before the first commit (linked worktrees share the setting):

```bash
git config core.hooksPath .githooks
```

The main checkout is shared by concurrent sessions, so its index is shared too: a bare `git commit` takes
whatever anyone else has staged, and `git commit -a` takes every modified tracked file. `.githooks/pre-commit`
refuses both in the main checkout whenever anything is staged. Commit by path instead:
`git commit -m "..." -- <paths>` builds a private index from just those paths (a new file still needs
`git add <path>` first). Linked worktrees have their own index and skip the check, so isolated work pays nothing.
Finishing a conflicted merge, revert or cherry-pick legitimately commits the index:
`KTP_COMMIT_SWEEP=1 git commit ...`. A hook already in `.git/hooks/pre-commit` still runs; the guard chains to it.
Test: `sh .githooks/test-pre-commit.sh`.

## Overview
.NET 8 Worker Service that monitors a directory for file changes and distributes them to multiple destinations via SFTP.

## Build Command
```powershell
.\build-linux.ps1
```
Output goes to `publish/` folder.

## Deployment
Files are deployed to `/opt/ktp-file-distributor/` on the data server (<DATA_SERVER_IP>).

The service runs as **`ftpuser`**, not `dod` (no `dod` user exists there). The unit makes everything
but its private `/tmp` read-only except `/opt/ktp-file-distributor/logs`. The localhost FastDL target is
written over SFTP, so by `sshd`, outside the sandbox.
The state files (`push-ledger.jsonl`, `retry-queue.json`, `delete-holds.json`, `last-sent.json`,
`target-addresses.json`, `distributor.lock`, and
`resend-request-*.json` while a `--resend` is pending) default to `logs/`;
`StateDirectory` moves them, and a path inside the watch tree is refused.

### Update Procedure (binary only, preserves config)
1. Upload `publish/KTPFileDistributor` to `/tmp/` on data server via SFTP
2. SSH into data server and run:
```bash
# Back up what is about to be replaced, outside the install dir (cp -a keeps the 600 modes)
TS=$(date +%Y%m%d-%H%M%S)
sudo mkdir -p /root/deploy-backups
for f in KTPFileDistributor servers.json appsettings.json; do
  sudo cp -a /opt/ktp-file-distributor/$f /root/deploy-backups/ktp-file-distributor-$f.bak-$TS
  sudo md5sum /opt/ktp-file-distributor/$f /root/deploy-backups/ktp-file-distributor-$f.bak-$TS   # the pair must match
done

sudo systemctl stop ktp-file-distributor
sudo cp /tmp/KTPFileDistributor /opt/ktp-file-distributor/
sudo chmod +x /opt/ktp-file-distributor/KTPFileDistributor
sudo systemctl start ktp-file-distributor
sudo systemctl status ktp-file-distributor
```
The backup is the only rollback copy: nothing else keeps the outgoing binary. Record its md5 as the rollback pin.

⛔ **Never run `--version` (or any other probe) on a 1.3.1 or older binary, or on a backup of one: it ignores the
argument and starts a second distributor.** Identify a binary by `md5sum`.

### Fresh Install
1. Upload the `publish/` folder itself to `/tmp/ktp-file-distributor/publish/` on data server
2. SSH in and run it, from the parent directory as below or from inside `publish/` (it finds the
   files from either):
```bash
cd /tmp/ktp-file-distributor
chmod +x publish/install.sh
sudo ./publish/install.sh
```
   It refuses to run if `ftpuser` does not exist, and leaves an existing watch tree's owner alone.
   Over an existing install it refuses unless given `--reinstall`, and it never replaces an existing
   `appsettings.json` (the published one holds placeholders).
3. Edit `/opt/ktp-file-distributor/appsettings.json` and `/opt/ktp-file-distributor/servers.json` with actual values

## Configuration Files (on data server)

### /opt/ktp-file-distributor/appsettings.json
```json
{
  "AppSettings": {
    "WatchDirectory": "/home/dod/distribute",
    "WatchPatterns": ["*.bsp", "*.txt", "*.bmp", "*.cfg", "*.wad", "*.res", "*.mdl", "*.spr", "*.wav", "*.ini", "*.tga"],
    "IncludeSubdirectories": true,
    "DebounceDelayMs": 5000,
    "MaxConcurrentUploads": 5
  },
  "Discord": {
    "Enabled": true,
    "RelayUrl": "https://your-relay/reply",
    "AuthSecret": "your-secret",
    "ChannelId": "primary-channel-id",
    "AdditionalChannelIds": ["second-channel-id", "third-channel-id"]
  }
}
```

⚠️ **Neither the live list nor the tracked one has `*.amxx`** (operator ruling 2026-10-03: plugins ship through `stage-wave.py`,
not the distributor). A fresh install must not re-arm a second, unledgered plugin path that bypasses the `.new` swap and md5 pins;
`TrackedConfigTests` fails if a plugin or module extension returns.
⚠️ `WatchPatterns` is in `appsettings.json`, not `servers.json`, and the live file also holds the relay
auth secret in cleartext — never paste it anywhere public.

➡️ **Pushing many files through the watched tree, the method that keeps it safe:**
① prove the fleet is uniform on each file first — if hosts disagree, copying one host's copy is itself a deploy;
② push one low-blast file, wait out the 5 s debounce and the ~20 s fan-out (poll until every instance agrees), re-sweep all instances and prove it was a no-op
before touching the rest; ③ compare hashes at every hop (pulled vs live, staged vs live, written vs staged).

### /opt/ktp-file-distributor/servers.json
```json
[
  {
    "name": "KTP - Atlanta 1",
    "host": "<ATL_BM_GAME_IP>",
    "port": 22,
    "username": "dodserver",
    "privateKeyPath": "<DISTRIBUTOR_KEY_PATH>",
    "remoteBasePath": "/home/dodserver/dod-27015/serverfiles/dod",
    "enabled": true
  },
  {
    "name": "FastDL (Data Server)",
    "host": "localhost",
    "port": 22,
    "username": "root",
    "privateKeyPath": "<DISTRIBUTOR_KEY_PATH>",
    "remoteBasePath": "/var/www/fastdl/dod",
    "includePatterns": ["*.bsp", "*.wad", "*.mdl", "*.spr", "*.wav", "*.tga", "*.bmp", "*.txt", "*.res", "*.ztmp"],
    "enabled": true
  }
]
```

> **The FastDL docroot is an ENTRY in this file, so the fan-out count is one more than the
> fleet.** A Discord result or log line naming one target per game instance plus one is correct
> and not drift — count the enabled entries here, never infer the expected number from the
> instance count.

> **The FastDL entry names what may be PUBLISHED, not what may not.** A deny-list gates only
> the extensions somebody thought of, so the next `WatchPatterns` addition reaches the public
> docroot the moment it lands — which is what happened to `*.tga` on 2026-09-13. An allow-list
> stops a new extension at FastDL until someone adds it here. Filters also block deletes, so
> anything that reached FastDL before a filter existed has to be removed by hand.

> **The list has to be maintained, and that is the trade.** An asset type missing from it
> silently never publishes — no error, clients just 404. Re-check it whenever `WatchPatterns`
> widens. `*.ztmp` is in it deliberately: those are compressed FastDL assets clients fetch.

> **It is also what keeps a config out of the public docroot.** `*.ini` and `*.cfg` are in
> `WatchPatterns` and absent from the list above, so the allow-list is the only thing holding
> them back — not a property of config files, and not luck. Adding either here starts
> publishing fleet config to anyone who can fetch it.

> **Patterns match a whole extension**, so a backup such as `dodserver.cfg.bak-<date>` matches
> nothing in the list and is therefore not published. Keep backups out of the watch directory
> anyway. A binary older than 1.2.0 ignores both `includePatterns` and `excludePatterns` without
> complaint, so rolling back below it publishes the whole watch tree even though `servers.json`
> still carries the key — the startup log is the only place that shows which filter loaded.

> **`<DISTRIBUTOR_KEY_PATH>` is a placeholder** — the real path is whatever the live
> `servers.json` on the data server says. It is deliberately not written here: this repo is
> public, and the key must live **outside every web- or FTP-served directory** (docroots,
> FTP chroots, anything a vhost or `vsftpd` can reach). A deploy key readable through a
> served path grants the whole fleet to anyone who can fetch it.

## Service Management
```bash
sudo systemctl start ktp-file-distributor
sudo systemctl stop ktp-file-distributor
sudo systemctl status ktp-file-distributor
sudo journalctl -u ktp-file-distributor -f
```

## How It Works
1. Place files in watch directory (e.g., `/home/dod/distribute/maps/dod_example.bsp`)
2. Service detects changes, waits 5 seconds for debounce
3. Uploads to every enabled server whose `includePatterns`/`excludePatterns` accept the path, in parallel; deletes (renames included) are held `DeleteHoldMinutes` (10 by default) from when Discord accepted their warning, and wait while it cannot be posted
4. Sends Discord notification with results; failed (target, path) pairs go to `retry-queue.json` and are retried every 5 minutes, with one red embed when a pair first fails and one when it lands or is dropped
5. A change event whose bytes a target already holds (`chmod`, `chown`, `touch`) is not sent to it; `--resend <path|prefix>` sends regardless (`--dry-run` previews; more than 5 files need `--yes`). Removal, rename (a held delete) and event-only shipping remain: README § What editing the watch tree does

## SSH Access

For data server deployment/management, use Python/Paramiko:

**Server Credentials:**
| Server | Host | User | Password |
|--------|------|------|----------|
| Data Server | <DATA_SERVER_IP> | root | (SSH key auth) |

See `N:\Nein_\KTP Git Projects\CLAUDE.md` for paramiko SSH documentation.

## Related
- Game Servers: Atlanta (<ATL_BM_GAME_IP>), Dallas (<DAL_GAME_IP>), Denver (<DEN_GAME_IP>), New York (<NYC_GAME_IP>), Chicago (<CHI_GAME_IP>)
- Data Server: <DATA_SERVER_IP>
- FastDL URL (the game servers' `sv_downloadurl`): https://fastdl.ktpdod.com/dod/
