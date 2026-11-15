# Nexis ghost schedulers (draft for the lander)

Two commands of `nexutils`, each with its own lock blob and schedule:

| pass | command | lock blob (in the container, or inside the URI's prefix) | what it does |
|---|---|---|---|
| ghost | `dehydrate` | `nexis/locks/ghost.lock` | full listing; ghosts active blobs older than `--expiry`; sets `ghostd_keepalive_due` |
| keep-alive | `keepalive` | `nexis/locks/keepalive.lock` | Find Blobs by Tags, one Put Block + one Set Tags per due ghost |

Common options: `--runner <name>` (recorded on the lock), `--only-if-stale <duration>` (exit 0 without working when the lock's
`last_success` is newer). A run takes a 60 s lease on the lock blob; if somebody else holds it, it exits 0 ("held by another runner").
`dehydrate --refresh-interval` and `--refresh-batches` are still accepted but ignored, so existing unit files keep working until updated.

Exit codes of `keepalive`: 0 ok; 1 a ghost's last keep-alive is older than 6 days (or a ghost failed); 2 lease lost, stopped.
`last_success` is only written on exit 0, so fallback schedulers keep trying while the primary is failing.

## Schedulers

| | runner | ghost pass | keep-alive |
|---|---|---|---|
| Primary: VPS systemd | `hexad-vps` | every 30 min, no `--only-if-stale` | daily, no `--only-if-stale` |
| Fallback 1: Azure DevOps pipeline 80 | `ado-refresh-drives` | hourly, `--only-if-stale 2h` | hourly, `--only-if-stale 30h` |
| Fallback 2: GitHub Actions (separate repo) | `github-actions` | every 3 h, `--only-if-stale 6h` | every 3 h, `--only-if-stale 48h` |

Files: `systemd/`, `azure-devops/refresh-drives.yml`, `github/` (workflow + README).
The existing `nexis-dehydrate@` units live in `Q:\src\workspace\medius-vps` and are not in this repo: replace them with the
two unit pairs in `systemd/` (same `/etc/nexis/<drive>.env` pattern, see the comments there), then
`systemctl disable --now nexis-dehydrate@<drive>.timer` and enable the new timers.

## Cross-check: is every scheduler alive?
Each run, including one that skips on `--only-if-stale`, writes `last_run_<runner>` (runner name with non-alphanumerics as `_`) on the pass's lock blob,
next to `last_success`, `runner` and counts (a skipped run costs 4 calls: acquire, read, write, release; it does nothing if someone holds the lease).
The keep-alive summary prints `RUNNERS keepalive: this=… others: name=<time> (<h> ago); …` and `WARN keepalive: runner X last ran …, more than 3 days ago`
(or "has never run" for a name in `--expected-runners`). It is a warning only: the exit code stays 0, the keep-alive itself is fine.
Alert on `WARN` lines of the VPS keep-alive unit. Inactivity guards per scheduler: see `github/README.md` and the header of `azure-devops/refresh-drives.yml`.

## Transactions per pass (N ghosts, M blobs in the container, B GiB per ghost, P = 5000 per list/find page)

| | old | new |
|---|---|---|
| refresh of one ghost | 7 + B | 2 (Put Block + Set Tags) |
| every 30-min run, ghosts that are not due | listing of the container with metadata+tags: ceil(M/P) | 0 (ghost pass: ceil(M/P) listing; keep-alive runs daily) |
| second listing with snapshots and versions, every run | ceil(M/P) | only when the run created a snapshot or saw a stuck transition |
| keep-alive pass | - | ceil(N/P) Find + 2 per due ghost + lock: 1-2 reads, 1 acquire, 1 renew per batch of 50, 1 metadata, 1 release |

Steady state over 5 days: old ~ N(7+B) per refresh interval plus 2 listings x 48 runs/day; new = 2N per 5 days plus
~1 find page + ~6 lock calls per daily keep-alive run. Example N = 1000 ghosts of 20 GiB, 3d refresh: old ~27,000 per 3 days
on refresh alone; new 2,000 per 5 days.

Note: the keep-alive pass uses ONE Find Blobs by Tags query for all ghosts (state = ghost), not a query on the due tag alone: it needs
every ghost's tags to find ghosts that have no due tag yet (made before this change) and to report the oldest last keep-alive in the
summary. Tag queries cannot express "tag missing". Cost is ceil(N/5000) calls.

Requirement on the SAS: container SAS with read, write, delete, list, **tags (t) and filter (f)**. A SAS without them fails
(Set Tags and Find Blobs by Tags return 403).
