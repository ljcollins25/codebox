# nexis-keepalive.yml (draft, for a separate repo the owner picks)

Not part of codebox: copy `nexis-keepalive.yml` to `.github/workflows/` of the chosen repo. It downloads the released `nexutils` binary
from codebox's releases (no codebox source needed) and runs the ghost pass and the keep-alive for the three containers every 3 hours
with `--only-if-stale 6h` (ghost) and `48h` (keep-alive), `--runner github-actions`.

## Secrets it needs (do not exist yet; the owner creates them)
- `MEDIA_JPE_SAS_URL`, `MEDIA_WUS2_SAS_URL`, `MEDIA_WUS_SAS_URL`: container SAS URLs with read, write, delete, list, tags (t) and filter (f).
- `CODEBOX_RELEASE_TOKEN`: token that can read codebox releases (codebox is private). Release asset name `nexutils-linux-x64` is an assumption.

## Keeping it enabled
GitHub's docs say: "In a public repository, scheduled workflows are automatically disabled when no repository activity has occurred in 60 days."
They do not define "activity" and do not say whether a push to a non-default branch counts (checked 2026-11-15), so the workflow does not rely on it:
- **Weekly heartbeat commit** of `heartbeat/last-run.txt` (UTC time plus the last SUMMARY/RUNNERS/WARN lines) to the default branch, with the
  workflow's `GITHUB_TOKEN` (`contents: write`). About 52 small commits a year in this separate repo. A default-branch branch-protection rule must allow it.
- The same step calls the enable-workflow API (`actions: write`), which is harmless on an enabled workflow.
- The first step fails the run visibly (red run, email) when a secret is missing.
- A private repo is not subject to the 60-day rule; prefer one.
- **Cross-check from outside:** every run, even a skipped one, records `last_run_github_actions` on each container's lock blob. The keep-alive
  summary of the VPS and ADO runs prints when each runner was last seen (`RUNNERS keepalive: …`) and a `WARN` line when one has been silent for 3 days.
  Pass `--expected-runners hexad-vps ado-refresh-drives github-actions` so a runner that never ran is warned about too.
