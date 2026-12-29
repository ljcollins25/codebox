using System.Collections.Concurrent;
using System.Diagnostics;

namespace FsDedup;

public sealed class CompareSide
{
    public string Root { get; set; } = "";
    public long Files { get; set; }
    public long Bytes { get; set; }
    /// <summary>Second and further copies of a content inside this folder.</summary>
    public long ExtraCopies { get; set; }
    public long ExtraBytes { get; set; }
    /// <summary>Files whose content also exists on the other side.</summary>
    public long AlsoOnOther { get; set; }
    public long AlsoOnOtherBytes { get; set; }
    public SortedDictionary<string, long> Skipped { get; set; } = new();
    public List<FolderShare> Folders { get; set; } = new();
}

/// <summary>One folder (at most two levels deep): its size, what of it is an extra copy, what of it is also on the other side.</summary>
public sealed record FolderShare(string Folder, long Bytes, long ExtraBytes, long AlsoOnOtherBytes);

public sealed class CompareReport
{
    public CompareSide A { get; set; } = new();
    public CompareSide B { get; set; } = new();
    /// <summary>Everything on both sides with one copy of each content.</summary>
    public long BytesOnceEach { get; set; }
    /// <summary>Contents that both sides hold, each counted once.</summary>
    public long CommonFiles { get; set; }
    public long CommonBytes { get; set; }
    public long SampledGroups { get; set; }
    public long SampledBytes { get; set; }
    public long BytesRead { get; set; }
    public double ElapsedSeconds { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<GroupReport> GroupList { get; set; } = new();
}

/// <summary>Compares two folders, on one drive or two. Opens files only for reading; writes nothing but a cache the caller asks for.</summary>
public sealed class Comparer(DedupOptions options, TextWriter? log = null)
{
    private readonly Progress progress = new();
    /// <summary>Contents that exist on both sides: the files of A and those of B.</summary>
    public List<(List<FileEntry> A, List<FileEntry> B)> OnBoth { get; } = [];
    /// <summary>Every name of a file of A that has more than one.</summary>
    public Dictionary<FileEntry, List<string>> OtherNames { get; } = [];

    public CompareReport Run(CancellationToken cancel = default)
    {
        if (!options.WhatIf) throw new ArgumentException("comparing two folders only reports");
        using var status = new StatusLine(log, progress, options.ProgressInPlace);
        var sw = Stopwatch.StartNew(); var report = new CompareReport(); var errors = new ConcurrentBag<string>(); var scanErrors = new List<string>();
        var cache = options.CachePath is null ? new HashCache() : HashCache.Load(options.CachePath);
        var hashSkips = new ConcurrentDictionary<string, long>();
        // both drives are walked at the same time; a file with several names counts once
        List<FileEntry>[] sides = [[], []]; CompareSide[] info = [report.A, report.B]; string[] roots = [Root(options.Root), Root(options.CompareWith!)];
        ConcurrentDictionary<string, long>[] skips = [new(), new()]; List<string>[] errs = [[], []];
        var scanners = Enumerable.Range(0, 2).Select(i => new Scanner(roots[i], options.MinSize, new HashSet<string>(StringComparer.OrdinalIgnoreCase), skips[i], errs[i], includeHardLinks: true)).ToArray();
        progress.Begin("listing", () => $"{scanners[0].Found}; {scanners[1].Found}");
        Parallel.For(0, 2, i =>
        {
            sides[i] = scanners[i].Scan();
            info[i].Root = roots[i]; foreach (var kv in skips[i]) info[i].Skipped[kv.Key] = kv.Value;
        });
        progress.End(); scanErrors.AddRange(errs[0].Concat(errs[1]));
        var ids = new HashSet<(ulong, UInt128)>();
        foreach (var g in sides[0].Where(f => f.Id.Links > 1).GroupBy(f => (f.Id.VolumeSerial, f.Id.FileId)).Where(g => g.Count() > 1))
            OtherNames[g.First()] = g.Skip(1).Select(f => f.Path).ToList();
        for (int i = 0; i < 2; i++)
        {
            sides[i] = sides[i].Where(f => ids.Add((f.Id.VolumeSerial, f.Id.FileId))).ToList();
            info[i].Files = sides[i].Count; info[i].Bytes = sides[i].Sum(f => f.Id.Size);
        }
        var onB = new HashSet<FileEntry>(sides[1]);
        var all = sides[0].Concat(sides[1]).ToList(); foreach (var f in all) Matcher.FromCache(f, cache);
        var sameSize = all.GroupBy(f => f.Id.Size).Where(g => g.Count() > 1).SelectMany(g => g).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var groups = new Matcher(options, progress, cache, hashSkips, errors).Match(sameSize, out _, cancel);
        progress.End();

        var extra = new HashSet<FileEntry>(); var shared = new HashSet<FileEntry>(); long duplicated = 0;
        foreach (var g in groups.OrderByDescending(g => g.Key.Size * (g.Count() - 1)))
        {
            var a = g.Where(f => !onB.Contains(f)).ToList(); var b = g.Where(onB.Contains).ToList();
            foreach (var f in a.Skip(1).Concat(b.Skip(1))) extra.Add(f);
            if (a.Count > 0 && b.Count > 0) OnBoth.Add((a, b));
            if (a.Count > 0 && b.Count > 0) foreach (var f in g) shared.Add(f);
            duplicated += g.Key.Size * (g.Count() - 1);
            var sampled = g.First().Sample is not null; if (sampled) { report.SampledGroups++; report.SampledBytes += g.Key.Size * (g.Count() - 1); }
            var names = a.Concat(b).Select(f => f.Path).ToList();
            report.GroupList.Add(new GroupReport { Size = g.Key.Size, Hash = g.Key.Hash.ToString("x32"), Original = names[0], Duplicates = names.Skip(1).ToList(), Sampled = sampled });
        }
        for (int i = 0; i < 2; i++)
        {
            var mine = sides[i]; var s = info[i];
            s.ExtraCopies = mine.Count(extra.Contains); s.ExtraBytes = mine.Where(extra.Contains).Sum(f => f.Id.Size);
            s.AlsoOnOther = mine.Count(shared.Contains); s.AlsoOnOtherBytes = mine.Where(shared.Contains).Sum(f => f.Id.Size);
            s.Folders = mine.GroupBy(f => Top(roots[i], f.Path), StringComparer.OrdinalIgnoreCase)
                .Select(g => new FolderShare(g.Key, g.Sum(f => f.Id.Size), g.Where(extra.Contains).Sum(f => f.Id.Size), g.Where(shared.Contains).Sum(f => f.Id.Size)))
                .OrderByDescending(f => f.ExtraBytes + f.AlsoOnOtherBytes).ThenByDescending(f => f.Bytes).ToList();
        }
        report.CommonFiles = OnBoth.Count; report.CommonBytes = OnBoth.Sum(m => m.A[0].Id.Size);
        report.BytesOnceEach = report.A.Bytes + report.B.Bytes - duplicated;
        report.BytesRead = progress.BytesHashed;
        if (options.CachePath is not null)
            try { cache.Save(options.CachePath, all.Select(f => f.Key).ToHashSet()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { scanErrors.Add($"cache not written: {ex.Message}"); }
        report.Errors.AddRange(scanErrors); report.Errors.AddRange(errors); report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        return report;
    }

    static string Root(string p)
    {
        var r = Path.GetFullPath(p); if (r.Length > 3) r = r.TrimEnd('\\', '/');
        return Directory.Exists(r) ? r : throw new DirectoryNotFoundException($"folder not found: {r}");
    }
    static string Top(string root, string path)
    {
        var parts = Path.GetRelativePath(root, path).Split('\\'); return parts.Length == 1 ? "(files at the top)" : string.Join('\\', parts.Take(Math.Min(2, parts.Length - 1)));
    }
}
