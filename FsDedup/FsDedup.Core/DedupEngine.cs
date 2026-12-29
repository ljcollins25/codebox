using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;

namespace FsDedup;

/// <summary>The whole run: walk, group by size, partial hash, full hash, plan, replace, report.</summary>
public sealed class DedupEngine(DedupOptions options, RunHooks? hooks = null, TextWriter? log = null)
{
    private readonly RunHooks hooks = hooks ?? new RunHooks();
    private readonly Progress progress = new();

    private sealed class Chunk(FileEntry original, List<FileEntry> dups, List<FileEntry> shared)
    {
        public FileEntry Original = original;
        public List<FileEntry> Dups = dups;
        public List<FileEntry> Shared = shared;
        public GroupReport Report = null!;
    }

    public DedupReport Run(CancellationToken cancel = default)
    {
        var sw = Stopwatch.StartNew();
        using var status = new StatusLine(log, progress, options.ProgressInPlace);
        var strategy = DedupStrategies.Create(options.Mode);
        var root = Path.GetFullPath(options.Root);
        if (root.Length > 3) root = root.TrimEnd('\\', '/');
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"folder not found: {root}");
        var volume = Native.GetVolume(root);
        var report = new DedupReport { Root = root, Mode = strategy.Name, WhatIf = options.WhatIf, FileSystem = volume.FileSystem, ClusterSize = volume.ClusterSize };
        if (!options.WhatIf) strategy.CheckVolume(volume);
        else if (strategy.Name == "clone" && !volume.SupportsBlockCloning)
            report.Errors.Add($"note: {volume.Root} is {volume.FileSystem}; a real run needs ReFS block cloning.");


        var cachePath = Path.GetFullPath(options.CachePath ?? Path.Combine(root, ".fsdedup-cache.jsonl"));
        var journalPath = Path.Combine(root, Journal.FileName);

        if (!options.WhatIf) report.Recovered = JournalRecovery.Run(root, report.Errors);
        else if (JournalRecovery.CountPending(root) is > 0 and var pending)
            report.Errors.Add($"note: {pending} interrupted operation(s) in {journalPath}; a real run will recover them first.");

        report.FreeSpaceBefore = options.WhatIf ? Native.FreeSpace(volume.Root) : Native.SettledFreeSpace(volume.Root, Math.Min(options.SettleSeconds, 3), 10);

        var skipped = new ConcurrentDictionary<string, long>();
        var errors = new ConcurrentBag<string>();
        var errorList = new List<string>();
        var cache = HashCache.Load(cachePath);

        // 1. Walk.
        var scanner = new Scanner(root, Math.Max(options.MinSize, volume.ClusterSize), new HashSet<string>(new[] { cachePath, cachePath + ".tmp", journalPath }, StringComparer.OrdinalIgnoreCase), skipped, errorList, strategy is HardLinkStrategy);
        progress.Begin("listing", () => scanner.Found);
        var files = scanner.Scan();
        progress.End();
        report.FilesScanned = scanner.FilesScanned;
        var preShared = new List<GroupReport>();
        if (strategy is HardLinkStrategy)
        {
            foreach (var idGroup in files.Where(f => f.Id.Links > 1).GroupBy(f => (f.Id.VolumeSerial, f.Id.FileId, f.Id.Size)))
            {
                var names = idGroup.OrderBy(f => f.Id.CreationTicks).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
                if (names.Count > 1)
                {
                    preShared.Add(new GroupReport
                    {
                        Size = names[0].Id.Size,
                        Original = names[0].Path,
                        AlreadyShared = names.Skip(1).Select(f => f.Path).ToList(),
                    });
                    report.Groups++;
                    report.DuplicateFiles += names.Count - 1;
                    report.AlreadyShared += names.Count - 1;
                }
                else
                    skipped.AddOrUpdate(SkipReason.HardLinked, 1, (_, n) => n + 1);
            }
            files = files.Where(f => f.Id.Links == 1).ToList();
        }
        var seen = new HashSet<CacheKey>(files.Select(f => f.Key));
        foreach (var f in files)
            Matcher.FromCache(f, cache);

        // 2. Same size only; a size seen once is never opened.
        var hashTimer = Stopwatch.StartNew();
        var sized = files.GroupBy(f => f.Id.Size).Where(g => g.Count() > 1).Select(g => g.ToList()).ToList();

        // 3. Partial hash, then 4. full hash, only for what survived the step before.
        var matcher = new Matcher(options, progress, cache, skipped, errors);
        var groups = matcher.Match(sized.SelectMany(g => g).ToList(), out var candidates, cancel);
        hashTimer.Stop();
        report.HashSeconds = hashTimer.Elapsed.TotalSeconds;
        report.BytesHashed = progress.BytesHashed;
        report.FilesHashed = candidates.Count(f => f.ReadFromDisk);
        report.FilesHashedFromCache = candidates.Count(f => !f.ReadFromDisk && f.Partial is not null);
        progress.End();

        // 5. Plan: oldest by creation time is the original (ties by path); split by the strategy's reference limit.
        var chunks = new List<Chunk>();
        int limit = Math.Max(2, hooks.MaxReferencesOverride ?? strategy.MaxReferencesPerOriginal);
        foreach (var g in groups.OrderBy(g => g.Key.Size).ThenBy(g => g.Key.Hash))
        {
            var members = g.OrderBy(f => f.Id.CreationTicks).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            report.Groups++;
            report.DuplicateFiles += members.Count - 1;
            for (int i = 0; i < members.Count; i += limit)
            {
                var part = members.Skip(i).Take(limit).ToList();
                var original = part[0];
                var dups = new List<FileEntry>();
                var shared = new List<FileEntry>();
                foreach (var d in part.Skip(1))
                {
                    if (strategy.AlreadyShared(original.Path, d.Path, volume)) { shared.Add(d); continue; }
                    if (strategy is HardLinkStrategy)
                    {
                        string? mismatch = Replacer.HardLinkMetadataMismatch(original.Path, d.Path);
                        if (mismatch is not null) { skipped.AddOrUpdate(mismatch, 1, (_, n) => n + 1); continue; }
                    }
                    dups.Add(d);
                }
                report.AlreadyShared += shared.Count;
                report.FilesToReplace += dups.Count;
                report.BytesFreed += dups.Count * (strategy.Name == "hardlink" ? original.Id.Size : Whole(original.Id.Size, volume.ClusterSize));
                var c = new Chunk(original, dups, shared)
                {
                    Report = new GroupReport
                    {
                        Size = original.Id.Size,
                        Hash = original.Deciding!.Value.ToString("x32"),
                        Sampled = original.Sample is not null,
                        Original = original.Path,
                        Duplicates = dups.Select(d => d.Path).ToList(),
                        AlreadyShared = shared.Select(d => d.Path).ToList(),
                    },
                };
                chunks.Add(c);
            }
        }
        report.GroupList = preShared.Concat(chunks.Where(c => c.Dups.Count > 0 || c.Shared.Count > 0).Select(c => c.Report)).ToList();

        // 6. Replace (not in what-if).
        if (options.WhatIf)
        {
            foreach (var c in chunks) status.WriteLineIf(options.Verbose, $"would replace {c.Dups.Count} file(s) with {strategy.Name}s of {c.Original.Path}");
        }
        else if (chunks.Any(c => c.Dups.Count > 0))
        {
            var replaceTimer = Stopwatch.StartNew();
            report.BytesFreed = 0;
            report.FilesToReplace = 0;
            using var journal = new Journal(root);
            var replacer = new Replacer(strategy, volume, journal, hooks, progress);
            var step = progress.Begin("replacing", chunks.Sum(c => c.Dups.Sum(d => d.Id.Size)), chunks.Sum(c => (long)c.Dups.Count)); long before = 0;
            foreach (var c in chunks)
            {
                var original = c.Original;
                foreach (var d in c.Dups)
                {
                    cancel.ThrowIfCancellationRequested();
                    var outcome = replacer.Replace(original, d);
                    step.BytesDone = before += d.Id.Size; step.FilesDone++;
                    if (outcome.Status == ReplaceStatus.TooManyReferences)
                    {
                        // This original's clusters are at the reference limit: D (untouched) becomes the next original.
                        status.WriteLineIf(options.Verbose, $"reference limit reached on {original.Path}; {d.Path} is the new original");
                        original = d;
                        continue;
                    }
                    switch (outcome.Status)
                    {
                        case ReplaceStatus.Replaced:
                            report.FilesReplaced++;
                            report.BytesFreed += strategy.Name == "hardlink" ? d.Id.Size : Whole(d.Id.Size, volume.ClusterSize);
                            if (outcome.NewIdentity is { } ni)
                            {
                                var newKey = new CacheKey(ni.VolumeSerial, ni.FileId, ni.Size, ni.WriteTicks);
                                var e = cache.GetOrAdd(newKey);
                                e.Partial = d.Partial; e.Full = d.Full; e.Sample = d.Sample;
                                seen.Add(newKey);
                            }
                            status.WriteLineIf(options.Verbose, $"replaced {d.Path}");
                            break;
                        case ReplaceStatus.Skipped:
                            skipped.AddOrUpdate(outcome.Reason!, 1, (_, n) => n + 1);
                            status.WriteLineIf(options.Verbose, $"skipped {d.Path}: {outcome.Reason}");
                            break;
                        default:
                            errorList.Add($"{d.Path}: {outcome.Reason}");
                            break;
                    }
                }
            }
            progress.End();
            report.ReplaceSeconds = replaceTimer.Elapsed.TotalSeconds;
            string jp = journal.Path;
            journal.Dispose();
            try { File.Delete(jp); } catch (IOException) { /* a leftover journal is harmless: recovery has nothing pending */ }
        }

        // 7. Cache, free space, report.
        try { cache.Save(cachePath, seen); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errorList.Add($"cache not written: {ex.Message}"); }
        if (report.FilesReplaced > 0 && options.SettleSeconds > 0) progress.Begin("waiting for the drive to show the freed space", () => $"at most {options.SettleSeconds} s");
        report.FreeSpaceAfter = report.FilesReplaced > 0 && options.SettleSeconds > 0
            ? Native.WaitForFreeSpace(volume.Root, free => free - report.FreeSpaceBefore >= Math.Min(report.BytesFreed * 0.9, 1024 * 1024), options.SettleSeconds)
            : Native.FreeSpace(volume.Root);
        progress.End();
        foreach (var kv in skipped) report.Skipped[kv.Key] = kv.Value;
        report.Errors.AddRange(errors);
        report.Errors.AddRange(errorList);
        report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        return report;
    }

    /// <summary>Bytes in whole clusters: what sharing can free (a final partial cluster is copied, not shared).</summary>
    private static long Whole(long size, long cluster) => size / cluster * cluster;
}
