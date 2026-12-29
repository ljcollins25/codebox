using System.Runtime.Versioning;
using System.Text.Json;
using FsDedup;

[assembly: SupportedOSPlatform("windows")]

return Cli.Run(args, Console.Out, Console.Error);

internal static class Cli
{
    private const string Usage = """
        usage: fsdedup <folder> [--what-if] [--min-size N] [--threads N] [--cache path] [--verbose] [--json] [--mode clone|hardlink]

          --what-if       report only; writes nothing except the hash cache
          --compare <folder>  report what this second folder (another drive, say) shares with the first; changes nothing
          --link-to <folder>  with --compare: first half of copying the first folder into this one, on the second drive;
                          what that drive already has is hard-linked, then robocopy (command is printed) copies the rest
          --robocopy-command  with --link-to: print only that robocopy command, at once
          --sample-from N files of at least N are matched by samples, not read whole (default 16M)
          --full          read every candidate whole
          --min-size N    ignore files smaller than N bytes (suffix K, M, G allowed; default 64K)
          --threads N     files hashed in parallel (default min(4, cores))
          --cache path    hash cache file (default: <folder>\.fsdedup-cache.jsonl)
          --verbose       list every group and action
          --json          machine-readable report on stdout
          --settle N      longest wait for free space to show what was freed (default 30 s; 0 = read at once)
          --mode clone|hardlink  block clone (ReFS) or hard links (NTFS/ReFS)
        """;

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        DedupOptions options;
        try { options = Parse(args); }
        catch (ArgumentException ex)
        {
            if (ex.Message.Length > 0) stderr.WriteLine($"fsdedup: {ex.Message}");
            stderr.WriteLine(Usage);
            return ex.Message.Length == 0 ? 0 : 2;
        }

        options.ProgressInPlace = !Console.IsErrorRedirected;
        if (options.RobocopyCommand) { stdout.WriteLine(Linker.Robocopy(options.Root, options.LinkTo!)); return 0; }

        if (options.LinkTo is not null)
        {
            if (!options.Json)
            {
                stdout.WriteLine($"Robocopy command, to run only after the links are made{(options.WhatIf ? " (this run is a preview and makes none)" : "")}:");
                stdout.WriteLine("  " + Linker.Robocopy(options.Root, options.LinkTo));
                stdout.WriteLine();
            }
            LinkReport l;
            try { l = new Linker(options, stderr).Run(); }
            catch (Exception ex) when (ex is DirectoryNotFoundException or ArgumentException) { stderr.WriteLine($"fsdedup: {ex.Message}"); return 2; }
            if (options.Json) stdout.WriteLine(JsonSerializer.Serialize(l, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            else PrintLinks(l, options, stdout);
            return l.Errors.Count + l.Compare.Errors.Count > 0 ? 1 : 0;
        }

        if (options.CompareWith is not null)
        {
            CompareReport c;
            try { c = new Comparer(options, stderr).Run(); }
            catch (Exception ex) when (ex is DirectoryNotFoundException or ArgumentException) { stderr.WriteLine($"fsdedup: {ex.Message}"); return 2; }
            if (options.Json) stdout.WriteLine(JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            else PrintCompare(c, options, stdout);
            return c.Errors.Count > 0 ? 1 : 0;
        }

        DedupReport report;
        try { report = new DedupEngine(options, null, stderr).Run(); }
        catch (Exception ex) when (ex is NotSupportedException or DirectoryNotFoundException or ArgumentException)
        {
            stderr.WriteLine($"fsdedup: {ex.Message}");
            return 2;
        }

        if (options.Json)
            stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else
            Print(report, options, stdout);
        return report.Errors.Any(e => !e.StartsWith("note:")) ? 1 : 0;
    }

    private static DedupOptions Parse(string[] args)
    {
        string? folder = null; bool whatIf = false;
        var o = new DedupOptions { Root = "" };
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{a} needs a value");
            switch (a.ToLowerInvariant())
            {
                case "--what-if": case "-whatif": o.WhatIf = whatIf = true; break;
                case "--verbose": o.Verbose = true; break;
                case "--json": o.Json = true; break;
                case "--min-size": o.MinSize = ParseSize(Value()); break;
                case "--threads":
                    o.Threads = int.TryParse(Value(), out var t) && t > 0 ? t : throw new ArgumentException("--threads needs a positive number");
                    break;
                case "--compare": o.CompareWith = Value(); o.WhatIf = true; break;
                case "--link-to": o.LinkTo = Value(); break;
                case "--robocopy-command": o.RobocopyCommand = true; break;
                case "--sample-from": o.SampleFrom = ParseSize(Value()); break;
                case "--full": o.SampleFrom = 0; break;
                case "--cache": o.CachePath = Value(); break;
                case "--mode": o.Mode = Value(); break;
                case "--settle":
                    o.SettleSeconds = int.TryParse(Value(), out var st) && st >= 0 ? st : throw new ArgumentException("--settle needs a number of seconds");
                    break;
                case "-h": case "--help": case "-?": throw new ArgumentException("");
                default:
                    if (a.StartsWith('-')) throw new ArgumentException($"unknown option {a}");
                    if (folder is not null) throw new ArgumentException("only one folder can be given");
                    folder = a;
                    break;
            }
        }
        if (folder is null) throw new ArgumentException("a folder is required");
        o.Root = folder;
        if (o.RobocopyCommand)
        {
            if (o.LinkTo is null) throw new ArgumentException("--robocopy-command needs --link-to <folder>");
            return o;
        }
        if (o.LinkTo is not null)
        {
            if (o.CompareWith is null) throw new ArgumentException("--link-to needs --compare <the drive to look on>");
            o.WhatIf = whatIf;
        }
        return o;
    }

    private static long ParseSize(string s)
    {
        long mult = 1;
        var t = s.Trim().ToUpperInvariant().TrimEnd('B');
        if (t.EndsWith('K')) { mult = 1L << 10; t = t[..^1]; }
        else if (t.EndsWith('M')) { mult = 1L << 20; t = t[..^1]; }
        else if (t.EndsWith('G')) { mult = 1L << 30; t = t[..^1]; }
        return long.TryParse(t, out var n) && n >= 0 ? n * mult : throw new ArgumentException($"bad size '{s}'");
    }

    private static string Bytes(long n) => n switch
    {
        >= 1L << 40 => $"{n / (double)(1L << 40):F2} TB",
        >= 1L << 30 => $"{n / (double)(1L << 30):F2} GB",
        >= 1L << 20 => $"{n / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{n / (double)(1L << 10):F1} KB",
        _ => $"{n} B",
    };

    private static void PrintLinks(LinkReport l, DedupOptions o, TextWriter w)
    {
        PrintCompare(l.Compare, o, w);
        string from = l.Compare.A.Root, on = l.Compare.B.Root;
        w.WriteLine();
        w.WriteLine(l.WhatIf ? "PREVIEW, nothing was linked or copied" : "LINKED");
        w.WriteLine($"   {(l.WhatIf ? "would be linked" : "linked")}, no copying needed: {l.Linked:N0} files, {Bytes(l.LinkedBytes)}");
        if (l.AlreadyThere > 0) w.WriteLine($"   already in {l.Target}: {l.AlreadyThere:N0} files");
        if (l.Different > 0) w.WriteLine($"   turned out to differ, robocopy will copy them: {l.Different:N0} files");
        if (l.StreamsDiffer > 0) w.WriteLine($"   carry extra data (named streams), robocopy will copy them: {l.StreamsDiffer:N0} files");
        if (l.OtherDate > 0) w.WriteLine($"   of the linked files, {l.OtherDate:N0} {(l.WhatIf ? "would get" : "got")} the date of the file already on {on}, not the date on {from}");
        foreach (var e in l.Errors) w.WriteLine($"error: {e}");
        w.WriteLine($"   left for robocopy: about {Bytes(l.LeftToCopyBytes)}; free on {Path.GetPathRoot(l.Target)}: {Bytes(l.TargetFreeBytes)}{(l.LeftToCopyBytes > l.TargetFreeBytes ? "  NOT ENOUGH ROOM" : "")}");
        w.WriteLine();
        w.WriteLine(l.WhatIf ? "Next: run this again without --what-if to make the links. Only then copy the rest with:" : "Next: copy the rest with:");
        w.WriteLine("  " + l.Robocopy);
        w.WriteLine("Keep /XC /XN /XO in it. Otherwise robocopy writes through the links into the original files.");
    }

    private static void PrintCompare(CompareReport c, DedupOptions o, TextWriter w)
    {
        void Side(CompareSide s, string other)
        {
            void Row(string what, long files, long bytes, string note) => w.WriteLine($"   {what.PadRight(Math.Max(26, Math.Max(s.Root.Length, other.Length) + 23))} {files,10:N0} files  {Bytes(bytes),10}{note}");
            w.WriteLine(s.Root);
            Row("everything", s.Files, s.Bytes, "");
            Row($"also on {other}", s.AlsoOnOther, s.AlsoOnOtherBytes, "");
            Row($"not on {other}", s.Files - s.AlsoOnOther, s.Bytes - s.AlsoOnOtherBytes, "");
            Row($"duplicates within {s.Root}", s.ExtraCopies, s.ExtraBytes, "   (not counting the first copy)");
            foreach (var kv in s.Skipped) w.WriteLine($"   not looked at: {kv.Value:N0} {(kv.Key == SkipReason.BelowMinSize ? $"files smaller than {Bytes(o.MinSize)}" : kv.Key)}");
            var folders = s.Folders.Where(f => f.ExtraBytes + f.AlsoOnOtherBytes > 0).ToList();
            if (folders.Count > 0) w.WriteLine("   folders with the most of it:");
            foreach (var f in folders.Take(o.Verbose ? int.MaxValue : 15))
                w.WriteLine($"     {f.Folder}: {Bytes(f.Bytes)}, of that {Bytes(f.AlsoOnOtherBytes)} also on {other}{(f.ExtraBytes > 0 ? $", {Bytes(f.ExtraBytes)} duplicates within {s.Root}" : "")}");
            w.WriteLine();
        }
        Side(c.A, c.B.Root); Side(c.B, c.A.Root);
        w.WriteLine($"{c.A.Root} and {c.B.Root} together: {Bytes(c.A.Bytes + c.B.Bytes)}. With one copy of each file: {Bytes(c.BytesOnceEach)}.");
        if (c.SampledGroups > 0) w.WriteLine($"{Bytes(c.SampledBytes)} of the duplicates are large files judged by samples (--full reads them completely).");
        if (o.Verbose)
            foreach (var g in c.GroupList) { w.WriteLine($"  the same file, {Bytes(g.Size)}{(g.Sampled ? ", judged by samples" : "")}:"); foreach (var p in g.Duplicates.Prepend(g.Original)) w.WriteLine($"    {p}"); }
        foreach (var e in c.Errors.Take(o.Verbose ? int.MaxValue : 20)) w.WriteLine($"error: {e}");
        if (!o.Verbose && c.Errors.Count > 20) w.WriteLine($"... {c.Errors.Count - 20} more errors (--verbose)");
        w.WriteLine($"Read {Bytes(c.BytesRead)} in {StatusLine.Time(c.ElapsedSeconds)}.");
    }

    private static void Print(DedupReport r, DedupOptions o, TextWriter w)
    {
        w.WriteLine($"{(r.WhatIf ? "what-if: " : "")}{r.Root} ({r.FileSystem}, {r.ClusterSize} B clusters), mode {r.Mode}");
        foreach (var line in r.Recovered) w.WriteLine($"recovered: {line}");
        w.WriteLine($"files scanned: {r.FilesScanned}");
        if (r.Skipped.Count > 0) w.WriteLine("skipped: " + string.Join(", ", r.Skipped.Select(kv => $"{kv.Key} {kv.Value}")));
        w.WriteLine($"hashed: {r.FilesHashed} file(s), {Bytes(r.BytesHashed)} in {r.HashSeconds:F1} s ({r.HashMBPerSecond:F0} MB/s); {r.FilesHashedFromCache} from cache");
        w.WriteLine($"duplicate groups: {r.Groups}; duplicate files: {r.DuplicateFiles}; already sharing storage: {r.AlreadyShared}");
        if (r.WhatIf || o.Verbose)
            foreach (var g in r.GroupList)
            {
                w.WriteLine($"  group {g.Hash[..8]} ({Bytes(g.Size)} each{(g.Sampled ? ", sampled" : "")}): original {g.Original}");
                foreach (var d in g.Duplicates) w.WriteLine($"    {(r.WhatIf ? "would replace" : "replace")}  {d}");
                foreach (var d in g.AlreadyShared) w.WriteLine($"    already shared {d}");
            }
        if (r.WhatIf) w.WriteLine($"would replace {r.FilesToReplace} file(s), freeing {Bytes(r.BytesFreed)}");
        else
        {
            w.WriteLine($"replaced {r.FilesReplaced} file(s), freed {Bytes(r.BytesFreed)} ({(r.Mode == "hardlink" ? "logical file size" : "whole clusters")}) in {r.ReplaceSeconds:F1} s");
            w.WriteLine($"volume free space: {Bytes(r.FreeSpaceBefore)} before, {Bytes(r.FreeSpaceAfter)} after ({Bytes(r.FreeSpaceAfter - r.FreeSpaceBefore)} gained)");
        }
        foreach (var e in r.Errors) w.WriteLine(e.StartsWith("note:") ? e : $"error: {e}");
        w.WriteLine($"done in {r.ElapsedSeconds:F1} s");
    }
}
