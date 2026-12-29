using Xunit;

namespace FsDedup.Tests;

public class StatusLineTests
{
    [Fact]
    public void A_step_shows_percent_time_left_and_speed()
    {
        var p = new Phase("linking", 100L << 30, 40, null);
        Assert.Equal("linking: 25%, 13 min left, 25 GB of 100 GB, 100 MB/s, 10 of 40 files", StatusLine.Render(p, 25L << 30, 10, 256, 100 << 20));
        Assert.Equal("linking: 99%, 0 s left, 100 GB of 100 GB, 100 MB/s, 40 of 40 files", StatusLine.Render(p, 101L << 30, 40, 256, 100 << 20));
        Assert.Equal("linking: 0%, 0.0 KB of 100 GB, 0 of 40 files", StatusLine.Render(p, 0, 0, 1, 0));
        Assert.Equal("2 h 5 min", StatusLine.Time(7500)); Assert.Equal("5.50 TB", StatusLine.Size((long)(5.5 * (1L << 40))));
    }

    [Fact]
    public void Messages_do_not_mix_with_the_line_and_each_step_leaves_one_line()
    {
        var w = new StringWriter(); var g = new Progress();
        using (var s = new StatusLine(w, g, inPlace: true, everyMs: 20))
        {
            var p = g.Begin("one", 1 << 20, 2); g.Compared(1 << 19); p.FilesDone = 1;
            for (var i = 0; i < 200 && !w.ToString().Contains("50%"); i++) Thread.Sleep(20);
            s.WriteLine("a message"); g.Begin("two", () => "7 found");
        }
        var t = w.ToString();
        Assert.Contains("\rone: 50%", t); Assert.Contains(" \ra message", t);
        Assert.Contains("one: 1 files, 512 KB, took", t); Assert.Contains("two: 7 found, took", t);
    }

    [WindowsFact]
    public void Every_step_of_a_comparison_is_named()
    {
        using var s = new Scratch(); s.Write("A/x.bin", 1, 20 << 20); s.Write("B/x.bin", 1, 20 << 20); s.Write("A/y.bin", 2, 100_000); s.Write("B/y.bin", 2, 100_000);
        var w = new StringWriter();
        new Comparer(new DedupOptions { Root = s.Path_("A"), CompareWith = s.Path_("B"), WhatIf = true, MinSize = 1024 }, w).Run();
        foreach (var step in new[] { "listing: ", "checking starts and ends: 4 files", "checking samples of large files: 2 files, 896 KB", "checking other files whole: 2 files" }) Assert.Contains(step, w.ToString());
    }
}
