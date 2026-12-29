using System.Collections.Concurrent;
using System.CommandLine;
using System.CommandLine.IO;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Nexis.Azure.Utilities;

/// <summary>A ghost as found by Find Blobs by Tags: its name and the tags the query returned (Full: all of its tags).</summary>
public record GhostInfo(string Name, IReadOnlyDictionary<string, string> Tags, bool Full = false);

/// <summary>The blob operations the keep-alive pass needs. Real: <see cref="AzureGhostStore"/>; tests use a fake.</summary>
public interface IGhostStore
{
    /// <summary>All blobs tagged ghostd_state=ghost (one Find Blobs by Tags call per 5000 results).</summary>
    Task<IReadOnlyList<GhostInfo>> FindGhostsAsync(CancellationToken token);

    /// <summary>All tags of one blob (needed before Set Tags, which replaces them all); null when the blob is gone.</summary>
    Task<IReadOnlyDictionary<string, string>?> GetTagsAsync(string blobName, CancellationToken token);

    /// <summary>One Put Block of a tiny block with the given id. Does not change committed content.</summary>
    Task PutBlockAsync(string blobName, string blockId, CancellationToken token);

    /// <summary>Set Tags (replaces all tags) if the blob is still the same ghost. False when that condition no longer holds.</summary>
    Task<bool> SetTagsAsync(GhostInfo ghost, IDictionary<string, string> tags, CancellationToken token);

    /// <summary>The storage service's time, read once at the start of a pass (null: unavailable).</summary>
    Task<DateTimeOffset?> ServerTimeAsync(CancellationToken token);
}

public sealed class AzureGhostStore(BlobContainerClient Container, string? Prefix, TransactionCounter Tx) : IGhostStore
{
    // Find Blobs by Tags returns only the tags NAMED in the expression, and drops blobs lacking a named tag. The ">= ''" conditions
    // are always true for a present tag, so they bring the tags we need back with each result at no extra call.
    private static readonly string StateOnly = $"\"{Strings.state}\" = 'ghost'";

    // 2026-11-30: no keepalive_due any more (owner: each scanner decides from keepalive_time and its own interval)
    private static readonly string WithKeepAlive = StateOnly +
        $" AND \"{Strings.block_prefix}\" >= '' AND \"{Strings.keepalive_time}\" >= ''";

    public Task<DateTimeOffset?> ServerTimeAsync(CancellationToken token)
    {
        Tx.Count("GetProperties");
        return Helpers.ServerTimeAsync(Container.GetBlobClient(Prefix + KeepAlive.LockBlobName), token);
    }

    public async Task<IReadOnlyList<GhostInfo>> FindGhostsAsync(CancellationToken token)
    {
        var tagged = await QueryAsync(WithKeepAlive, token);
        var all = await QueryAsync(StateOnly, token);

        var result = new List<GhostInfo>(tagged.Values);
        // Ghosts without keep-alive tags (made before keep-alive existed): few and always due, so read their full tags once
        var legacy = all.Keys.Where(n => !tagged.ContainsKey(n)).ToList();
        var legacyInfos = new System.Collections.Concurrent.ConcurrentBag<GhostInfo>();
        await Parallel.ForEachAsync(legacy, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (name, ct) =>
        {
            var tags = await GetTagsAsync(name, ct);
            if (tags != null && tags.GetValueOrDefault(Strings.state) == "ghost")
            {
                legacyInfos.Add(new GhostInfo(name, tags, Full: true));
            }
        });
        result.AddRange(legacyInfos);
        return result;
    }

    private async Task<Dictionary<string, GhostInfo>> QueryAsync(string query, CancellationToken token)
    {
        var found = new Dictionary<string, GhostInfo>(StringComparer.Ordinal);
        await foreach (var page in Container.FindBlobsByTagsAsync(query, token).AsPages().WithCancellation(token))
        {
            Tx.Count("FindBlobsByTags");
            foreach (var item in page.Values)
            {
                // Container-wide query: drop everything outside the prefix here, before anything else is read or written
                if (Prefix == null || item.BlobName.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    found[item.BlobName] = new GhostInfo(item.BlobName, new Dictionary<string, string>(item.Tags));
                }
            }
        }

        return found;
    }

    public async Task<IReadOnlyDictionary<string, string>?> GetTagsAsync(string blobName, CancellationToken token)
    {
        try
        {
            Tx.Count("GetTags");
            return new Dictionary<string, string>((await Container.GetBlobClient(blobName).GetTagsAsync(cancellationToken: token)).Value.Tags);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    public async Task PutBlockAsync(string blobName, string blockId, CancellationToken token)
    {
        Tx.Count("PutBlock");
        await Container.GetBlockBlobClient(blobName).StageBlockAsync(blockId, new MemoryStream([(byte)'k']), cancellationToken: token);
    }

    public async Task<bool> SetTagsAsync(GhostInfo ghost, IDictionary<string, string> tags, CancellationToken token)
    {
        // Only write if every tag still has the value read (the ghost's full set): not hydrated or re-ghosted, and no other tag changed meanwhile (2026-11-30;
        // before, only state and block prefix were checked, so a tag another writer changed in between was put back to its old value)
        var condition = Helpers.ExactTagCondition(ghost.Tags) ?? $"\"{Strings.state}\" = 'ghost'";
        try
        {
            Tx.Count("SetTags");
            await Container.GetBlockBlobClient(ghost.Name).SetTagsAsync(tags, new BlobRequestConditions { TagConditions = condition }, token);
            return true;
        }
        catch (RequestFailedException e) when (e.Status is 404 or 412)
        {
            return false;
        }
    }
}

public static class KeepAlive
{
    public const string LockBlobName = "nexis/locks/keepalive.lock";

    /// <summary>Azure collects uncommitted blocks 7 days after the last Put Block; a pass must fail loudly before that.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(6);

    private const string BlockIdStem = "ka+keepalive";

    /// <summary>
    /// The fixed keep-alive block id for a blob whose Nexis blocks start with <paramref name="blockPrefix"/>: same length as
    /// those ids (prefix + 5 digits), and never starting with the prefix, so hydration does not commit it.
    /// </summary>
    public static string BlockId(string blockPrefix)
    {
        var length = blockPrefix.Length + 5;
        if (blockPrefix.Length == 0 || length % 4 != 0)
        {
            throw new InvalidOperationException($"Unsupported block prefix '{blockPrefix}': cannot derive a safe keep-alive block id");
        }

        var id = (BlockIdStem + new string('0', length)).Substring(0, length);
        if (id.StartsWith(blockPrefix, StringComparison.Ordinal))
        {
            id = "zz" + id.Substring(2);
        }

        return id;
    }
}

public class KeepAliveOperation(IConsole Console, CancellationToken token) : DriveOperationBase(Console, token)
{
    /// <summary>2026-11-30 (owner): 3 days (was 5): Azure collects uncommitted blocks 7 days after the last Put Block, so a ghost now has 4 days of slack.</summary>
    public TimeSpan KeepAliveInterval = ParseTimeSpan("3d");

    /// <summary>How many times a refused tag write (a tag changed since the read) is tried again on a fresh read of the same ghost.</summary>
    public const int TagRetries = 2;

    public int BatchSize = 50;

    public int Parallelism = 8;

    public bool DryRun;

    /// <summary>Summary-only output for public logs: counts, durations and runner names, never blob names, paths or URLs.</summary>
    public bool Quiet;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> errorKinds = new();

    public string Runner = Environment.MachineName;

    public TimeSpan? OnlyIfStale;

    /// <summary>Runners expected to run this pass (e.g. the fallbacks); warned about when never seen or not seen for 3 days.</summary>
    public string[] ExpectedRunners = [];

    public static readonly TimeSpan RunnerSilentAfter = TimeSpan.FromDays(3);

    /// <summary>Unset: the storage server's clock, read when the run starts (the machine's when it cannot be read).</summary>
    public Func<DateTimeOffset>? Clock;

    public TimeSpan RenewEvery = PassLease.DefaultRenewEvery;
    private IRunLog? runLog;

    public async Task<int> RunAsync()
    {
        var container = GetTargetContainerAndPrefix(out var prefix);
        var tx = new TransactionCounter();
        var ghosts = new AzureGhostStore(container, prefix, tx);
        // One lock per container; when the URI carries a prefix, the lock lives inside that prefix
        var locks = new AzureLockStore(container.GetBlockBlobClient(prefix + KeepAlive.LockBlobName), tx);
        // owner 2026-12-28: every "now" of a run is the storage server's time, carried on by a stopwatch
        if (Clock == null && await ServerClock.ReadAsync(container.GetBlobClient(prefix + KeepAlive.LockBlobName), token) is { } server) Clock = () => server.Now;
        try
        {
            return await RunAsync(ghosts, locks, DryRun ? null : new AzureRunLog(container, prefix, tx, Clock));
        }
        finally
        {
            Console.WriteLine($"transactions: {tx}");
        }
    }

    /// <summary>The pass with its stores supplied (tests pass fakes).</summary>
    public async Task<int> RunAsync(IGhostStore ghostStore, ILockStore lockStore, IRunLog? runLog = null)
    {
        this.runLog = runLog;
        Console = SummaryConsole.Wrap(Console, Quiet);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return await RunPassAsync(ghostStore, lockStore);
        }
        catch (Exception e) when (Quiet && e is not OperationCanceledException)
        {
            Console.WriteLine($"ERROR keepalive: {SummaryConsole.ErrorKind(e)}");
            return 1;
        }
        finally
        {
            Console.WriteLine($"duration: {watch.Elapsed.TotalSeconds:0.0}s");
        }
    }

    private Task<int> RunPassAsync(IGhostStore ghostStore, ILockStore lockStore)
    {
        var options = new PassOptions { Runner = Runner, OnlyIfStale = OnlyIfStale, RenewEvery = RenewEvery, Clock = Clock ?? (() => DateTimeOffset.UtcNow), RunLog = runLog };
        return PassRunner.RunAsync(lockStore, options, "keepalive", Console.WriteLine,
            (lease, ct) => WorkAsync(ghostStore, lease, ct), token);
    }

    private async Task<PassResult> WorkAsync(IGhostStore store, PassLease lease, CancellationToken ct)
    {
        // owner 2026-11-30: ONE server time for the whole scan: it decides what is due and is the keepalive_time written on every blob renewed
        var server = await store.ServerTimeAsync(ct);
        if (server == null) Console.WriteLine("keepalive: the storage server time could not be read; using this machine's clock");
        var now = (server ?? Clock?.Invoke() ?? DateTimeOffset.UtcNow).UtcDateTime;
        var ghosts = await store.FindGhostsAsync(ct);

        // lastKeepAlive per ghost: the keep-alive tag, else the old refresh time (its last Put Block); unknown counts as too old
        var last = new ConcurrentDictionary<string, DateTime?>();
        var due = new List<GhostInfo>();
        long bytesGhost = ghosts.Sum(g => DehydrateOperation.TagSize(g.Tags));
        int notDue = 0, legacy = 0;
        foreach (var g in ghosts)
        {
            // owner 2026-11-30: no stored due time; due = the last keep-alive is at least this scanner's interval older than the scan's server time
            var lastTime = TryTime(g.Tags, Strings.keepalive_time) ?? TryTime(g.Tags, Strings.last_refresh_time);
            last[g.Name] = lastTime;
            if (!g.Tags.ContainsKey(Strings.keepalive_time)) legacy++;
            if (lastTime == null || now - lastTime.Value >= KeepAliveInterval)
            {
                due.Add(g);
            }
            else
            {
                notDue++;
            }
        }

        due = due.OrderBy(g => last[g.Name] ?? DateTime.MinValue).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();

        int kept = 0, failed = 0, skipped = 0, tagsNotUpdated = 0;
        bool stopped = false;
        for (int i = 0; i < due.Count && !stopped; i += BatchSize)
        {
            // Authoritative lease check before each batch of writes
            if (!await lease.EnsureHeldAsync(ct))
            {
                stopped = true;
                break;
            }

            var batch = due.Skip(i).Take(BatchSize);
            await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Parallelism), CancellationToken = ct }, async (g, ct2) =>
            {
                if (!lease.IsHeld)
                {
                    stopped = true;
                    return;
                }

                try
                {
                    if (DryRun)
                    {
                        Console.WriteLine($"keepalive: dry run {g.Name}");
                        return;
                    }

                    var blockId = KeepAlive.BlockId(g.Tags.GetValueOrDefault(Strings.block_prefix, ""));
                    // Set Tags replaces all tags, so a due ghost needs its full set (the query returned only some); not-due ghosts cost nothing
                    var fullTags = g.Full ? g.Tags : await store.GetTagsAsync(g.Name, ct2);
                    if (fullTags == null || fullTags.GetValueOrDefault(Strings.state) != "ghost")
                    {
                        Interlocked.Increment(ref skipped);
                        return; // hydrated or deleted since the query
                    }

                    g = g with { Tags = fullTags, Full = true };
                    await store.PutBlockAsync(g.Name, blockId, ct2);

                    // The block is put: the blob's clock is reset and it IS kept alive. The tags below are only the record of it (owner 2026-11-30:
                    // "strictly a metadata thing"): a tag that cannot be written leaves the ghost due again next pass, and never fails the pass.
                    last[g.Name] = now;
                    Interlocked.Increment(ref kept);
                    try
                    {
                        var prefixRead = g.Tags.GetValueOrDefault(Strings.block_prefix, "");
                        for (int attempt = 0; ; attempt++)
                        {
                            var tags = new Dictionary<string, string>(g.Tags)
                            {
                                [Strings.keepalive_time] = now.ToString("o"),
                            };
                            tags.Remove(Strings.keepalive_due);   // the old due tag goes with the next write (2026-11-30)
                            if (await store.SetTagsAsync(g, tags, ct2)) break;

                            // A tag changed since the read (the write was refused, nothing was overwritten). Read again: still the same ghost -> write
                            // over the fresh set (at most TagRetries more times); hydrated, re-ghosted or gone -> nothing to record, stop.
                            var fresh = attempt < TagRetries ? await store.GetTagsAsync(g.Name, ct2) : null;
                            if (fresh == null || fresh.GetValueOrDefault(Strings.state) != "ghost" || fresh.GetValueOrDefault(Strings.block_prefix, "") != prefixRead)
                            {
                                Interlocked.Increment(ref tagsNotUpdated);
                                Console.WriteLine($"keepalive: {g.Name} changed during the pass; block put, tags left alone");
                                break;
                            }

                            g = g with { Tags = fresh, Full = true };
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref tagsNotUpdated);
                        Console.WriteLine($"keepalive: {g.Name}: block put, tags not updated ({SummaryConsole.ErrorKind(e)})");
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Interlocked.Increment(ref failed);
                    errorKinds.AddOrUpdate(SummaryConsole.ErrorKind(e), 1, (_, v) => v + 1);
                    Console.WriteLine($"keepalive: FAILED {g.Name}: {e.Message}");
                }
            });
        }

        // Summary across ALL ghosts
        var lasts = last.Values.ToList();
        var oldest = lasts.Any(l => l == null) ? null : lasts.Min();
        var stale = lasts.Count(l => l == null || now - l.Value > KeepAlive.MaxAge);
        var oldestText = lasts.Count == 0 ? "none" : oldest?.ToString("o") ?? "unknown";
        var ageText = oldest == null ? "unknown" : (now - oldest.Value).TotalDays.ToString("0.00") + "d";
        Console.WriteLine(
            $"SUMMARY keepalive: ghosts={ghosts.Count} bytes_ghost={bytesGhost} due={due.Count} kept_alive={kept} not_due={notDue} legacy_tagged={legacy} " +
            $"skipped={skipped} failed={failed} tags_not_updated={tagsNotUpdated} stale_over_6d={stale} oldest_last_keepalive={oldestText} oldest_age={ageText}" +
            (stopped ? " STOPPED_LEASE_LOST" : "") + (DryRun ? " DRY_RUN" : ""));

        if (!errorKinds.IsEmpty)
        {
            Console.WriteLine("ERRORS keepalive: " + string.Join(" ", errorKinds.OrderBy(e => e.Key).Select(e => $"{e.Key}={e.Value}")));
        }

        ReportRunners(lease.InitialMetadata, now);

        var counts = new Dictionary<string, string>
        {
            ["ghosts"] = ghosts.Count.ToString(),
            ["bytes_ghost"] = bytesGhost.ToString(),
            ["kept_alive"] = kept.ToString(),
            ["failed"] = failed.ToString(),
            ["tags_not_updated"] = tagsNotUpdated.ToString(),
            ["stale"] = stale.ToString(),
            ["oldest_keepalive"] = oldestText,
        };
        var exit = stopped ? 2 : (stale > 0 || failed > 0) ? 1 : 0;
        if (DryRun && exit == 0) exit = 0;
        return new PassResult(exit, counts);
    }

    /// <summary>Cross-check: when each known runner was last seen on this lock; warn for one silent for 3 days (a fallback that was disabled).</summary>
    private void ReportRunners(IReadOnlyDictionary<string, string> metadata, DateTime now)
    {
        var seen = metadata.Where(kv => kv.Key.StartsWith(PassRunner.LastRunPrefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => TryTime(metadata, kv.Key), StringComparer.OrdinalIgnoreCase);
        foreach (var name in ExpectedRunners) seen.TryAdd(PassRunner.RunnerKeyName(name), null);
        var self = PassRunner.RunnerKeyName(Runner);
        seen.Remove(self);

        var parts = seen.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv =>
            $"{kv.Key.Substring(PassRunner.LastRunPrefix.Length)}={(kv.Value is { } t ? t.ToString("o") + " (" + (now - t).TotalHours.ToString("0.0") + "h ago)" : "never")}");
        Console.WriteLine($"RUNNERS keepalive: this={Runner} now={now:o}" + (seen.Count > 0 ? "; others: " + string.Join("; ", parts) : "; no other runner seen"));
        foreach (var kv in seen.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (kv.Value is not { } t || now - t > RunnerSilentAfter)
            {
                Console.WriteLine($"WARN keepalive: runner {kv.Key.Substring(PassRunner.LastRunPrefix.Length)} " +
                    (kv.Value is { } t2 ? $"last ran {t2:o}, more than 3 days ago" : "has never run") + ": its scheduler may be disabled");
            }
        }
    }

    private static DateTime? TryTime(IReadOnlyDictionary<string, string> tags, string key) =>
        tags.TryGetValue(key, out var v) && DateTime.TryParse(v, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
            ? t.ToUniversalTime() : null;
}
