# Nexis.Azure.Utilities (nexutils)

## `.ghostignore.json`: prefixes that `dehydrate` never ghosts

Put `.ghostignore.json` at the scan root: the top of the container when `--uri` names a container, or the top of the path when it names a container path (prefix `index/` means `index/.ghostignore.json`).

```json
{
  "version": 1,
  "ignore": {
    "prefixes": ["jobs/"]
  }
}
```

- `ignore.prefixes`: case-sensitive, ordinal "starts with" on the blob name relative to the scan root. Unknown fields are ignored.
- Read once per dehydrate pass. No file (404): nothing is ignored.
- A file that does not parse, has a `version` newer than this Nexis supports, or cannot be read (anything but 404): that pass ghosts nothing (not even re-ghosting a dirty ghost), prints one `ERROR ghost: ...` line and exits 1 at the end. `keepalive` never reads the file and is unaffected.
- The file itself is never ghosted. Blobs under an ignored prefix are counted as `ignored` in the summary.
- Ghosts that already exist under an ignored prefix are still kept alive by `keepalive` (tag query, not the listing); dehydrate treats them as it does today. They are not hydrated back.
- Independently of the file, non-block blobs (append, page) are skipped and counted as `not-block`.

`--quiet` summary: `SUMMARY ghost: blobs=N ghosted=N hydrated=N failed=N ignored=N not-block=N`.
