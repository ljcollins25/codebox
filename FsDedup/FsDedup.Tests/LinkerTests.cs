using System.Diagnostics;
using Xunit;

namespace FsDedup.Tests;

/// <summary>Needs two drives: the ReFS volume as the source, the temp folder's drive as the target.</summary>
public class LinkerTests
{
    const int Big = 20 << 20;

    [RefsFact]
    public void Links_then_robocopy_give_a_whole_copy_and_change_nothing_that_existed()
    {
        using var s = new Scratch(); var t = Path.Combine(Path.GetTempPath(), "fsdedup-link " + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string T(string p) { var f = Path.Combine(t, p); Directory.CreateDirectory(Path.GetDirectoryName(f)!); return f; }
            var film = s.Write("films/film.mkv", 1, Big); File.Copy(film, T("have/film-old-name.mkv"));
            File.SetLastWriteTimeUtc(T("have/film-old-name.mkv"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var fooled = s.Write("films/fooled.mkv", 2, Big); var x = File.ReadAllBytes(fooled); x[1 << 20] ^= 1; File.WriteAllBytes(T("have/fooled.mkv"), x);
            s.Write("new/only here.bin", 3, 300_000); s.Write("small.txt", 4, 100); s.Write("n\u00e4me \u7535\u5f71.bin", 5, 200_000);
            File.Copy(s.Path_("n\u00e4me \u7535\u5f71.bin"), T("have/z.bin"));
            Assert.True(Native.CreateHardLink(s.Path_("films/second name.mkv"), film, out _));
            var existing = Directory.GetFiles(T("have/").TrimEnd('/'), "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))), File.GetLastWriteTimeUtc(f)));
            var before = s.Snapshot(); var copy = Path.Combine(t, "from A");
            DedupOptions O(bool w) => new() { Root = s.Root, CompareWith = t, LinkTo = copy, WhatIf = w };

            var plan = new Linker(O(true)).Run(); Assert.False(Directory.Exists(copy)); Assert.Equal(4, plan.Linked);
            var r = new Linker(O(false)).Run();
            Assert.Empty(r.Errors); Assert.Equal((3L, 1L), (r.Linked, r.Different));
            Assert.Equal(3u, Native.ReadIdentity(T("have/film-old-name.mkv")).Links);
            Assert.False(File.Exists(Path.Combine(copy, "films/fooled.mkv")));

            var p = Process.Start(new ProcessStartInfo("robocopy", r.Robocopy["robocopy ".Length..]) { RedirectStandardOutput = true })!; p.StandardOutput.ReadToEnd(); p.WaitForExit();
            Assert.InRange(p.ExitCode, 0, 7);
            foreach (var f in Directory.GetFiles(s.Root, "*", SearchOption.AllDirectories))
                Assert.Equal(File.ReadAllBytes(f), File.ReadAllBytes(Path.Combine(copy, Path.GetRelativePath(s.Root, f))));
            foreach (var (f, was) in existing) Assert.Equal(was, (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))), File.GetLastWriteTimeUtc(f)));
            Assert.Equal(3u, Native.ReadIdentity(T("have/film-old-name.mkv")).Links);
            Assert.Equal(before, s.Snapshot());
            var again = new Linker(O(false)).Run(); Assert.Equal(0, again.Linked);
        }
        finally { if (Directory.Exists(t)) Directory.Delete(t, true); }
    }

    [WindowsFact]
    public void The_robocopy_command_has_full_paths_and_the_switches_that_protect_links()
    {
        const string tail = " /E /XC /XN /XO /XJ /COPY:DAT /DCOPY:DT /R:1 /W:1 /XD *RECYCLE.BIN \"System Volume Information\"";
        Assert.Equal(@"robocopy E:\ D:\FromE" + tail, Linker.Robocopy(@"E:\", @"D:\FromE\"));
        Assert.StartsWith(@"robocopy ""E:\my films"" ""D:\from E"" /E /XC /XN /XO ", Linker.Robocopy(@"E:\my films\", @"D:\from E"));
    }

    [RefsFact]
    public void Refuses_a_target_on_another_drive_than_the_compared_one()
    {
        using var s = new Scratch(); s.Write("a/x.bin", 1, 100_000);
        Assert.Throws<ArgumentException>(() => new Linker(new DedupOptions { Root = s.Path_("a"), CompareWith = Path.GetTempPath(), LinkTo = s.Path_("b") }).Run());
        Assert.Throws<ArgumentException>(() => new Linker(new DedupOptions { Root = s.Path_("a"), CompareWith = s.Root, LinkTo = s.Path_("b") }).Run());
    }
}
