using Xunit;

namespace FsDedup.Tests;

public class SampleAndCompareTests
{
    const int Big = 20 << 20;

    [WindowsFact]
    public void A_large_file_is_sampled_and_a_change_in_the_middle_is_seen()
    {
        using var s = new Scratch();
        var a = s.Write("a.bin", 1, Big); s.Write("same.bin", 1, Big);
        var b = File.ReadAllBytes(a); b[Big / 2 + 100] ^= 1; File.WriteAllBytes(s.Path_("other.bin"), b);
        var r = s.Run(whatIf: true);
        Assert.Equal(1, r.Groups); Assert.Equal(1, r.DuplicateFiles); Assert.True(r.GroupList[0].Sampled);
        Assert.True(r.BytesHashed <= 3 * 9 * 65536, $"read {r.BytesHashed}");
    }

    [WindowsFact]
    public void A_change_between_the_samples_fools_the_report_but_never_a_replacement()
    {
        using var s = new Scratch();
        var a = s.Write("a.bin", 1, Big);
        var b = File.ReadAllBytes(a); b[1 << 20] ^= 1; var p = s.Path_("b.bin"); File.WriteAllBytes(p, b);
        Assert.Equal(1, s.Run(whatIf: true).Groups);
        Assert.Equal(0, s.Run(whatIf: true, configure: o => o.SampleFrom = 0).Groups);
        File.Delete(s.Path_(".fsdedup-cache.jsonl"));
        var r = s.Run(whatIf: false, mode: "hardlink");
        Assert.Equal(0, r.FilesReplaced);
        Assert.Equal(b, File.ReadAllBytes(p));
        Assert.NotEqual(File.ReadAllBytes(a), File.ReadAllBytes(p));
    }

    [WindowsFact]
    public void Two_folders_are_compared_and_nothing_is_written()
    {
        using var s = new Scratch();
        s.Write("A/x/one.bin", 1, 300_000); s.Write("A/y/one.bin", 1, 300_000); s.Write("A/only.bin", 2, 300_000);
        s.Write("B/z/one.bin", 1, 300_000); s.Write("B/big.bin", 3, Big); s.Write("B/z/new.bin", 4, 200_000);
        s.Write("A/big.bin", 3, Big);
        var before = s.Snapshot();
        var r = new Comparer(new DedupOptions { Root = s.Path_("A"), CompareWith = s.Path_("B"), WhatIf = true, MinSize = 1024 }).Run();
        Assert.Equal(before, s.Snapshot());
        Assert.Equal((4L, 1L, 300_000L), (r.A.Files, r.A.ExtraCopies, r.A.ExtraBytes));
        Assert.Equal((3L, 0L), (r.B.Files, r.B.ExtraCopies));
        Assert.Equal(300_000L + Big, r.B.AlsoOnOtherBytes);
        Assert.Equal(600_000L + Big, r.A.AlsoOnOtherBytes);
        Assert.Equal(300_000L * 2 + 200_000 + Big, r.BytesOnceEach);
        Assert.Equal((2L, 300_000L + Big), (r.CommonFiles, r.CommonBytes));
        // S|T = S&T + (S-T) + (T-S), each content once
        Assert.Equal(r.BytesOnceEach, r.A.Bytes - r.A.ExtraBytes + r.B.Bytes - r.B.ExtraBytes - r.CommonBytes);
        Assert.Empty(r.Errors);
    }

    [WindowsFact]
    public void Comparing_refuses_to_change_anything()
    {
        using var s = new Scratch();
        Assert.Throws<ArgumentException>(() => new Comparer(new DedupOptions { Root = s.Root, CompareWith = s.Root }).Run());
    }
}
