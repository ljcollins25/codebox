# nexis-keepalive.yml (draft; goes in refops-analysis/refops, not codebox)

Copy `nexis-keepalive.yml` to `.github/workflows/` of **refops-analysis/refops** (public; today it only has README.md and `run.yml`, last commit Aug 2025,
so any scheduled workflow there is already disabled for inactivity: **after adding the file, enable the workflows under Actions and run it once with "Run workflow"**,
and the first heartbeat commit then keeps it alive). It downloads the released `nexutils` binary from codebox's releases (no codebox source needed) and, every 3 hours,
runs the ghost pass (`--only-if-stale 6h`) and keep-alive (`--only-if-stale 48h`) for the three containers, `--runner github-actions`.

## Secrets (repo secrets in refops; they do not exist yet, the owner creates them)
- `MEDIA_JPE_SAS_URL`, `MEDIA_WUS2_SAS_URL`, `MEDIA_WUS_SAS_URL`: container SAS URLs with read, write, delete, list, tags (t) and filter (f).
- `CODEBOX_RELEASE_TOKEN`: a token that can read codebox releases (codebox is private). The release asset name `nexutils-linux-x64` is an assumption.

## Public repo, public logs
Anyone can read the Actions logs. Safeguards:
- Every `nexutils` call uses **`--quiet`**: only whitelisted lines are printed (`SUMMARY`, `RUNNERS`, `WARN`, `ERROR(S)`, `PASS`, `transactions:`, `duration:`): counts, durations, runner names and error kinds like
  `RequestFailedException[403/AuthorizationFailure]`. Blob names, paths, container URLs, SAS and exception messages never reach the log, even from a code path that prints them (the filter is a whitelist, covered by tests).
- No `set -x`; the URLs only live in step env, and secrets are masked by GitHub as a second line of defence only.
- Triggers are `schedule` and `workflow_dispatch` only, never `pull_request`/`pull_request_target`, so forks cannot reach the secrets. Both jobs also require `github.repository == 'refops-analysis/refops'`.
- `permissions: contents: read` for the run job; `contents: write` only for the heartbeat job. Use a dedicated Environment or leave Actions' "Allow GitHub Actions to create PRs" untouched; protect nothing else needed.
- The workflow's repo secrets are not given to workflows triggered from forks' pull requests; no such trigger exists here anyway.

## Keeping it enabled (the heartbeat)
GitHub's docs: "In a public repository, scheduled workflows are automatically disabled when no repository activity has occurred in 60 days." They do not define
"activity" or say whether a push to a non-default branch counts (checked 2026-11-15), so the workflow does not rely on that:
- Once a week the **heartbeat job** commits `heartbeat/last-run.txt` (UTC time, run result and the quiet summary: counts only) to the default branch of refops with `GITHUB_TOKEN`.
  About 52 small commits a year in a repo that exists for this. Default-branch protection must allow `github-actions[bot]` to push.
- The heartbeat job runs even when the run job failed, so a failing run does not let the schedule lapse.
- The first step fails the run visibly (red run, email) when a secret is missing.
- Cross-check from outside: every run, even a skipped one, records `last_run_github_actions` on each container's lock blob. The VPS and ADO keep-alive summaries print when each runner
  was last seen (`RUNNERS keepalive: …`) and `WARN` when one has been silent for 3 days; `--expected-runners` also catches one that never ran.
