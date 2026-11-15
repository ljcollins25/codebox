using System.CommandLine;
using System.CommandLine.IO;
using Azure;

namespace Nexis.Azure.Utilities;

/// <summary>
/// A console for public logs (--quiet): only whitelisted lines get through (counts, durations, summaries, runner names), so no blob
/// names, paths, container URLs or SAS can reach the output even when some code path prints them.
/// </summary>
public sealed class SummaryConsole : IConsole
{
    public static readonly string[] AllowedPrefixes = ["SUMMARY ", "RUNNERS ", "WARN ", "ERROR ", "ERRORS ", "PASS ", "transactions: ", "duration: "];

    private readonly IConsole inner;

    public SummaryConsole(IConsole inner)
    {
        this.inner = inner;
        Out = new LineFilter(inner.Out);
        Error = new LineFilter(inner.Error);
    }

    public static IConsole Wrap(IConsole console, bool quiet) => quiet && console is not SummaryConsole ? new SummaryConsole(console) : console;

    public IStandardStreamWriter Out { get; }

    public IStandardStreamWriter Error { get; }

    public bool IsOutputRedirected => inner.IsOutputRedirected;

    public bool IsErrorRedirected => inner.IsErrorRedirected;

    public bool IsInputRedirected => inner.IsInputRedirected;

    /// <summary>An error as "Type[status/code]": enough to diagnose, never a message that could carry names or URLs.</summary>
    public static string ErrorKind(Exception e) => e is RequestFailedException r
        ? $"{r.GetType().Name}[{r.Status}/{r.ErrorCode}]"
        : e.GetType().Name;

    private sealed class LineFilter(IStandardStreamWriter target) : IStandardStreamWriter
    {
        private readonly System.Text.StringBuilder line = new();

        public void Write(string? value)
        {
            if (value == null) return;
            lock (line)
            {
                foreach (var ch in value)
                {
                    if (ch == '\n')
                    {
                        Flush();
                    }
                    else if (ch != '\r')
                    {
                        line.Append(ch);
                    }
                }
            }
        }

        private void Flush()
        {
            var text = line.ToString();
            line.Clear();
            if (AllowedPrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal)))
            {
                target.Write(text + Environment.NewLine);
            }
        }
    }
}
