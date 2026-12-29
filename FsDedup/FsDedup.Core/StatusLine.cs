using System.Diagnostics;
using System.Globalization;

namespace FsDedup;

/// <summary>One step of a run, with what is done of it. Without totals only what was found so far can be shown.</summary>
public sealed class Phase(string name, long bytes, long files, Func<string>? text)
{
    public string Name => name;
    public long Bytes => bytes;
    public long Files => files;
    public Func<string>? Text => text;
    public long BytesDone, FilesDone;
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
}

/// <summary>
/// Shows the present step on one line that is rewritten in place (a console), or as a line every ten seconds (a log file).
/// Also the writer for every other message of a run, so that the two do not mix. Each finished step leaves one line.
/// </summary>
public sealed class StatusLine : IDisposable
{
    readonly TextWriter? to; readonly bool inPlace; readonly Progress progress; readonly Timer? timer; readonly object gate = new();
    readonly Queue<(double At, long Bytes)> speed = new(); Phase? shown; int drawn;

    public StatusLine(TextWriter? to, Progress progress, bool inPlace, int? everyMs = null)
    {
        this.to = to; this.inPlace = inPlace; this.progress = progress;
        if (to is null) return;
        progress.Finished += Finished;
        var every = everyMs ?? (inPlace ? 500 : 10_000);
        timer = new Timer(_ => Draw(), null, every, every);
    }

    public void WriteLine(string text) { if (to is null) return; lock (gate) { Clear(); to.WriteLine(text); } }
    public void WriteLineIf(bool condition, string text) { if (condition) WriteLine(text); }

    void Clear() { if (drawn > 0) { to!.Write("\r" + new string(' ', drawn) + "\r"); drawn = 0; } }

    void Draw()
    {
        lock (gate)
        {
            if (progress.Now is not { } p) return;
            if (p != shown) { shown = p; speed.Clear(); }
            var at = p.Clock.Elapsed.TotalSeconds; var done = Interlocked.Read(ref p.BytesDone);
            speed.Enqueue((at, done)); while (speed.Count > 2 && at - speed.Peek().At > 60) speed.Dequeue(); // the last minute
            var (t0, b0) = speed.Peek(); var perSecond = at - t0 > 1 ? (done - b0) / (at - t0) : at > 1 ? done / at : 0;
            var text = Render(p, done, Interlocked.Read(ref p.FilesDone), at, perSecond);
            if (!inPlace) { to!.WriteLine(text); return; }
            var width = 79; try { width = Math.Max(20, Console.WindowWidth - 1); } catch (IOException) { }
            if (text.Length > width) text = text[..width];
            to!.Write("\r" + text + new string(' ', Math.Max(0, drawn - text.Length))); drawn = text.Length; to.Flush();
        }
    }

    void Finished(Phase p)
    {
        lock (gate)
        {
            Clear(); var what = p.Text is not null ? p.Text() : $"{p.FilesDone:N0} files, {Size(p.BytesDone)}";
            to!.WriteLine($"{p.Name}: {what}, took {Time(p.Clock.Elapsed.TotalSeconds)}");
        }
    }

    public static string Render(Phase p, long done, long files, double seconds, double perSecond)
    {
        if (p.Text is not null) return $"{p.Name}: {p.Text()}, {Time(seconds)}";
        done = Math.Min(done, p.Bytes);
        var percent = p.Bytes > 0 ? Math.Min(99, (int)(done * 100.0 / p.Bytes)) : 0;
        var left = perSecond > 0 && seconds >= 5 ? $", {Time((p.Bytes - done) / perSecond)} left" : "";
        var speed = seconds >= 2 ? $", {Size((long)perSecond)}/s" : ""; // nothing to say in the first moment
        return $"{p.Name}: {percent}%{left}, {Size(done)} of {Size(p.Bytes)}{speed}, {files:N0} of {p.Files:N0} files";
    }

    public static string Size(long n)
    {
        string F(double v, string unit) => v.ToString(v < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + unit;
        return n switch { >= 1L << 40 => (n / (double)(1L << 40)).ToString("0.00", CultureInfo.InvariantCulture) + " TB", >= 1L << 30 => F(n / (double)(1L << 30), "GB"), >= 1L << 20 => F(n / (double)(1L << 20), "MB"), _ => F(n / 1024.0, "KB") };
    }

    public static string Time(double seconds)
    {
        var s = (long)Math.Ceiling(Math.Max(0, seconds));
        return s < 90 ? $"{s} s" : s < 5400 ? $"{(s + 30) / 60} min" : $"{s / 3600} h {s % 3600 / 60} min";
    }

    public void Dispose()
    {
        if (to is null) return;
        progress.End(); progress.Finished -= Finished; timer!.Dispose(); lock (gate) Clear();
    }
}
