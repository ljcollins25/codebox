using System.Diagnostics;

namespace Nexis.Azure.Utilities;

/// <summary>
/// The storage server's clock, read once: its time plus what a stopwatch counted since the answer came (owner 2026-12-28).
/// This machine's own clock does not matter. The stopwatch starts after the answer, and the Date header has whole seconds,
/// so Now is a little early, never late: nothing counts as idle or stale too soon.
/// </summary>
public sealed class ServerClock(DateTimeOffset serverTime, Func<TimeSpan>? elapsed = null)
{
    private readonly Func<TimeSpan> elapsed = elapsed ?? StopwatchFromNow();

    public DateTimeOffset Now => serverTime + elapsed();

    private static Func<TimeSpan> StopwatchFromNow()
    {
        var watch = Stopwatch.StartNew();
        return () => watch.Elapsed;
    }

    /// <summary>Reads the server's time from the answer to one Get Blob Properties; null when no answer came (then the machine's clock is all there is).</summary>
    public static async Task<ServerClock?> ReadAsync(global::Azure.Storage.Blobs.Specialized.BlobBaseClient blob, CancellationToken token)
        => await Helpers.ServerTimeAsync(blob, token) is { } time ? new ServerClock(time) : null;
}

/// <summary>A time in the past as given on the command line: a date, or how long ago ("20m"). How long ago is counted from the clock given to <see cref="At"/>, not from when it was parsed.</summary>
public readonly record struct PastTime(DateTimeOffset? Date, TimeSpan Ago)
{
    public DateTimeOffset At(DateTimeOffset now) => Date ?? now - Ago;

    public static implicit operator PastTime(DateTimeOffset date) => new(date, default);

    public static PastTime Parse(string value)
    {
        if (DateTime.TryParse(value, out var d)) return new(d.ToUniversalTime(), default);
        if (DateTimeOffset.TryParse(value, out var dto)) return new(dto, default);
        if (TimeSpan.TryParse(value, out var ts) || TimeSpanSetting.TryParseReadableTimeSpan(value, out ts)) return new(null, ts);
        throw new FormatException($"Unable to parse '{value}' as DateTimeOffset or TimeSpan");
    }
}
