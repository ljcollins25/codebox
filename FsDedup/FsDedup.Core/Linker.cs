using System.ComponentModel;

namespace FsDedup;

public sealed class LinkReport
{
    public CompareReport Compare { get; set; } = new();
    public string Target { get; set; } = "";
    public bool WhatIf { get; set; }
    public long Linked { get; set; }
    public long LinkedBytes { get; set; }
    public long AlreadyThere { get; set; }
    /// <summary>Looked the same by samples, but the bytes differ: left to be copied.</summary>
    public long Different { get; set; }
    /// <summary>Has named streams that the copy on the target lacks: left to be copied.</summary>
    public long StreamsDiffer { get; set; }
    /// <summary>Linked although the last-write time differs: the new name shows the date of the file it is linked to.</summary>
    public long OtherDate { get; set; }
    public long LeftToCopyBytes { get; set; }
    public long TargetFreeBytes { get; set; }
    public List<string> Errors { get; set; } = new();
    /// <summary>Copies what is still missing and touches nothing that exists.</summary>
    public string Robocopy { get; set; } = "";
}

/// <summary>
/// First half of copying drive A into a folder on drive B: where B already has a file's content, the new name becomes a hard link
/// to it. Every byte is compared first. Nothing that exists is changed, on either drive. The rest is a plain copy (robocopy).
/// </summary>
public sealed class Linker(DedupOptions options, TextWriter? log = null)
{
    private readonly Progress progress = new();
    static readonly string[] SystemFolders = ["$RECYCLE.BIN", "System Volume Information"];

    public LinkReport Run(CancellationToken cancel = default)
    {
        var from = Path.GetFullPath(options.Root); var target = Path.GetFullPath(options.LinkTo!);
        var there = target; while (!Directory.Exists(there)) there = Path.GetDirectoryName(there) ?? throw new DirectoryNotFoundException($"drive not found: {target}");
        var bVolume = Native.ReadIdentity(options.CompareWith!).VolumeSerial;
        if (Native.ReadIdentity(there).VolumeSerial != bVolume) throw new ArgumentException("--link-to must be on the same drive as --compare: hard links cannot cross drives");
        if (Native.ReadIdentity(from).VolumeSerial == bVolume) throw new ArgumentException("the two folders are on one drive: use --mode hardlink there");

        var comparer = new Comparer(new DedupOptions { Root = options.Root, CompareWith = options.CompareWith, WhatIf = true, MinSize = options.MinSize, Threads = options.Threads, SampleFrom = options.SampleFrom, CachePath = options.CachePath, ProgressInPlace = options.ProgressInPlace }, log);
        var r = new LinkReport { Compare = comparer.Run(cancel), Target = target, WhatIf = options.WhatIf };
        from = r.Compare.A.Root; var todo = new List<(FileEntry File, List<FileEntry> OnTarget, List<string> Missing)>();
        foreach (var (a, b) in comparer.OnBoth.OrderBy(m => m.A[0].Path, StringComparer.OrdinalIgnoreCase))
            foreach (var s in a)
            {
                var names = (comparer.OtherNames.TryGetValue(s, out var o) ? o.Prepend(s.Path) : [s.Path])
                    .Select(p => Path.GetRelativePath(from, p)).Where(p => !SystemFolders.Contains(p.Split('\\')[0], StringComparer.OrdinalIgnoreCase)).ToList();
                var missing = names.Select(n => Path.Combine(target, n)).Where(p => !Path.Exists(Native.Long(p))).ToList();
                r.AlreadyThere += names.Count - missing.Count;
                if (missing.Count > 0) todo.Add((s, b, missing));
            }
        using (new StatusLine(options.WhatIf ? null : log, progress, options.ProgressInPlace))
        {
            var step = progress.Begin("comparing every byte and linking", todo.Sum(x => x.File.Id.Size), todo.Count); long before = 0;
            foreach (var (s, b, missing) in todo)
            {
                cancel.ThrowIfCancellationRequested();
                try { LinkOne(s, b, missing, r); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { r.Errors.Add($"{s.Path}: {ex.Message}"); }
                step.BytesDone = before += s.Id.Size; step.FilesDone++;
            }
        }
        r.LeftToCopyBytes = r.Compare.A.Bytes - r.LinkedBytes;
        r.TargetFreeBytes = Native.FreeSpace(Path.GetPathRoot(target)!);
        r.Robocopy = Robocopy(options.Root, options.LinkTo!);
        return r;
    }

    void LinkOne(FileEntry s, List<FileEntry> onTarget, List<string> missing, LinkReport r)
    {
        var name = Path.GetFileName(s.Path);
        var order = onTarget.OrderByDescending(f => f.Id.WriteTicks == s.Id.WriteTicks).ThenByDescending(f => string.Equals(Path.GetFileName(f.Path), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (options.WhatIf) { Count(order[0]); return; }
        // both files are held open so that nobody writes to them between the comparison and the link
        using var source = Native.OpenRead(s.Path, FileShare.Read);
        if (!Native.ReadIdentity(source).SameContentKey(s.Id)) throw new IOException("changed since it was looked at");
        var streams = Named(s.Path); var streamsDiffer = false; var different = false;
        foreach (var c in order)
        {
            using var held = Native.OpenRead(c.Path, FileShare.Read);
            if (!Native.ReadIdentity(held).SameContentKey(c.Id)) continue;
            if (streams.Except(Named(c.Path)).Any()) { streamsDiffer = true; continue; }
            if (!Replacer.SameBytes(source, c.Path, s.Id.Size, progress)) { different = true; continue; }
            var full = false; var done = new List<string>();
            foreach (var p in missing)
            {
                Directory.CreateDirectory(Native.Long(Path.GetDirectoryName(p)!));
                if (Native.CreateHardLink(p, c.Path, out var error)) { done.Add(p); continue; }
                if (error == 1142) { full = true; break; } // this file has as many names as NTFS allows: go on with the next copy
                throw new Win32Exception(error);
            }
            r.Linked += done.Count; if (c.Id.WriteTicks != s.Id.WriteTicks) r.OtherDate += done.Count;
            missing = missing.Except(done).ToList();
            if (!full) { r.LinkedBytes += s.Id.Size; return; }
        }
        if (different) r.Different++; else if (streamsDiffer) r.StreamsDiffer++;

        void Count(FileEntry c) { r.Linked += missing.Count; r.LinkedBytes += s.Id.Size; if (c.Id.WriteTicks != s.Id.WriteTicks) r.OtherDate += missing.Count; }
    }

    /// <summary>Named streams, without the "came from the internet" mark.</summary>
    static List<string> Named(string path) => Native.AlternateStreams(path).Where(x => !x.Contains("Zone.Identifier", StringComparison.OrdinalIgnoreCase)).ToList();
    /// <summary>The command that copies what is missing in <paramref name="to"/> and touches nothing that exists there.</summary>
    public static string Robocopy(string from, string to) =>
        $"robocopy {Quote(Full(from))} {Quote(Full(to))} /E /XC /XN /XO /XJ /COPY:DAT /DCOPY:DT /R:1 /W:1 /XD *RECYCLE.BIN \"System Volume Information\"";
    static string Full(string p) { var f = Path.GetFullPath(p); return f.Length > 3 ? f.TrimEnd('\\', '/') : f; }
    static string Quote(string p) => p.Contains(' ') ? $"\"{p}\"" : p;
}
