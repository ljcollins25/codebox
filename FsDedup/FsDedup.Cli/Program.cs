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
                stdout.WriteLine($"robocopy command for afterwards, once the links {(options.WhatIf ? "are really made (this run only looks)" : "are made")}:");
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
        >= 1L << 30 => $"{n / (double)(1L << 30):F2} GB",
        >= 1L << 20 => $"{n / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{n / (double)(1L << 10):F1} KB",
        _ => $"{n} B",
    };

    private static void PrintLinks(LinkReport l, DedupOptions o, TextWriter w)
    {
        PrintCompare(l.Compare, o, w);
        w.WriteLine();
        w.WriteLine($"{(l.WhatIf ? "what-if: would link" : "linked")} {l.Linked} files into {l.Target}: {Bytes(l.LinkedBytes)} that need no copy");
        if (l.AlreadyThere > 0) w.WriteLine($"   already there: {l.AlreadyThere}");
        if (l.Different > 0) w.WriteLine($"   looked the same but differ, left to copy: {l.Different}");
        if (l.StreamsDiffer > 0) w.WriteLine($"   named streams differ, left to copy: {l.StreamsDiffer}");
        if (l.OtherDate > 0) w.WriteLine($"   show the date of the file they are linked to: {l.OtherDate}");
        foreach (var e in l.Errors) w.WriteLine($"error: {e}");
        w.WriteLine($"still to copy: about {Bytes(l.LeftToCopyBytes)}; free on the target: {Bytes(l.TargetFreeBytes)}{(l.LeftToCopyBytes > l.TargetFreeBytes ? "  NOT ENOUGH" : "")}");
        w.WriteLine((l.WhatIf ? "nothing is linked yet; run this again without --what-if, then " : "") + "copy the rest with (keep /XC /XN /XO: without them robocopy writes into the linked files):");
        w.WriteLine("  " + l.Robocopy);
    }

    private static void PrintCompare(CompareReport c, DedupOptions o, TextWriter w)
    {
        void Side(string name, CompareSide s)
        {
            w.WriteLine($"{name}: {s.Root}  {s.Files} files, {Bytes(s.Bytes)}");
            w.WriteLine($"   extra copies inside it: {s.ExtraCopies} files, {Bytes(s.ExtraBytes)}");
            w.WriteLine($"   also on the other one:  {s.AlsoOnOther} files, {Bytes(s.AlsoOnOtherBytes)};  only here: {Bytes(s.Bytes - s.AlsoOnOtherBytes)}");
            if (s.Skipped.Count > 0) w.WriteLine("   not looked at: " + string.Join(", ", s.Skipped.Select(kv => $"{kv.Key} {kv.Value}")));
            foreach (var f in s.Folders.Where(f => f.ExtraBytes + f.AlsoOnOtherBytes > 0).Take(o.Verbose ? int.MaxValue : 15))
                w.WriteLine($"     {f.Folder}: {Bytes(f.Bytes)}, extra copies {Bytes(f.ExtraBytes)}, also on the other {Bytes(f.AlsoOnOtherBytes)}");
        }
        Side("A", c.A); Side("B", c.B);
        w.WriteLine($"both together: {Bytes(c.A.Bytes + c.B.Bytes)}; with one copy of each file: {Bytes(c.BytesOnceEach)}");
        if (c.SampledGroups > 0) w.WriteLine($"matched by samples, not read whole: {c.SampledGroups} groups, {Bytes(c.SampledBytes)} of copies (--full reads them)");
        if (o.Verbose)
            foreach (var g in c.GroupList) { w.WriteLine($"  {Bytes(g.Size)} each{(g.Sampled ? ", sampled" : "")}:"); foreach (var p in g.Duplicates.Prepend(g.Original)) w.WriteLine($"    {p}"); }
        foreach (var e in c.Errors.Take(o.Verbose ? int.MaxValue : 20)) w.WriteLine($"error: {e}");
        if (!o.Verbose && c.Errors.Count > 20) w.WriteLine($"... {c.Errors.Count - 20} more errors (--verbose)");
        w.WriteLine($"read {Bytes(c.BytesRead)} in {c.ElapsedSeconds:F1} s");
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
