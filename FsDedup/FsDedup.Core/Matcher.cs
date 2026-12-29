using System.Collections.Concurrent;
using System.ComponentModel;

namespace FsDedup;

/// <summary>Finds identical files among files of equal size: start and end first, then samples (large files) or every byte.</summary>
public sealed class Matcher(DedupOptions options, Progress progress, HashCache cache, ConcurrentDictionary<string, long> skipped, ConcurrentBag<string> errors)
{
    public static void FromCache(FileEntry f, HashCache cache)
    {
        if (cache.Get(f.Key) is { } e) { f.Partial = e.Partial; f.Full = e.Full; f.Sample = e.Sample; }
    }

    public List<IGrouping<(long Size, UInt128 Hash), FileEntry>> Match(List<FileEntry> files, out List<FileEntry> read, CancellationToken cancel)
    {
        Begin("checking starts and ends", files, f => f.Partial is not null, f => Math.Min(f.Id.Size, 2 * Hasher.PartialBytes));
        HashAll(files, (f, h) => f.Partial ??= Hasher.Partial(h, f.Id.Size, progress), f => f.Partial is not null, (e, f) => e.Partial = f.Partial, cancel);
        read = files.Where(f => f.Partial is not null).ToList();
        var left = read.GroupBy(f => (f.Id.Size, f.Partial)).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        bool Sampled(FileEntry f) => options.SampleFrom > 0 && f.Id.Size >= options.SampleFrom;
        var large = left.Where(Sampled).ToList(); var small = left.Where(f => !Sampled(f)).ToList();
        foreach (var f in small) f.Sample = null; // the option can differ from the run that filled the cache
        Begin("checking samples of large files", large, f => f.Sample is not null, _ => (long)Hasher.SamplePoints * Hasher.PartialBytes);
        HashAll(large, (f, h) => f.Sample ??= Hasher.Sample(h, f.Id.Size, progress), f => f.Sample is not null, (e, f) => e.Sample = f.Sample, cancel);
        Begin("checking other files whole", small, f => f.Full is not null, f => f.Id.Size);
        HashAll(small, (f, h) => f.Full ??= Hasher.Full(h, f.Id.Size, progress), f => f.Full is not null, (e, f) => e.Full = f.Full, cancel);
        return left.Where(f => f.Partial is not null && f.Deciding is not null)
            .GroupBy(f => (f.Id.Size, Hash: f.Deciding!.Value ^ UInt128.RotateLeft(f.Partial!.Value, 1))).Where(g => g.Count() > 1).ToList();
    }

    private void Begin(string name, List<FileEntry> files, Func<FileEntry, bool> has, Func<FileEntry, long> bytes)
    {
        var todo = files.Where(f => !has(f)).ToList(); // what the cache knows is not read
        if (todo.Count > 0) progress.Begin(name, todo.Sum(bytes), todo.Count); else progress.End();
    }

    /// <summary>Gives every file the hash it lacks (cache first, then a read), in parallel; failures drop out of the run.</summary>
    private void HashAll(List<FileEntry> files, Action<FileEntry, Microsoft.Win32.SafeHandles.SafeFileHandle> compute,
        Func<FileEntry, bool> has, Action<CacheEntry, FileEntry> store, CancellationToken cancel)
    {
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Threads), CancellationToken = cancel }, f =>
        {
            if (has(f)) return;
            var phase = progress.Now;
            try
            {
                using var h = Native.OpenRead(f.Path, FileShare.Read);
                compute(f, h);
                if (!Native.ReadIdentity(h).SameContentKey(f.Id)) throw new IOException("changed while being hashed");
                if (!f.ReadFromDisk) { f.ReadFromDisk = true; Interlocked.Increment(ref progress.FilesHashed); }
                store(cache.GetOrAdd(f.Key), f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                skipped.AddOrUpdate(SkipReason.Unreadable, 1, (_, n) => n + 1);
                errors.Add($"{f.Path}: {ex.Message}");
                f.Partial = null; f.Full = null; f.Sample = null;
            }
            if (phase is not null) Interlocked.Increment(ref phase.FilesDone);
        });
    }
}
