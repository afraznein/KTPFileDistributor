# Syncing Files to New Servers

When adding a new server to `servers.json`, existing files won't automatically sync. KTPFileDistributor only distributes files as they're dropped/changed - it doesn't compare destinations.

Use these rsync commands to do an initial sync from the data server.

---

## Prerequisites

1. SSH key authentication configured (same key used by KTPFileDistributor)
2. Run commands as `ftpuser` or with access to the private key at `<DISTRIBUTOR_KEY_PATH>`

---

## Quick Reference

Replace `<HOST>` and `<PORT>` with the target server IP and game port:

```bash
# Full dod folder
rsync -avz --progress \
  -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
  /var/www/fastdl/dod/ \
  dodserver@<HOST>:/home/dodserver/dod-<PORT>/serverfiles/dod/

# Plugins only
rsync -avz --progress \
  -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
  /var/www/fastdl/dod/addons/ktpamx/plugins/ \
  dodserver@<HOST>:/home/dodserver/dod-<PORT>/serverfiles/dod/addons/ktpamx/plugins/

# Maps only
rsync -avz --progress \
  -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
  /var/www/fastdl/dod/maps/ \
  dodserver@<HOST>:/home/dodserver/dod-<PORT>/serverfiles/dod/maps/
```

---

## Active Servers

| Server | IP | Ports |
|--------|----|-------|
| Atlanta Baremetal | <ATL_BM_GAME_IP> | 27015-27019 |
| Dallas | <DAL_GAME_IP> | 27015-27019 |
| Denver | <DEN_GAME_IP> | 27015-27019 |
| New York | <NYC_GAME_IP> | 27015-27019 |
| Chicago | <CHI_GAME_IP> | 27015-27018 |

Real addresses resolve in the private root context, per the placeholder convention
in `CLAUDE.md`. **Chicago runs four instances, not five** — the `for port in 27015
… 27019` idiom in the examples below must be trimmed to `27015 … 27018` there.
Fleet total is 24 instances across 5 hosts.

**Example — sync all 5 instances on Atlanta:**
```bash
for port in 27015 27016 27017 27018 27019; do
  rsync -avz --progress \
    -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
    /var/www/fastdl/dod/ \
    dodserver@<ATL_BM_GAME_IP>:/home/dodserver/dod-$port/serverfiles/dod/
done
```

**Example — sync all 5 instances on Dallas:**
```bash
for port in 27015 27016 27017 27018 27019; do
  rsync -avz --progress \
    -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
    /var/www/fastdl/dod/ \
    dodserver@<DAL_GAME_IP>:/home/dodserver/dod-$port/serverfiles/dod/
done
```

**Example — sync all 5 instances on Denver:**
```bash
for port in 27015 27016 27017 27018 27019; do
  rsync -avz --progress \
    -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
    /var/www/fastdl/dod/ \
    dodserver@<DEN_GAME_IP>:/home/dodserver/dod-$port/serverfiles/dod/
done
```

---

## Dry Run

Add `-n` flag to preview without transferring:

```bash
rsync -avzn --progress \
  -e "ssh -i <DISTRIBUTOR_KEY_PATH>" \
  /var/www/fastdl/dod/ \
  dodserver@<ATL_BM_GAME_IP>:/home/dodserver/dod-27015/serverfiles/dod/
```

---

## After Sync

1. Add the new server to `/opt/ktp-file-distributor/servers.json`
2. Restart the service: `sudo systemctl restart ktp-file-distributor`
3. Pin the new target's `hostKeySha256` before step 2, or restart again after pinning: nothing is sent to an unpinned
   target. The `--verify` in step 4 names the fingerprint it offered; check it on the host with
   `ssh-keygen -lf /etc/ssh/ssh_host_<type>_key.pub`.
4. Run `sudo /opt/ktp-file-distributor/KTPFileDistributor --verify --server "<name>"`, then
   `sudo -u ftpuser /opt/ktp-file-distributor/KTPFileDistributor --resend <path or prefix>` (`--dry-run` first) for what it
   reports missing. FastDL carries no `.cfg` or `.ini`, so expect those. `--resend` sends to every target, not
   only the new one.
5. Future file drops will automatically distribute to all enabled servers

**A host rebuilt at the same address under the same name needs step 4 too.** The service still counts it as
holding everything it was sent before, so re-saving or touching a file does not send it there. A target
whose host, port or `remoteBasePath` changed is noticed at the restart and counts as holding nothing. That is a
text comparison: writing the same host as a name instead of an address counts as a change too, and the next
`chown` or `touch` then sends those files to it again.
