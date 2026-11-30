using System.Reflection;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;

namespace Nexis.Azure.Utilities;

/// <summary>
/// The run log of a drive: one small JSON line per event of a pass (ghost or keepalive), appended to an append blob
/// beside the locks. A pass that does its work writes "start" and "end"; a pass that has nothing to do writes one
/// line ("skip": somebody's last success is recent; "held": another runner holds the lock). Not an exhaustive log:
/// who ran (runner, machine, version), whether it listed or skipped, and the top-level counts.
/// </summary>
public interface IRunLog
{
    Task AppendAsync(string line, CancellationToken token);
}

/// <summary>
/// nexis/logs/runs-yyyy-MM.jsonl (UTC month) under the drive's prefix. An append blob holds 50,000 appends;
/// when a month's blob is full the log goes on in runs-yyyy-MM.2.jsonl, .3 and so on.
/// </summary>
public sealed class AzureRunLog(BlobContainerClient container, string? prefix, TransactionCounter tx, Func<DateTimeOffset>? clock = null) : IRunLog
{
    public const string Folder = "nexis/logs/";
    public const int MaxParts = 20;
    private int part = 1;

    public static string BlobName(string? prefix, DateTimeOffset at, int part) =>
        $"{prefix}{Folder}runs-{at.UtcDateTime:yyyy-MM}{(part <= 1 ? "" : "." + part)}.jsonl";

    public async Task AppendAsync(string line, CancellationToken token)
    {
        var data = Encoding.UTF8.GetBytes(line + "\n");
        var at = (clock ?? (() => DateTimeOffset.UtcNow))();
        for (; part <= MaxParts; part++)
        {
            var blob = container.GetAppendBlobClient(BlobName(prefix, at, part));
            bool full = false;
            for (int attempt = 0; attempt < 2 && !full; attempt++)
            {
                try
                {
                    tx.Count("AppendBlock");
                    await blob.AppendBlockAsync(new MemoryStream(data), cancellationToken: token);
                    return;
                }
                catch (RequestFailedException e) when (e.Status == 404 && attempt == 0)
                {
                    tx.Count("PutBlob");
                    try { await blob.CreateIfNotExistsAsync(cancellationToken: token); }
                    catch (RequestFailedException c) when (c.Status is 409 or 412) { /* someone else created it first */ }
                }
                catch (RequestFailedException e) when (e.Status == 409 && e.ErrorCode is "BlockCountExceeded" or "MaxBlobSizeConditionNotMet")
                {
                    full = true; // this month's blob is full: go on in the next part
                }
            }

            if (!full) throw new InvalidOperationException("Could not create or append to the run log blob");
        }

        throw new InvalidOperationException("The run log has no part left for this month");
    }
}

/// <summary>Builds the lines of the run log.</summary>
public static class RunLogEntry
{
    /// <summary>This build's version without the commit hash suffix (for example 1.0.0-Dev-20261129.118-ced6d4c).</summary>
    public static readonly string Version =
        (Assembly.GetEntryAssembly() ?? typeof(RunLogEntry).Assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "?";

    /// <summary>The fields every line has. t: start | end | skip | held.</summary>
    public static Dictionary<string, object?> New(PassOptions options, string pass, string type, string runId) => new()
    {
        ["at"] = options.Clock().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        ["t"] = type,
        ["pass"] = pass,
        ["runner"] = options.Runner,
        ["host"] = options.Host,
        ["ver"] = options.Version,
        ["run"] = runId,
    };

    /// <summary>The counts of a pass as numbers where they are numbers.</summary>
    public static Dictionary<string, object> Counts(IDictionary<string, string> counts) =>
        counts.ToDictionary(kv => kv.Key, kv => long.TryParse(kv.Value, out var n) ? (object)n : kv.Value);
}
