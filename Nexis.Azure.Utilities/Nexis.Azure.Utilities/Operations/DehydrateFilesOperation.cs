using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.CommandLine;
using System.CommandLine.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.ContractsLight;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Nikse.SubtitleEdit.Core.Common;

namespace Nexis.Azure.Utilities;

public class DehydrateOperation(IConsole Console, CancellationToken token) : DriveOperationBase(Console, token)
{
    // Deprecated and ignored
    public int RefreshBatches = 5;

    public long? MinDehydrationSize;

    public Uri? DirectoryUri;

    public bool DryRun;

    /// <summary>Summary-only output for public logs: counts, durations and runner names, never blob names, paths or URLs.</summary>
    public bool Quiet;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> errorKinds = new();

    //public bool Force;

    // Set to zero to delete ephemeral snapshots immediately
    public TimeSpan EphemeralSnapshotDeleteDelay = ParseTimeSpan("5m");

    // Ghosts are kept alive by the separate keep-alive pass (KeepAliveOperation); the ghost pass only sets the first due time.
    public TimeSpan KeepAliveInterval = ParseTimeSpan("3d");   // unused since 2026-11-30: a new ghost gets only keepalive_time (the pass start server time); the keepalive pass decides when it is due

    // Deprecated: accepted so that existing unit files keep working, no longer used (refresh became the keep-alive pass)
    public TimeSpan? RefreshInterval;

    public string Runner = Environment.MachineName;

    public TimeSpan? OnlyIfStale;

    public const string LockBlobName = "nexis/locks/ghost.lock";

    /// <summary>Unset: the storage server's clock.</summary>
    public Func<DateTimeOffset>? Clock;

    private Func<DateTimeOffset> clock = null!;

    // Set to zero to force staging of active blobs
    public required PastTime Expiry = PastTime.Parse("1h");

    // Expiry counted from the clock once, at the start of the pass
    private DateTimeOffset cutoff;

    /// <summary>Files handled at once. Not the processor count: the storage service does the copying, this machine only waits for it.</summary>
    public int Parallelism = 16;

    public record Stats
    {
        public long TotalSize;

        public long TotalPageSize;

        public long TotalFileSize;

        public int BlobCount;
    }

    public async Task<int> RunAsync()
    {
        Console = SummaryConsole.Wrap(Console, Quiet);
        var watch = Stopwatch.StartNew();
        try
        {
            return await RunLockedAsync();
        }
        catch (Exception e) when (Quiet && e is not OperationCanceledException)
        {
            Console.WriteLine($"ERROR ghost: {SummaryConsole.ErrorKind(e)}");
            return 1;
        }
        finally
        {
            Console.WriteLine($"duration: {watch.Elapsed.TotalSeconds:0.0}s");
        }
    }

    private async Task<int> RunLockedAsync()
    {
        var container = GetTargetContainerAndPrefix(out var lockPrefix);
        var tx = new TransactionCounter();
        var locks = new AzureLockStore(container.GetBlockBlobClient(lockPrefix + LockBlobName), tx);
        // owner 2026-12-28: every "now" of a run is the storage server's time, from the first answer about the lock blob
        clock = Clock ?? (() => locks.ServerNow);
        var options = new PassOptions { Runner = Runner, OnlyIfStale = OnlyIfStale, Clock = clock, RunLog = DryRun ? null : new AzureRunLog(container, lockPrefix, tx, clock) };
        if (RefreshInterval != null)
        {
            Console.WriteLine("dehydrate: --refresh-interval is deprecated and ignored; keep-alive is the separate 'keepalive' command");
        }

        return await PassRunner.RunAsync(locks, options, "ghost", Console.WriteLine, (lease, ct) => RunPassAsync(lease), token);
    }

    private async Task<PassResult> RunPassAsync(PassLease lease)
    {
        int ghosted = 0, hydrated = 0, failures = 0, ignored = 0, notBlock = 0, changed = 0;
        long bytesCommitted = 0, bytesGhost = 0, bytesIgnored = 0, bytesGhosted = 0, bytesHydrated = 0;
        var stats = new Stats();
        BlobContainerClient targetBlobContainer = GetTargetContainerAndPrefix(out var prefix);
        // owner 2026-11-30: the times written into tags are the storage server's, read once at the start of the scan (a new ghost's
        // keepalive_time is this, a little before its blocks were staged: it comes due a little early, never late)
        var passStart = clock();
        Timestamp passTime = passStart.UtcDateTime;
        cutoff = Expiry.At(passStart);

        var fileContainer = GetTargetContainerAndPrefix(out var filePrefix, DirectoryUri).FluidSelect(c => DirectoryUri == null ? null : c);

        if (targetBlobContainer.AccountName.EqualsIgnoreCase(fileContainer?.AccountName) &&
            targetBlobContainer.Name.EqualsIgnoreCase(fileContainer?.Name))
        {
            throw new Exception("Cannot use same container for meta size blobs");
        }

        var targetFiles = await fileContainer?.FluidSelect(c => c.GetBlobsAsync(BlobTraits.Metadata | BlobTraits.Tags, prefix: prefix, cancellationToken: token)
            .ToDictionaryAsync(b => new BlobRelativePath(b.Name, prefix), b => BlobDataEntry.From(b)));

        targetFiles ??= new Dictionary<BlobRelativePath, BlobDataEntry>();

        var step = Stopwatch.StartNew();
        // Snapshots and old versions come in the same listing as the files: no second listing to clean them up
        var listedBlobs = await targetBlobContainer.GetBlobsAsync(BlobTraits.Metadata | BlobTraits.Tags, BlobStates.Snapshots | BlobStates.Version, prefix: prefix, cancellationToken: token)
            .Where(b => !b.Name.StartsWith(prefix + "nexis/locks/", StringComparison.Ordinal))
            .OrderBy(b => b.Name).ToListAsync();
        var targetBlobs = listedBlobs.Where(b => !IsSnapshotOrOldVersion(b)).ToList();
        var snapshots = listedBlobs.Where(IsSnapshotOrOldVersion).ToList();
        var listSeconds = Seconds(step);
        // Key: a snapshot id, or a blob name to retain all snapshots of that blob
        var snapshotPolicy = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        // .ghostignore.json at the scan root: one GET per pass.
        // A file we cannot trust or read: ghost nothing new this pass, but keep refreshing existing ghosts; exit non-zero at the end.
        var ignoreRules = await ReadIgnoreRulesAsync(targetBlobContainer, prefix);
        if (ignoreRules.Error != null)
        {
            Console.WriteLine($"ERROR ghost: {ignoreRules.Error}; nothing will be ghosted this pass (keepalive is unaffected)");
        }


        using var progress = Helpers.ReportProgressAsync(TimeSpan.FromSeconds(5), () =>
        {
            Console.WriteLine($"Stats: {stats}");
        });

        await Helpers.ForEachAsync(SingleThreaded ? 1 : Parallelism, FilterDirectories(targetBlobs), token, async (blob, token) =>
        {
            Stopwatch watch = Stopwatch.StartNew();
            var readTags = blob.Tags().ToImmutableDictionary();
            Exception? ex = null;
            var path = blob.Name;
            BlobRelativePath relativePath = new(path, prefix);
            var entry = BlobDataEntry.From(blob);
            BlobDataEntry fileEntry = default;
            bool hasFile = false;

            if (fileContainer != null)
            {
                hasFile = targetFiles.TryGetValue(relativePath, out fileEntry);
            }

            string operation = "";
            BlobState state = GetBlobState(blob);
            var logPrefix = $"[{state.ToString().PadRight(15, ' ')}] {GetName(path)}";
            // Retain referenced snapshots for EVERY listed blob, before any early return below (a transitioning blob's data is only in its snapshot)
            if (GhostIgnoreRules.SnapshotToRetain(readTags) is { } retainedSnapshot)
            {
                snapshotPolicy[retainedSnapshot] = DateTime.MaxValue;
            }
            // Empty without being a ghost: a snapshot may have the only data
            if (blob.Properties.ContentLength == 0 && state != BlobState.ghost) snapshotPolicy[path] = DateTime.MaxValue;

            // Byte totals over everything the listing returned (ignored prefixes and non-block blobs included); a ghost's committed length is 0, its data size is the ghostd_size tag.
            var listedLength = blob.Properties.ContentLength ?? 0;
            Interlocked.Add(ref bytesCommitted, listedLength);
            if (state == BlobState.ghost) Interlocked.Add(ref bytesGhost, TagSize(readTags));

            var candidate = ignoreRules.Classify(path, blob.Properties.BlobType, prefix);
            if (candidate == GhostCandidate.Ignored) Interlocked.Add(ref bytesIgnored, listedLength);
            if (candidate == GhostCandidate.IgnoreFile) return;
            if (candidate == GhostCandidate.NotBlock)
            {
                snapshotPolicy[path] = DateTime.MaxValue;
                Interlocked.Increment(ref notBlock);
                Console.WriteLine($"{logPrefix}: skipped, not a block blob");
                return;
            }
            // Existing ghosts under an ignored prefix (trusted file) keep today's handling; with an untrusted file nothing is ghosted.
            if (ignoreRules.LeaveAlone(candidate, state is BlobState.ghost or BlobState.transitioning))
            {
                snapshotPolicy[path] = DateTime.MaxValue;
                Interlocked.Increment(ref ignored);
                Console.WriteLine($"{logPrefix}: ignored (.ghostignore.json)");
                return;
            }

            try
            {
                Interlocked.Increment(ref stats.BlobCount);
                Interlocked.Add(ref stats.TotalSize, entry.EffectiveSize);
                Interlocked.Add(ref stats.TotalFileSize, fileEntry.EffectiveSize);
                Interlocked.Add(ref stats.TotalPageSize, entry.EffectivePageSize);
                bool requireHydrated = entry.EffectiveSize <= MinDehydrationSize;
                if (readTags.TryGetValue(Strings.snapshot, out var snapshotId))
                {
                    // Retain referenced snapshots
                    snapshotPolicy[snapshotId] = DateTime.MaxValue;
                }

                Console.WriteLine($"{logPrefix}: (Size={entry.EffectiveSize}, FileSize={fileEntry.EffectiveSize}, Snapshot={snapshotId})");

                //if (pageContainer != null && !targetPages.TryGetValue(blob.Name, )
                //{
                //    await 
                //}

                if (fileContainer != null)
                {
                    var filePath = relativePath.GetFullName(filePrefix);
                    var file = fileContainer.GetPageBlobClient(filePath);

                    if (!hasFile || (entry.EffectiveSize != 0 && fileEntry.EffectivePageSize != entry.EffectivePageSize))
                    {
                        await file.CreateAsync(entry.EffectivePageSize, new PageBlobCreateOptions()
                        {
                            Metadata = entry.Metadata
                        });
                    }
                }

                if (state == BlobState.active && requireHydrated)
                {
                    operation = "under dehydration threshold";
                    return;
                }
                else if (state == BlobState.active && (blob.Properties.ContentLength == 0 || blob.Properties.LastModified > cutoff))
                {
                    // Blob is committed and has zero length or was modified recently
                    // Leave active for now
                    operation = "recently active";
                    return;
                }
                else if (state == BlobState.ghost)
                {
                    Timestamp lastGhostTime = readTags.ValueOrDefault(Strings.last_refresh_time) ?? Timestamp.Zero;
                    if ((blob.Metadata()!.ValueOrDefault(Strings.dirty_time) ?? Timestamp.Zero) > lastGhostTime)
                    {
                        // The rclone FS marked the file dirty (i.e. has some leftover uncommitted blocks): re-ghost it
                    }
                    else if (!requireHydrated)
                    {
                        // Ghost: kept alive by the keep-alive pass, nothing to do here
                        operation = "ghost (kept alive by keepalive pass)";
                        return;
                    }
                }

                var blobClient = targetBlobContainer.GetBlockBlobClient(path);
                var fileSize = blob.Properties.ContentLength!.Value;

                // NOTE: We don't use <= here because MinDehydrationSize may be null in which case we can
                // always dehydrate
                operation = state == BlobState.active
                    ? "dehydrating file"
                    : "refreshing file";

                string tagCondition;
                if (readTags.TryGetValue(Strings.last_access, out var lastTouch))
                {
                    if (Timestamp.Parse(lastTouch) > cutoff)
                    {
                        operation = "recently touched";
                        return;
                    }

                    tagCondition = $"{Strings.last_access} = '{lastTouch}'";
                }
                else
                {
                    tagCondition = $"{Strings.last_access} = null";
                }

                if (DryRun)
                {
                    operation = "dry run";
                    return;
                }

                // Before writing: make sure the lock is still ours
                if (!lease.IsHeld || !await lease.EnsureHeldAsync(token))
                {
                    throw new InvalidOperationException("lease lost; not writing");
                }

                // Create snapshot
                var conditions = new BlobRequestConditions()
                {
                    IfMatch = blob.Properties.ETag,
                    TagConditions = tagCondition
                };

                //var headers = new BlobHttpHeaders()
                //{
                //    CacheControl = blob.Properties.CacheControl,
                //    ContentDisposition = blob.Properties.ContentDisposition,
                //    ContentEncoding = blob.Properties.ContentEncoding,
                //    ContentHash = blob.Properties.ContentHash,
                //    ContentLanguage = blob.Properties.ContentLanguage,
                //    ContentType = blob.Properties.ContentType,
                //};

                snapshotId = null;
                Timestamp operationTimestamp = clock().UtcDateTime;

                // active, snapshot and stage blocks
                // transitioning, stage blocks from snapshot
                // ghosted (but expired), commit blocks with operation prefix

                bool resumeStaged = false;
                Timestamp stagedAt = default;
                if (state == BlobState.active)
                {
                    // no precommit needed
                }
                else if (state == BlobState.transitioning)
                {
                    snapshotId = blob.Tags[Strings.snapshot];

                    if (snapshotId != null)
                    {
                        var snapshotExists = await blobClient.WithSnapshot(snapshotId).ExistsAsync(cancellationToken: token);
                        if (snapshotExists)
                        {
                            // A pass that staged every block but was refused at the final tag write (or stopped right there) left the blob
                            // transitioning with its blocks staged: finish it; clearing the block list again would discard them.
                            var staged = await blobClient.GetBlockListAsync(BlockListTypes.Uncommitted, cancellationToken: token);
                            resumeStaged = StagingComplete(readTags, staged.Value.UncommittedBlocks.Select(b => (b.Name, b.SizeLong)));
                            if (resumeStaged) Timestamp.TryParseBlockIdPrefix(readTags[Strings.block_prefix], out stagedAt);
                        }
                        else
                        {
                            state = BlobState.ghost;
                            readTags = readTags.SetItem(Strings.block_prefix, readTags.GetValueOrDefault(Strings.block_prefix, ""));
                            snapshotId = null;
                        }
                    }
                }

                if (state == BlobState.ghost)
                {
                    // Needs precommit
                    var hydratedEtag = await HydrateBlobAsync(blobClient, readTags, blob.Metadata, conditions, token);
                    conditions.IfMatch = hydratedEtag;

                    if (requireHydrated)
                    {
                        operation = "hydrating file";
                        Interlocked.Increment(ref hydrated);
                        Interlocked.Add(ref bytesHydrated, TagSize(readTags));
                        return;
                    }
                }

                bool isEmphemeralSnapshot = false;
                ImmutableDictionary<string, string> committedTags, tags;
                BlockBlobClient snapshotClient = null!;
                if (resumeStaged)
                {
                    // Blocks are staged under the tags' block_prefix and the blob's tags are exactly the ones read
                    committedTags = readTags;
                    fileSize = long.Parse(readTags[Strings.size]);
                    operation = "finishing ghosting (blocks already staged)";
                }
                else
                {
                if (snapshotId == null)
                {
                    var snapshot = await blobClient.CreateSnapshotAsync(conditions: conditions, cancellationToken: token);
                    snapshotId = snapshot.Value.Snapshot;
                    isEmphemeralSnapshot = true;
                }

                // Retain referenced snapshots
                snapshotPolicy[snapshotId] = DateTime.MaxValue;

                snapshotClient = blobClient.WithSnapshot(snapshotId);
                var snapshotLength = await snapshotClient.GetPropertiesAsync(cancellationToken: token).ThenAsync(r => r.Value.ContentLength);
                fileSize = snapshotLength;

                tags = RemoveCustomKeys(readTags, BlobState.transitioning)
                    .SetItem(Strings.size, snapshotLength.ToString())
                    .SetItem(Strings.block_prefix, operationTimestamp.ToBlockIdPrefix())
                    .SetItem(Strings.snapshot, snapshotId);

                // Clear block list and set Transitioning tag
                var commitResponse = await blobClient.CommitBlockListAsync([], new CommitBlockListOptions()
                {
                    Tags = tags,
                    Conditions = conditions,
                    Metadata = blob.Metadata
                    //HttpHeaders = headers
                },
                cancellationToken: token);

                // Copy content of file to blob store (block names should be sortable by order in blob)
                const long MAX_BLOCK_SIZE = 1 << 30; // 1gb
                var blocks = new List<string>();
                int blockId = 0;
                for (long offset = 0; offset < snapshotLength; offset += MAX_BLOCK_SIZE)
                {
                    var blockName = operationTimestamp.ToBlockId(blockId++);
                    var blockLength = Math.Min(MAX_BLOCK_SIZE, snapshotLength - offset);
                    await blobClient.StageBlockFromUriAsync(
                        base64BlockId: blockName,
                        sourceUri: snapshotClient.Uri,
                        options: new StageBlockFromUriOptions()
                        {
                            SourceRange = new HttpRange(offset, blockLength),
                        },
                        cancellationToken: token
                    );

                    blocks.Add(blockName);
                }

                committedTags = tags;
                }

                tags = RemoveCustomKeys(readTags, BlobState.ghost)
                    .SetItem(Strings.block_prefix, resumeStaged ? readTags[Strings.block_prefix] : operationTimestamp.ToBlockIdPrefix())
                    .SetItem(Strings.size, resumeStaged ? readTags[Strings.size] : fileSize.ToString())
                    .SetItem(Strings.last_refresh_time, passTime)
                    // Staging the blocks was the blob's last Put Block: the keep-alive clock starts then (now, or when resuming, at the
                    // staging time in the block prefix: an earlier pass put the blocks and they expire 7 days after that, not after this pass)
                    .SetItem(Strings.keepalive_time, resumeStaged ? stagedAt : passTime)
                    .Remove(Strings.keepalive_due);   // owner 2026-11-30: no stored due time; the keep-alive pass decides from keepalive_time

                // Blocks are left uncommitted intentionally so that blob is materialized on demand

                // 2026-11-30 (owner): the tag write only lands if every tag still has the value read at the start of this blob's pass, so a tag another
                // writer changed meanwhile is never put back; refused (412) = the blob changed while ghosting, counted as changed, no retry (the next pass decides again)
                // The condition is on the tags the blob has NOW: those the clearing commit wrote (it replaces the whole tag set and drops every ghostd_ tag
                // of the read), not the read tags. Those no longer match after the commit, which refused every blob that had a ghostd_ tag, on every pass.
                var finalCondition = FinalTagCondition(committedTags);
                Console.WriteLine($"{logPrefix}: Finalizing ghosting. Tag condition = \"{finalCondition}\"");
                await blobClient.SetTagsAsync(tags, new BlobRequestConditions()
                {
                    TagConditions = finalCondition
                }, cancellationToken: token);
                Interlocked.Increment(ref ghosted);
                Interlocked.Add(ref bytesGhosted, fileSize);

                if (isEmphemeralSnapshot)
                {
                    // Post-processing will wait some interval before deleting the ephemeral snapshot
                    // snapshotPolicy[snapshotId] = DateTime.UtcNow + EphemeralSnapshotDeleteDelay;
                }

                if (isEmphemeralSnapshot)
                {
                    try
                    {
                        await snapshotClient.DeleteAsync(cancellationToken: token);
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine($"{logPrefix}: Failed to delete snapshot {operation}:\n{exception.Message}");
                    }
                }
            }
            catch (RequestFailedException exception) when (exception.Status == 412)
            {
                // The blob changed after it was listed (a writer touched it): it is in use, so it is left for the next pass.
                // Not a failure: counting it as one kept every pass from recording last_success while the drive was busy.
                ex = exception;
                snapshotPolicy[path] = DateTime.MaxValue;
                Interlocked.Increment(ref changed);
            }
            catch (Exception exception)
            {
                ex = exception;
                snapshotPolicy[path] = DateTime.MaxValue;
                Interlocked.Increment(ref failures);
                errorKinds.AddOrUpdate(SummaryConsole.ErrorKind(exception), 1, (_, v) => v + 1);
            }
            finally
            {
                var result = ex == null ? "Success" : $"Failure\n\n{ex}\n\n";
                Console.WriteLine($"{logPrefix}: Completed {operation} in {watch.Elapsed}. Result = {result}");
            }
        });

        var fileSeconds = Seconds(step);

        // Those in the listing, so left by earlier passes: the staging snapshots of this pass are deleted right away
        if (!DryRun)
        {
            await DeleteOldSnapshotsAsync(targetBlobContainer, snapshots, snapshotPolicy);
        }
        var snapshotSeconds = Seconds(step);

        if (!errorKinds.IsEmpty)
        {
            Console.WriteLine("ERRORS ghost: " + string.Join(" ", errorKinds.OrderBy(e => e.Key).Select(e => $"{e.Key}={e.Value}")));
        }

        Console.WriteLine($"SUMMARY ghost: blobs={stats.BlobCount} ghosted={ghosted} hydrated={hydrated} failed={failures} ignored={ignored} not-block={notBlock} changed={changed} bytes_committed={bytesCommitted} bytes_ghost={bytesGhost} bytes_ignored={bytesIgnored} bytes_ghosted={bytesGhosted} bytes_hydrated={bytesHydrated} s_list={listSeconds} s_files={fileSeconds} s_snapshots={snapshotSeconds}");
        var counts = SummaryCounts(stats.BlobCount, ghosted, hydrated, failures, ignored, notBlock, changed, bytesCommitted, bytesGhost, bytesIgnored, bytesGhosted, bytesHydrated);
        // Where the time went: listing, the files, deleting old snapshots
        counts["s_list"] = listSeconds;
        counts["s_files"] = fileSeconds;
        counts["s_snapshots"] = snapshotSeconds;
        return new PassResult(failures > 0 || ignoreRules.Error != null ? 1 : 0, counts);
    }

    /// <summary>Whole seconds since the last call; starts the next step.</summary>
    private static string Seconds(Stopwatch step)
    {
        var s = Math.Round(step.Elapsed.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        step.Restart();
        return s;
    }

    /// <summary>The counts a successful pass writes into the lock blob's metadata. Metadata names must be C# identifiers:
    /// "not-block" made that write fail (400 InvalidMetadata) on every successful pass, so last_success was never recorded.</summary>
    public static Dictionary<string, string> SummaryCounts(long blobs, int ghosted, int hydrated, int failures, int ignored, int notBlock, int changed, long bytesCommitted = 0, long bytesGhost = 0, long bytesIgnored = 0, long bytesGhosted = 0, long bytesHydrated = 0) => new()
    {
        ["blobs"] = blobs.ToString(),
        ["ghosted"] = ghosted.ToString(),
        ["hydrated"] = hydrated.ToString(),
        ["failed"] = failures.ToString(),
        ["ignored"] = ignored.ToString(),
        ["not_block"] = notBlock.ToString(),
        ["changed"] = changed.ToString(),
        ["bytes_committed"] = bytesCommitted.ToString(),
        ["bytes_ghost"] = bytesGhost.ToString(),
        ["bytes_ignored"] = bytesIgnored.ToString(),
        ["bytes_ghosted"] = bytesGhosted.ToString(),
        ["bytes_hydrated"] = bytesHydrated.ToString(),
    };

    /// <summary>The ghostd_size tag as bytes; a missing, unparsable or negative value counts 0 (tags are strictly a metadata thing: never a failure).</summary>
    public static long TagSize(IReadOnlyDictionary<string, string>? tags) =>
        tags != null && tags.TryGetValue(Strings.size, out var text) && long.TryParse(text, out var size) && size > 0 ? size : 0;

    private async Task<GhostIgnoreRules> ReadIgnoreRulesAsync(BlobContainerClient container, string? prefix)
    {
        try
        {
            var content = await container.GetBlobClient(GhostIgnoreRules.FileBlobName(prefix)).DownloadContentAsync(token);
            return GhostIgnoreRules.FromContent(content.Value.Content.ToString());
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return GhostIgnoreRules.None;
        }
        catch (RequestFailedException e)
        {
            return GhostIgnoreRules.Untrusted($"{GhostIgnoreRules.FileName}: cannot be read (HTTP {e.Status})");
        }
    }

    /// <summary>
    /// Commits the uncommitted blocks of a ghosted blob (state=ghost) back into a committed, active blob.
    /// This is the single-blob hydrate step used by the dehydrate timer and by callers that need one blob.
    /// </summary>
    /// <returns>The ETag of the hydrated blob.</returns>
    public static async Task<ETag?> HydrateBlobAsync(
        BlockBlobClient blobClient,
        IReadOnlyDictionary<string, string> readTags,
        IDictionary<string, string>? metadata,
        BlobRequestConditions? conditions,
        CancellationToken token)
    {
        var blockPrefix = readTags[Strings.block_prefix];
        var currentBlockList = await blobClient.GetBlockListAsync(cancellationToken: token);
        var blocksToCommit = currentBlockList.Value.UncommittedBlocks
            .Where(b => b.Name.StartsWith(blockPrefix))
            .OrderBy(b => b.Name)
            .ToList();

        var totalSize = blocksToCommit.Sum(b => (long?)b.SizeLong) ?? 0;
        var expectedSize = readTags.GetValueOrDefault(Strings.size, "0");
        if (totalSize.ToString() != expectedSize)
        {
            throw new InvalidOperationException($"actual size ({totalSize}) != expected size ({expectedSize})");
        }

        var crsp = await blobClient.CommitBlockListAsync(
            base64BlockIds: blocksToCommit.Select(b => b.Name),
            options: new CommitBlockListOptions()
            {
                Tags = RemoveCustomKeys(readTags, BlobState.active),
                Conditions = conditions,
                Metadata = metadata,
            },
            cancellationToken: token);

        return crsp.Value.ETag;
    }

    /// <summary>
    /// Hydrates one blob if (and only if) it is currently a Nexis ghost. Returns true when it hydrated.
    /// </summary>
    public static async Task<bool> HydrateIfGhostAsync(BlockBlobClient blobClient, CancellationToken token)
    {
        var props = (await blobClient.GetPropertiesAsync(cancellationToken: token)).Value;
        var tags = (await blobClient.GetTagsAsync(cancellationToken: token)).Value.Tags;
        if (props.ContentLength != 0
            || !tags.TryGetValue(Strings.state, out var state)
            || state != nameof(BlobState.ghost))
        {
            return false;
        }

        var conditions = new BlobRequestConditions() { IfMatch = props.ETag };
        await HydrateBlobAsync(blobClient, tags.ToImmutableDictionary(), props.Metadata, conditions, token);
        return true;
    }

    /// <summary>The final tag write's condition: every tag the blob has now (the tags the clearing commit wrote) still has that value.</summary>
    public static string FinalTagCondition(IEnumerable<KeyValuePair<string, string>> tagsNow)
        => Helpers.ExactTagCondition(tagsNow) ?? $"{Strings.last_access} = null";

    /// <summary>True when the uncommitted blocks under the tags' block_prefix are all there: their sizes add up to the tags' size (above 0).</summary>
    public static bool StagingComplete(IReadOnlyDictionary<string, string> tags, IEnumerable<(string Name, long Size)> uncommitted)
    {
        // The staging time is read from the prefix (it starts the keep-alive clock of a finished blob): a prefix that does not parse means staging again
        if (!tags.TryGetValue(Strings.block_prefix, out var prefix) || !Timestamp.TryParseBlockIdPrefix(prefix, out _)) return false;
        if (!tags.TryGetValue(Strings.size, out var sizeText) || !long.TryParse(sizeText, out var size) || size <= 0) return false;
        return uncommitted.Where(b => b.Name.StartsWith(prefix, StringComparison.Ordinal)).Sum(b => b.Size) == size;
    }

    public static class TagNames
    {
        public const string LastAccess = Strings.last_access;
        public const string State = Strings.state;
    }

    private BlobState GetBlobState(BlobItem blob)
    {
        if (blob.Properties.ContentLength != 0)
        {
            return BlobState.active;
        }
        else if (blob.Tags().TryGetValue(Strings.state, out var stateValue)
            && Enum.TryParse<BlobState>(stateValue, out var state))
        {
            return state;
        }

        return BlobState.active;
    }

    /// <summary>False for the blob itself; with versioning on, that is its latest version.</summary>
    public static bool IsSnapshotOrOldVersion(BlobItem blob)
        => blob.Snapshot.IsNonEmpty() || (blob.VersionId.IsNonEmpty() && blob.IsLatestVersion != true);

    private async Task DeleteOldSnapshotsAsync(BlobContainerClient container, IReadOnlyList<BlobItem> snapshots, IReadOnlyDictionary<string, DateTime> snapshotPolicy)
    {
        await Helpers.ForEachAsync(!SingleThreaded, snapshots, token, async (blobItem, token) =>
        {
            string result = "Success";
            var blobClient = container.GetBlobClient(blobItem.Name);
            var prefix = GetName(blobClient.Name);
            string operation = "skipped";
            try
            {
                if (snapshotPolicy.ContainsKey(blobItem.Name))
                {
                    operation = "skipped, all snapshots of this blob are retained";
                    return;
                }

                if (blobItem.VersionId is { } versionId && !string.IsNullOrEmpty(versionId))
                {
                    blobClient = blobClient.WithVersion(versionId);
                    prefix += $"?version={versionId}";
                }
                else if (blobItem.Snapshot is { } snapshotId && !string.IsNullOrEmpty(snapshotId))
                {
                    blobClient = blobClient.WithSnapshot(snapshotId);
                    prefix += $"?snapshot={snapshotId}";

                    if (snapshotPolicy.TryGetValue(snapshotId, out var retainedUntil))
                    {
                        if (retainedUntil == DateTime.MaxValue)
                        {
                            operation = "skipped due to reference or failed transition";
                            return;
                        }

                        var delay = retainedUntil - DateTime.UtcNow;
                        if (delay > TimeSpan.Zero)
                        {
                            Console.WriteLine($"{prefix}: Waiting {operation} for {delay} before cleaning up snapshot");
                            await Task.Delay(delay);
                            Console.WriteLine($"{prefix}: Waited {operation} for {delay} before cleaning up snapshot");
                        }
                    }

                    // Snapshot policy supercedes this check (namely for ephemeral staging snapshots and snapshots still referenced by base blob)
                    // The snapshot id is the time it was made (its last modified time is the blob's, from before the snapshot)
                    if (DateTimeOffset.Parse(snapshotId, System.Globalization.CultureInfo.InvariantCulture) > cutoff)
                    {
                        operation = "skipped, too new";
                        return;
                    }
                }
                else
                {
                    return;
                }
                operation = "deleting";
                await blobClient.DeleteIfExistsAsync();
            }
            catch (Exception ex)
            {
                result = $"Failure:\n{ex}";
            }
            finally
            {
                Console.WriteLine($"{prefix}: Completed {operation}. Result = {result}");
            }
        });
    }
}