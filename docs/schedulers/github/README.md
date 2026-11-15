# nexis-keepalive.yml (draft, for a separate repo the owner picks)

Not part of codebox: copy `nexis-keepalive.yml` to `.github/workflows/` of the chosen repo. It downloads the released `nexutils` binary
from codebox's releases (no codebox source needed) and runs the ghost pass and the keep-alive for the three containers every 3 hours
with `--only-if-stale 6h` (ghost) and `48h` (keep-alive), `--runner github-actions`.

## Secrets it needs (do not exist yet; the owner creates them)
- `MEDIA_JPE_SAS_URL`, `MEDIA_WUS2_SAS_URL`, `MEDIA_WUS_SAS_URL`: container SAS URLs with read, write, delete, list, tags (t) and filter (f).
- `CODEBOX_RELEASE_TOKEN`: token that can read codebox releases (codebox is private). Release asset name `nexutils-linux-x64` is an assumption.

## Keeping it enabled
GitHub disables scheduled workflows in public repos after 60 days without repo activity. Guards:
- the first step fails the run visibly (red run, email) when any secret is missing;
- the last step pushes an empty commit to a `heartbeat` branch when the previous one is older than 20 days (that counts as activity);
- a private repo is not affected by the 60-day rule, so prefer one;
- also watch for it from outside: the VPS/ADO runs keep `last_success` fresh, and a stale lock metadata on a container (older than
  48 h) means all schedulers are down.
