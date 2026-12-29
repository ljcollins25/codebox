using System.Collections.Concurrent;
using System.Diagnostics;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Nexis.Azure.Utilities;

/// <summary>State of a pass lock blob: whether it exists and its metadata (last_success, runner, counts).</summary>
public record LockState(bool Exists, IReadOnlyDictionary<string, string> Metadata);

/// <summary>The blob operations a pass needs on its lock blob. Real: <see cref="AzureLockStore"/>; tests use a fake.</summary>
public interface ILockStore
{
    Task<LockState> ReadAsync(CancellationToken token);

    /// <summary>Takes a 60 s lease (creating the lock blob if missing). Returns null when someone else holds it.</summary>
    Task<string?> AcquireAsync(CancellationToken token);

    Task RenewAsync(string leaseId, CancellationToken token);

    Task WriteMetadataAsync(string leaseId, IDictionary<string, string> metadata, CancellationToken token);

    Task ReleaseAsync(string leaseId, CancellationToken token);
}

/// <summary>Counts storage transactions (one per HTTP call to the service) by kind.</summary>
public sealed class TransactionCounter
{
    private readonly ConcurrentDictionary<string, int> counts = new();

    public void Count(string kind) => counts.AddOrUpdate(kind, 1, (_, v) => v + 1);

    public int Total => counts.Values.Sum();

    public int Get(string kind) => counts.GetValueOrDefault(kind);

    public override string ToString() =>
        $"total={Total} " + string.Join(" ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"));
}

public sealed class AzureLockStore(BlobClientHolder holder) : ILockStore
{
    public AzureLockStore(BlockBlobClient blob, TransactionCounter tx) : this(new BlobClientHolder(blob, tx)) { }

    private BlockBlobClient Blob => holder.Blob;
    private TransactionCounter Tx => holder.Tx;
    private BlobLeaseClient? lease;
    private ServerClock? serverClock;

    /// <summary>The storage server's time: the Date of the first answer about the lock blob (every run starts with one, a refusal has it too),
    /// carried on by a stopwatch. This machine's clock is never used.</summary>
    public DateTimeOffset ServerNow => serverClock?.Now ?? throw new InvalidOperationException("no server time: the storage service has not answered yet");

    private void Answered(Response? response)
    {
        if (serverClock == null && response?.Headers.Date is { } time) serverClock = new ServerClock(time);
    }

    public async Task<LockState> ReadAsync(CancellationToken token)
    {
        try
        {
            Tx.Count("GetProperties");
            var p = await Blob.GetPropertiesAsync(cancellationToken: token);
            Answered(p.GetRawResponse());
            return new LockState(true, new Dictionary<string, string>(p.Value.Metadata, StringComparer.OrdinalIgnoreCase));
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            Answered(e.GetRawResponse());
            return new LockState(false, new Dictionary<string, string>());
        }
    }

    public async Task<string?> AcquireAsync(CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                lease = new BlobLeaseClient(Blob);
                Tx.Count("AcquireLease");
                var r = await lease.AcquireAsync(PassLease.Duration, cancellationToken: token);
                Answered(r.GetRawResponse());
                return r.Value.LeaseId;
            }
            catch (RequestFailedException e) when (e.Status == 409 && e.ErrorCode == "LeaseAlreadyPresent")
            {
                Answered(e.GetRawResponse());
                return null;
            }
            catch (RequestFailedException e) when (e.Status == 404 && attempt == 0)
            {
                try
                {
                    Tx.Count("PutBlob");
                    await Blob.UploadAsync(new MemoryStream(), new BlobUploadOptions
                    {
                        Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
                    }, token);
                }
                catch (RequestFailedException c) when (c.Status is 409 or 412)
                {
                    // someone else created it first
                }
            }
        }

        throw new InvalidOperationException("Could not create or lease the lock blob");
    }

    public async Task RenewAsync(string leaseId, CancellationToken token)
    {
        Tx.Count("RenewLease");
        await lease!.RenewAsync(cancellationToken: token);
    }

    public async Task WriteMetadataAsync(string leaseId, IDictionary<string, string> metadata, CancellationToken token)
    {
        Tx.Count("SetMetadata");
        await Blob.SetMetadataAsync(metadata, new BlobRequestConditions { LeaseId = leaseId }, token);
    }

    public async Task ReleaseAsync(string leaseId, CancellationToken token)
    {
        Tx.Count("ReleaseLease");
        await lease!.ReleaseAsync(cancellationToken: token);
    }
}

public sealed record BlobClientHolder(BlockBlobClient Blob, TransactionCounter Tx);

/// <summary>
/// A held lease: renewed in the background every <c>renewEvery</c>; <see cref="EnsureHeldAsync"/> renews it
/// right now, which fails when somebody else took it. Writers call it before each batch of writes.
/// </summary>
public sealed class PassLease : IAsyncDisposable
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultRenewEvery = TimeSpan.FromSeconds(30);

    private readonly ILockStore store;
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;
    private long lastRenewTick = Environment.TickCount64;
    private volatile bool lost;

    public string Id { get; }

    /// <summary>The lock blob's metadata as read right after the lease was taken (last_success, last_run_&lt;runner&gt;, ...).</summary>
    public IReadOnlyDictionary<string, string> InitialMetadata { get; set; } = new Dictionary<string, string>();

    public bool Lost => lost;

    /// <summary>Cheap check (no call): not known lost and the last renewal is recent enough that the lease cannot have expired.</summary>
    public bool IsHeld => !lost && Environment.TickCount64 - Volatile.Read(ref lastRenewTick) < (Duration - TimeSpan.FromSeconds(5)).TotalMilliseconds;

    public PassLease(ILockStore store, string id, TimeSpan renewEvery)
    {
        this.store = store;
        Id = id;
        loop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(renewEvery, cts.Token);
                    if (!await EnsureHeldAsync(cts.Token)) return;
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>Renews now. Returns false (and stays false) once the lease is lost.</summary>
    public async Task<bool> EnsureHeldAsync(CancellationToken token)
    {
        if (lost) return false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await store.RenewAsync(Id, token);
                Volatile.Write(ref lastRenewTick, Environment.TickCount64);
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (RequestFailedException e) when (e.Status is 404 or 409 or 412)
            {
                break; // definitively lost
            }
            catch (Exception) when (attempt < 2 && IsHeld)
            {
                // transient failure while the lease is still valid: retry
            }
            catch (Exception)
            {
                break;
            }
        }

        lost = true;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { await loop; } catch { }
        cts.Dispose();
    }
}

public record PassOptions
{
    public string Runner { get; init; } = Environment.MachineName;

    /// <summary>When set, a run is skipped while the lock's last_success is newer than this.</summary>
    public TimeSpan? OnlyIfStale { get; init; }

    public TimeSpan RenewEvery { get; init; } = PassLease.DefaultRenewEvery;

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>Where each run leaves its lines (start/end, or skip/held). Null: no run log.</summary>
    public IRunLog? RunLog { get; init; }

    /// <summary>The machine this runs on and this build's version, as written to the run log.</summary>
    public string Host { get; init; } = Environment.MachineName;
    public string Version { get; init; } = RunLogEntry.Version;
}

/// <summary>What a pass did: exit code and the counts to record on the lock blob when it succeeded.</summary>
public record PassResult(int ExitCode, IDictionary<string, string> Counts);

public static class PassRunner
{
    public const string LastSuccess = "last_success";
    public const string RunnerKey = "runner";
    public const string LastRunPrefix = "last_run_";

    /// <summary>Metadata keys must be identifiers: letters, digits and underscore.</summary>
    public static string RunnerKeyName(string runner) =>
        LastRunPrefix + new string(runner.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    public static async Task<int> RunAsync(
        ILockStore lockStore,
        PassOptions options,
        string passName,
        Action<string> log,
        Func<PassLease, CancellationToken, Task<PassResult>> work,
        CancellationToken token)
    {
        var runId = Guid.NewGuid().ToString("N")[..8];
        var watch = Stopwatch.StartNew();

        // One line of the run log; a failure to write it is reported and never fails the pass
        async Task Note(string type, Action<Dictionary<string, object?>>? more = null)
        {
            if (options.RunLog == null) return;
            try
            {
                var entry = RunLogEntry.New(options, passName, type, runId);
                more?.Invoke(entry);
                await options.RunLog.AppendAsync(System.Text.Json.JsonSerializer.Serialize(entry), token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log($"PASS {passName}: could not write the run log: {SummaryConsole.ErrorKind(e)}");
            }
        }

        void Fresh(Dictionary<string, object?> entry, LockState s)
        {
            entry["lastSuccess"] = s.Metadata.GetValueOrDefault(LastSuccess);
            entry["by"] = s.Metadata.GetValueOrDefault(RunnerKey);
        }

        void End(Dictionary<string, object?> entry, string result, PassResult? r, Exception? error = null)
        {
            entry["result"] = result;
            if (r != null) { entry["exit"] = r.ExitCode; entry["n"] = RunLogEntry.Counts(r.Counts); }
            if (error != null) entry["error"] = SummaryConsole.ErrorKind(error);
            entry["s"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
        }

        if (options.OnlyIfStale is { } stale)
        {
            var state0 = await lockStore.ReadAsync(token);
            if (IsFresh(state0, options, stale, passName, log))
            {
                // Skipped, but still record that this runner ran (a silently disabled scheduler must be noticed)
                await RecordSeenAsync(lockStore, options, passName, log, token);
                await Note("skip", e => Fresh(e, state0));
                return 0;
            }
        }

        var leaseId = await lockStore.AcquireAsync(token);
        if (leaseId == null)
        {
            log($"PASS {passName}: held by another runner; nothing to do");
            await Note("held");
            return 0;
        }

        await using var lease = new PassLease(lockStore, leaseId, options.RenewEvery);
        try
        {
            var state = await lockStore.ReadAsync(token);
            lease.InitialMetadata = state.Metadata;
            if (options.OnlyIfStale is { } stale2 && IsFresh(state, options, stale2, passName, log))
            {
                await lockStore.WriteMetadataAsync(leaseId, Merge(state.Metadata, options, null), token);
                await Note("skip", e => Fresh(e, state));
                return 0;
            }

            await Note("start");
            PassResult result;
            try
            {
                result = await work(lease, token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await Note("end", x => End(x, "error", null, e));
                throw;
            }

            if (lease.Lost)
            {
                log($"PASS {passName}: lease lost during the run; stopped. Another runner holds the lock now");
                await Note("end", x => End(x, "lease-lost", result));
                return result.ExitCode != 0 ? result.ExitCode : 2;
            }

            if (!await lease.EnsureHeldAsync(token))
            {
                log($"PASS {passName}: lease lost before recording the run");
                await Note("end", x => End(x, "lease-lost", result));
                return result.ExitCode != 0 ? result.ExitCode : 2;
            }

            // last_run_<runner> is recorded for every run; last_success only when it succeeded (no last_success: fallbacks keep trying)
            try
            {
                await lockStore.WriteMetadataAsync(leaseId, Merge(state.Metadata, options, result.ExitCode == 0 ? result.Counts : null), token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await Note("end", x => End(x, "lock-write-failed", result, e));
                throw;
            }

            await Note("end", x => End(x, result.ExitCode == 0 ? "ok" : "failed", result));
            return result.ExitCode;
        }
        finally
        {
            try { await lockStore.ReleaseAsync(leaseId, CancellationToken.None); }
            catch (Exception) { /* the lease just expires */ }
        }
    }

    private static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string> existing, PassOptions options, IDictionary<string, string>? successCounts)
    {
        var now = options.Clock().UtcDateTime.ToString("o");
        var md = new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase) { [RunnerKeyName(options.Runner)] = now };
        if (successCounts != null)
        {
            foreach (var kv in successCounts) md[kv.Key] = kv.Value;
            md[LastSuccess] = now;
            md[RunnerKey] = options.Runner;
        }

        return md;
    }

    /// <summary>For a skipped run: take the lease briefly just to write last_run_&lt;runner&gt;. If somebody holds it, they are running and record themselves.</summary>
    private static async Task RecordSeenAsync(ILockStore store, PassOptions options, string passName, Action<string> log, CancellationToken token)
    {
        var leaseId = await store.AcquireAsync(token);
        if (leaseId == null) return;
        try
        {
            var state = await store.ReadAsync(token);
            await store.WriteMetadataAsync(leaseId, Merge(state.Metadata, options, null), token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"PASS {passName}: could not record last run: {SummaryConsole.ErrorKind(e)}");
        }
        finally
        {
            try { await store.ReleaseAsync(leaseId, CancellationToken.None); } catch (Exception) { }
        }
    }

    private static bool IsFresh(LockState state, PassOptions options, TimeSpan stale, string passName, Action<string> log)
    {
        if (state.Metadata.TryGetValue(LastSuccess, out var text)
            && DateTimeOffset.TryParse(text, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var last)
            && options.Clock() - last < stale)
        {
            var by = state.Metadata.GetValueOrDefault(RunnerKey, "?");
            log($"PASS {passName}: last success {last:o} by {by} is newer than {stale}; skipping");
            return true;
        }

        return false;
    }
}
