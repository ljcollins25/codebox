namespace FsDedup;

/// <summary>Everything the command line can say.</summary>
public sealed class DedupOptions
{
    public const long DefaultMinSize = 64 * 1024;

    public required string Root { get; set; }
    public bool WhatIf { get; set; }
    public long MinSize { get; set; } = DefaultMinSize;
    /// <summary>
    /// Files of at least this size are matched by samples (start, end and seven places between) instead of being read
    /// whole; 0 = always read whole. A replacement still compares every byte first, so this changes only the report.
    /// </summary>
    public long SampleFrom { get; set; } = 16L << 20;

    /// <summary>A second folder, usually another drive: report what the two have in common. Never changes a file.</summary>
    public string? CompareWith { get; set; }

    /// <summary>With <see cref="CompareWith"/>: a folder on that drive that is to hold a copy of <see cref="Root"/>; what the drive already has is hard-linked there.</summary>
    public string? LinkTo { get; set; }

    /// <summary>Only print the robocopy command for <see cref="Root"/> to <see cref="LinkTo"/>; look at nothing.</summary>
    public bool RobocopyCommand { get; set; }

    public int Threads { get; set; } = Math.Clamp(Environment.ProcessorCount, 1, 4);
    public string? CachePath { get; set; }
    public bool Verbose { get; set; }
    public bool Json { get; set; }

    /// <summary>Progress on one line that is rewritten (a console) instead of a line now and then.</summary>
    public bool ProgressInPlace { get; set; }

    /// <summary>"clone" is the only mode implemented; "hardlink" is reserved (see <see cref="IDedupStrategy"/>).</summary>
    public string Mode { get; set; } = "clone";

    /// <summary>
    /// Longest wait, in seconds, for the volume's free space to show the bytes freed (ReFS returns freed clusters
    /// 10-15 s late, in one jump). The wait ends as soon as 90% of them are back. 0 reads free space at once.
    /// </summary>
    public int SettleSeconds { get; set; } = 30;
}

/// <summary>Test seams: called between the steps of a replacement so a test can change a file at an exact moment.</summary>
public sealed class RunHooks
{
    /// <summary>Before the duplicate is opened for replacement (it is not yet held; writers can still get in).</summary>
    public Action<string>? AfterHash { get; set; }

    /// <summary>After the byte-for-byte verification, before the final re-check (the duplicate is held open here).</summary>
    public Action<string>? BeforeSwap { get; set; }

    /// <summary>Replaces the strategy's per-original reference limit (to test group splitting with small groups).</summary>
    public int? MaxReferencesOverride { get; set; }

}
