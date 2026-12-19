using System.CommandLine.IO;
using Azure;
using FluentAssertions;

namespace Nexis.Azure.Utilities.Tests;

public class KeepAliveTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
    private const string Prefix = "gd+20261101+120000+";

    private sealed class FakeGhostStore(params GhostInfo[] ghosts) : IGhostStore
    {
        public List<GhostInfo> Ghosts = [.. ghosts];
        public List<(string Name, string Id)> Puts = [];
        public List<(string Name, Dictionary<string, string> Tags)> TagWrites = [];
        public int Finds;
        public int TagReads;
        public Action<string>? OnTagRead;
        public Func<string, Exception?>? FailPut;

        public Task<IReadOnlyList<GhostInfo>> FindGhostsAsync(CancellationToken token)
        {
            Finds++;
            return Task.FromResult<IReadOnlyList<GhostInfo>>(Ghosts);
        }

        /// <summary>The blob's tags as they are now (a write or a test's "another writer" changes them); a blob not here has its query tags.</summary>
        public Dictionary<string, Dictionary<string, string>?> Current = [];
        /// <summary>Called just before each tag write is judged: a test changes Current here to play another writer.</summary>
        public Action<string, int>? BeforeSetTags;
        public int SetTagCalls;

        Dictionary<string, string>? Now(string name) => Current.TryGetValue(name, out var c) ? c : Ghosts.FirstOrDefault(x => x.Name == name)?.Tags is { } t ? new Dictionary<string, string>(t) : null;

        public Task<IReadOnlyDictionary<string, string>?> GetTagsAsync(string blobName, CancellationToken token)
        {
            Interlocked.Increment(ref TagReads);
            OnTagRead?.Invoke(blobName);
            lock (Current) return Task.FromResult<IReadOnlyDictionary<string, string>?>(Now(blobName) is { } t ? new Dictionary<string, string>(t) : null);
        }

        public Task PutBlockAsync(string blobName, string blockId, CancellationToken token)
        {
            if (FailPut?.Invoke(blobName) is { } ex) throw ex;
            lock (Puts) Puts.Add((blobName, blockId));
            return Task.CompletedTask;
        }

        public Func<int, Exception?>? SetTagsThrows;
        /// <summary>Like Azure with the exact tag condition: the write lands only when every tag still has the value read (ghost.Tags).</summary>
        public Task<bool> SetTagsAsync(GhostInfo ghost, IDictionary<string, string> tags, CancellationToken token)
        {
            lock (Current)
            {
                if (SetTagsThrows?.Invoke(SetTagCalls) is { } boom) { SetTagCalls++; throw boom; }
                BeforeSetTags?.Invoke(ghost.Name, SetTagCalls++);
                var now = Now(ghost.Name);
                if (now == null || ghost.Tags.Any(kv => !now.TryGetValue(kv.Key, out var v) || v != kv.Value)) return Task.FromResult(false);
                Current[ghost.Name] = new Dictionary<string, string>(tags);
            }
            lock (TagWrites) TagWrites.Add((ghost.Name, new Dictionary<string, string>(tags)));
            return Task.FromResult(true);
        }

        public int Writes => Puts.Count + TagWrites.Count;

        /// <summary>The storage server's time (null: unreadable, the pass falls back to its clock).</summary>
        public DateTimeOffset? ServerNow = KeepAliveTests.Now;
        public Task<DateTimeOffset?> ServerTimeAsync(CancellationToken token) => Task.FromResult(ServerNow);
    }

    private sealed class FakeLockStore : ILockStore
    {
        public bool HeldByOther;
        public Dictionary<string, string> Metadata = [];
        public int FailRenewFromCall = int.MaxValue;
        public int Reads, Acquires, Renews, Releases;
        public Dictionary<string, string>? Written;

        public Task<LockState> ReadAsync(CancellationToken token)
        {
            Reads++;
            return Task.FromResult(new LockState(true, Metadata));
        }

        public Task<string?> AcquireAsync(CancellationToken token)
        {
            Acquires++;
            return Task.FromResult<string?>(HeldByOther ? null : "lease-1");
        }

        public Task RenewAsync(string leaseId, CancellationToken token)
        {
            if (Interlocked.Increment(ref Renews) >= FailRenewFromCall)
            {
                throw new RequestFailedException(409, "lease lost", "LeaseIdMismatchWithLeaseOperation", null);
            }

            return Task.CompletedTask;
        }

        public Task WriteMetadataAsync(string leaseId, IDictionary<string, string> metadata, CancellationToken token)
        {
            // like Azure: a metadata name must be a C# identifier, else 400 InvalidMetadata
            foreach (var k in metadata.Keys)
                if (!System.Text.RegularExpressions.Regex.IsMatch(k, "^[A-Za-z_][A-Za-z0-9_]*$")) throw new RequestFailedException(400, $"invalid metadata name '{k}'", "InvalidMetadata", null);
            Written = new Dictionary<string, string>(metadata);
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string leaseId, CancellationToken token)
        {
            Releases++;
            return Task.CompletedTask;
        }
    }

    private static GhostInfo Ghost(string name, TimeSpan? dueIn, TimeSpan? lastAgo, string prefix = Prefix)
    {
        var tags = new Dictionary<string, string>
        {
            ["ghostd_state"] = "ghost",
            ["ghostd_block_prefix"] = prefix,
            ["ghostd_size"] = "20",
        };
        if (dueIn != null) tags["ghostd_keepalive_due"] = (Now + dueIn.Value).UtcDateTime.ToString("o");
        if (lastAgo != null) tags["ghostd_keepalive_time"] = (Now - lastAgo.Value).UtcDateTime.ToString("o");
        return new GhostInfo(name, tags);
    }

    private static (KeepAliveOperation Op, TestConsole Console) Make(Action<KeepAliveOperation>? configure = null)
    {
        var console = new TestConsole();
        var op = new KeepAliveOperation(console, CancellationToken.None)
        {
            Uri = new Uri("https://example.invalid/container"),
            Clock = () => Now,
            Runner = "test-runner",
            RenewEvery = TimeSpan.FromHours(1),
        };
        configure?.Invoke(op);
        return (op, console);
    }

    private sealed class FakeRunLog : IRunLog
    {
        public readonly List<System.Text.Json.JsonElement> Lines = [];
        public bool Fail;

        public Task AppendAsync(string line, CancellationToken token)
        {
            if (Fail) throw new RequestFailedException(403, "no append permission", "AuthorizationPermissionMismatch", null);
            line.Should().NotContain("\n");
            Lines.Add(System.Text.Json.JsonDocument.Parse(line).RootElement);
            return Task.CompletedTask;
        }
    }

    private static PassOptions LogOptions(FakeRunLog runLog, TimeSpan? onlyIfStale = null) =>
        new() { Runner = "aca-wus2", Host = "box-1", Version = "1.0.0-test", Clock = () => Now, OnlyIfStale = onlyIfStale, RunLog = runLog };

    [Fact]
    public async Task Run_log_gets_a_start_line_and_an_end_line_with_the_counts()
    {
        var runLog = new FakeRunLog();
        var counts = DehydrateOperation.SummaryCounts(200, 3, 0, 0, 70, 5, 2, 234_000_000_000, 7_000, 177_000_000_000, 4_096, 0);

        var exit = await PassRunner.RunAsync(new FakeLockStore(), LogOptions(runLog), "ghost", _ => { }, (_, _) => Task.FromResult(new PassResult(0, counts)), default);

        exit.Should().Be(0);
        runLog.Lines.Should().HaveCount(2);
        var (start, end) = (runLog.Lines[0], runLog.Lines[1]);
        start.GetProperty("t").GetString().Should().Be("start");
        end.GetProperty("t").GetString().Should().Be("end");
        end.GetProperty("run").GetString().Should().Be(start.GetProperty("run").GetString());
        foreach (var line in runLog.Lines)
        {
            line.GetProperty("pass").GetString().Should().Be("ghost");
            line.GetProperty("runner").GetString().Should().Be("aca-wus2");
            line.GetProperty("host").GetString().Should().Be("box-1");
            line.GetProperty("ver").GetString().Should().Be("1.0.0-test");
        }

        end.GetProperty("result").GetString().Should().Be("ok");
        end.GetProperty("exit").GetInt32().Should().Be(0);
        end.GetProperty("n").GetProperty("blobs").GetInt64().Should().Be(200);
        end.GetProperty("n").GetProperty("ghosted").GetInt64().Should().Be(3);
        end.GetProperty("n").GetProperty("bytes_committed").GetInt64().Should().Be(234_000_000_000);
        end.GetProperty("n").GetProperty("bytes_ghost").GetInt64().Should().Be(7_000);
        end.GetProperty("n").GetProperty("bytes_ignored").GetInt64().Should().Be(177_000_000_000);
        end.GetProperty("n").GetProperty("bytes_ghosted").GetInt64().Should().Be(4_096);
        end.GetRawText().Length.Should().BeLessThan(400, "an entry stays small");
    }

    [Fact]
    public async Task Run_log_gets_one_skip_line_naming_whose_success_is_recent()
    {
        var runLog = new FakeRunLog();
        var locks = new FakeLockStore();
        locks.Metadata["last_success"] = (Now - TimeSpan.FromHours(1)).UtcDateTime.ToString("o");
        locks.Metadata["runner"] = "hexad-vps";
        bool worked = false;

        var exit = await PassRunner.RunAsync(locks, LogOptions(runLog, TimeSpan.FromHours(5)), "ghost", _ => { }, (_, _) => { worked = true; return Task.FromResult(new PassResult(0, new Dictionary<string, string>())); }, default);

        exit.Should().Be(0);
        worked.Should().BeFalse();
        runLog.Lines.Should().ContainSingle();
        runLog.Lines[0].GetProperty("t").GetString().Should().Be("skip");
        runLog.Lines[0].GetProperty("by").GetString().Should().Be("hexad-vps");
    }

    [Fact]
    public async Task Run_log_gets_one_held_line_when_another_runner_has_the_lock()
    {
        var runLog = new FakeRunLog();

        await PassRunner.RunAsync(new FakeLockStore { HeldByOther = true }, LogOptions(runLog), "keepalive", _ => { }, (_, _) => throw new InvalidOperationException("must not run"), default);

        runLog.Lines.Should().ContainSingle();
        runLog.Lines[0].GetProperty("t").GetString().Should().Be("held");
        runLog.Lines[0].GetProperty("pass").GetString().Should().Be("keepalive");
    }

    [Fact]
    public async Task A_run_log_that_cannot_be_written_does_not_fail_the_pass()
    {
        var runLog = new FakeRunLog { Fail = true };
        var said = new List<string>();
        var locks = new FakeLockStore();

        var exit = await PassRunner.RunAsync(locks, LogOptions(runLog), "ghost", said.Add, (_, _) => Task.FromResult(new PassResult(0, new Dictionary<string, string> { ["blobs"] = "1" })), default);

        exit.Should().Be(0);
        locks.Written.Should().ContainKey("last_success");
        said.Should().Contain(l => l.Contains("could not write the run log"));
    }

    [Fact]
    public void Run_log_blobs_are_one_per_month_with_numbered_overflow_parts()
    {
        var at = new DateTimeOffset(2026, 11, 30, 23, 59, 0, TimeSpan.Zero);
        AzureRunLog.BlobName(null, at, 1).Should().Be("nexis/logs/runs-2026-11.jsonl");
        AzureRunLog.BlobName("sub/", at, 2).Should().Be("sub/nexis/logs/runs-2026-11.2.jsonl");
    }

    [Fact]
    public void Dehydrate_pass_counts_are_valid_metadata_names()
    {
        var counts = DehydrateOperation.SummaryCounts(10, 1, 2, 0, 3, 4, 5);
        Assert.All(counts.Keys, k => Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", k));
        Assert.Equal("4", counts["not_block"]); Assert.Equal("5", counts["changed"]);
    }

    [Fact]
    public void Dehydrate_pass_counts_carry_the_byte_totals_and_keep_the_old_names()
    {
        var counts = DehydrateOperation.SummaryCounts(10, 1, 2, 0, 3, 4, 5, 234_000_000_000, 7_000, 177_000_000_000, 4_096, 1_024);
        Assert.All(counts.Keys, k => Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", k));
        Assert.Equal("234000000000", counts["bytes_committed"]);
        Assert.Equal("7000", counts["bytes_ghost"]);
        Assert.Equal("177000000000", counts["bytes_ignored"]);
        Assert.Equal("4096", counts["bytes_ghosted"]);
        Assert.Equal("1024", counts["bytes_hydrated"]);
        Assert.Equal("10", counts["blobs"]); Assert.Equal("1", counts["ghosted"]); Assert.Equal("2", counts["hydrated"]);
        Assert.Equal("3", counts["ignored"]); Assert.Equal("4", counts["not_block"]); Assert.Equal("5", counts["changed"]);
    }

    [Fact]
    public void Ghost_size_tag_that_is_missing_or_unparsable_counts_zero()
    {
        DehydrateOperation.TagSize(new Dictionary<string, string> { ["ghostd_size"] = "123" }).Should().Be(123);
        DehydrateOperation.TagSize(new Dictionary<string, string>()).Should().Be(0);
        DehydrateOperation.TagSize(new Dictionary<string, string> { ["ghostd_size"] = "abc" }).Should().Be(0);
        DehydrateOperation.TagSize(new Dictionary<string, string> { ["ghostd_size"] = "-5" }).Should().Be(0);
        DehydrateOperation.TagSize(null).Should().Be(0);
    }

    [Fact]
    public async Task Keepalive_pass_reports_bytes_ghost_in_the_lock_metadata_and_summary_and_a_ghost_without_size_counts_zero()
    {
        var noSize = Ghost("b", TimeSpan.FromHours(-1), TimeSpan.FromDays(5));
        var tags = new Dictionary<string, string>(noSize.Tags);
        tags.Remove("ghostd_size");
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)), new GhostInfo("b", tags), Ghost("c", TimeSpan.FromDays(2), TimeSpan.FromDays(2)));
        var locks = new FakeLockStore();
        var (op, console) = Make();

        (await op.RunAsync(store, locks)).Should().Be(0);

        locks.Written!["bytes_ghost"].Should().Be("40");   // 20 + (no tag: 0) + 20
        console.Out.ToString().Should().Contain("bytes_ghost=40");
    }

    [Fact]
    public async Task Due_ghost_gets_one_put_block_and_one_set_tags()
    {
        var ghost = Ghost("a/file1.bin", TimeSpan.FromHours(-1), TimeSpan.FromDays(5));
        var store = new FakeGhostStore(ghost);
        var locks = new FakeLockStore();
        var (op, _) = Make();

        var exit = await op.RunAsync(store, locks);

        exit.Should().Be(0);
        store.Puts.Should().HaveCount(1);
        store.TagWrites.Should().HaveCount(1);
        var id = store.Puts[0].Id;
        id.Length.Should().Be(Timestamp.Now.ToBlockId(0).Length);
        id.Length.Should().Be(Prefix.Length + 5);
        id.StartsWith(Prefix, StringComparison.Ordinal).Should().BeFalse();
        var tags = store.TagWrites[0].Tags;
        tags.Should().NotContainKey("ghostd_keepalive_due");   // 2026-11-30: no stored due time
        tags["ghostd_keepalive_time"].Should().Be(Now.UtcDateTime.ToString("o"));
        tags["ghostd_block_prefix"].Should().Be(Prefix);
        locks.Written.Should().NotBeNull();
        locks.Written!["runner"].Should().Be("test-runner");
        locks.Written["last_success"].Should().Be(Now.UtcDateTime.ToString("o"));
        locks.Written["kept_alive"].Should().Be("1");
        locks.Releases.Should().Be(1);
    }

    [Fact]
    public async Task Not_due_ghosts_are_not_touched()
    {
        var store = new FakeGhostStore(
            Ghost("a", TimeSpan.FromDays(2), TimeSpan.FromDays(2)),   // last 2 days ago: not due at 3 days
            Ghost("b", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)),
            Ghost("c", TimeSpan.FromDays(4), TimeSpan.FromDays(1)));
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Puts.Select(p => p.Name).Should().Equal("b");
        store.TagWrites.Select(p => p.Name).Should().Equal("b");
    }

    [Fact]
    public async Task Ghost_without_keepalive_time_is_judged_by_its_refresh_time_and_tagged()
    {
        var legacy = new GhostInfo("old.bin", new Dictionary<string, string>
        {
            ["ghostd_state"] = "ghost",
            ["ghostd_block_prefix"] = Prefix,
            ["ghostd_refresh_time"] = (Now - TimeSpan.FromDays(4)).UtcDateTime.ToString("o"),
        });
        var store = new FakeGhostStore(legacy);
        var (op, console) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Puts.Should().HaveCount(1);
        store.TagWrites.Should().HaveCount(1);
        store.TagWrites[0].Tags.Should().ContainKey("ghostd_keepalive_time").And.NotContainKey("ghostd_keepalive_due");
        console.Out.ToString().Should().Contain("legacy_tagged=1");
    }

    [Fact]
    public async Task Lease_held_by_another_runner_exits_zero_without_writes()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        var locks = new FakeLockStore { HeldByOther = true };
        var (op, console) = Make();

        (await op.RunAsync(store, locks)).Should().Be(0);

        store.Writes.Should().Be(0);
        store.Finds.Should().Be(0);
        locks.Written.Should().BeNull();
        console.Out.ToString().Should().Contain("held by another runner");
    }

    [Fact]
    public async Task Lease_lost_mid_run_stops_before_the_next_batch()
    {
        var ghosts = Enumerable.Range(0, 5).Select(i => Ghost($"g{i}", TimeSpan.FromHours(-1), TimeSpan.FromDays(5))).ToArray();
        var store = new FakeGhostStore(ghosts);
        var locks = new FakeLockStore { FailRenewFromCall = 2 }; // batch 1 check ok, batch 2 check fails
        var (op, console) = Make(o => { o.BatchSize = 2; o.Parallelism = 1; });

        var exit = await op.RunAsync(store, locks);

        exit.Should().Be(2);
        store.Puts.Should().HaveCount(2);
        store.TagWrites.Should().HaveCount(2);
        locks.Written.Should().BeNull("no last_success when the lease was lost");
        console.Out.ToString().Should().Contain("STOPPED_LEASE_LOST");
    }

    [Fact]
    public async Task Only_if_stale_skips_when_last_success_is_recent()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        var locks = new FakeLockStore();
        locks.Metadata["last_success"] = (Now - TimeSpan.FromHours(1)).UtcDateTime.ToString("o");
        locks.Metadata["runner"] = "vps";
        var (op, console) = Make(o => o.OnlyIfStale = TimeSpan.FromHours(30));

        (await op.RunAsync(store, locks)).Should().Be(0);

        store.Finds.Should().Be(0);
        store.Writes.Should().Be(0);
        console.Out.ToString().Should().Contain("skipping");
        // a skipped run still records that this runner ran, and leaves last_success alone
        locks.Written.Should().NotBeNull();
        locks.Written!["last_run_test_runner"].Should().Be(Now.UtcDateTime.ToString("o"));
        locks.Written["last_success"].Should().Be(locks.Metadata["last_success"]);
        locks.Written["runner"].Should().Be("vps");
        locks.Releases.Should().Be(1);
    }

    [Fact]
    public async Task Only_if_stale_runs_when_last_success_is_old()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        var locks = new FakeLockStore();
        locks.Metadata["last_success"] = (Now - TimeSpan.FromHours(31)).UtcDateTime.ToString("o");
        var (op, _) = Make(o => o.OnlyIfStale = TimeSpan.FromHours(30));

        (await op.RunAsync(store, locks)).Should().Be(0);

        store.Puts.Should().HaveCount(1);
        locks.Written!["last_success"].Should().Be(Now.UtcDateTime.ToString("o"));
    }

    [Fact]
    public async Task Summary_exit_code_is_non_zero_when_a_ghost_is_older_than_six_days()
    {
        // Not due (so never touched) but last keep-alive 6.5 days ago: must fail loudly
        var store = new FakeGhostStore(
            Ghost("fresh", TimeSpan.FromDays(4), TimeSpan.FromDays(1)),
            Ghost("old", TimeSpan.FromDays(1), TimeSpan.FromDays(6.5)));
        var locks = new FakeLockStore();
        var (op, console) = Make(o => o.KeepAliveInterval = TimeSpan.FromDays(7));   // 2026-11-30: due comes from the time; a 7-day scanner leaves "old" untouched

        (await op.RunAsync(store, locks)).Should().Be(1);

        store.Writes.Should().Be(0);
        locks.Written.Should().NotBeNull();
        locks.Written!.Should().NotContainKey("last_success", "a failed pass must not record last_success");
        locks.Written.Should().ContainKey("last_run_test_runner", "but the run itself is recorded");
        var text = console.Out.ToString()!;
        text.Should().Contain("SUMMARY keepalive").And.Contain("stale_over_6d=1").And.Contain("oldest_age=6.50d");
    }

    [Fact]
    public async Task Run_keeps_other_runners_keys_and_reports_when_each_was_last_seen()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromDays(2), TimeSpan.FromDays(3)));
        var locks = new FakeLockStore();
        locks.Metadata["last_run_ado_refresh_drives"] = (Now - TimeSpan.FromHours(5)).UtcDateTime.ToString("o");
        locks.Metadata["last_run_github_actions"] = (Now - TimeSpan.FromDays(4)).UtcDateTime.ToString("o");
        var (op, console) = Make(o => o.ExpectedRunners = ["ado-refresh-drives", "github-actions", "never-ran"]);

        (await op.RunAsync(store, locks)).Should().Be(0, "a silent fallback is a warning, not a failure");

        locks.Written!["last_run_ado_refresh_drives"].Should().Be((Now - TimeSpan.FromHours(5)).UtcDateTime.ToString("o"));
        locks.Written["last_run_github_actions"].Should().Be((Now - TimeSpan.FromDays(4)).UtcDateTime.ToString("o"));
        locks.Written["last_run_test_runner"].Should().Be(Now.UtcDateTime.ToString("o"));
        locks.Written["last_success"].Should().Be(Now.UtcDateTime.ToString("o"));
        var text = console.Out.ToString()!;
        text.Should().Contain("RUNNERS keepalive").And.Contain("ado_refresh_drives=").And.Contain("5.0h ago");
        text.Should().Contain("WARN keepalive: runner github_actions last ran").And.Contain("more than 3 days ago");
        text.Should().Contain("WARN keepalive: runner never_ran has never run");
        text.Should().NotContain("WARN keepalive: runner ado_refresh_drives");
    }

    [Fact]
    public async Task Quiet_mode_prints_counts_and_never_blob_names_or_urls()
    {
        var store = new FakeGhostStore(
            Ghost("secret-folder/private name.bin", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)),
            Ghost("secret-folder/boom.bin", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        store.FailPut = n => n.Contains("boom")
            ? new RequestFailedException(403, "https://acct.blob.core.windows.net/c/secret-folder/boom.bin?sig=TOPSECRET", "AuthorizationFailure", null)
            : null;
        var locks = new FakeLockStore();
        var (op, console) = Make(o => { o.Quiet = true; o.ExpectedRunners = ["ado-refresh-drives"]; });

        var exit = await op.RunAsync(store, locks);

        exit.Should().Be(1);
        var text = console.Out.ToString()!;
        text.Should().Contain("SUMMARY keepalive").And.Contain("kept_alive=1").And.Contain("failed=1");
        text.Should().Contain("ERRORS keepalive: RequestFailedException[403/AuthorizationFailure]=1");
        text.Should().Contain("duration:").And.Contain("WARN keepalive: runner ado_refresh_drives has never run");
        foreach (var secret in new[] { "secret-folder", "boom", "private name", ".bin", "https://", "blob.core", "sig=", "TOPSECRET" })
        {
            text.Should().NotContain(secret);
        }
    }

    [Fact]
    public async Task Not_due_ghosts_cost_no_per_ghost_calls()
    {
        var store = new FakeGhostStore(
            Ghost("a", TimeSpan.FromDays(2), TimeSpan.FromDays(1)),
            Ghost("b", TimeSpan.FromDays(3), TimeSpan.FromDays(1)));
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.TagReads.Should().Be(0);
        store.Writes.Should().Be(0);
    }

    [Fact]
    public async Task Due_ghost_reads_its_full_tags_once_and_writes_put_block_plus_set_tags()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)), Ghost("b", TimeSpan.FromDays(3), TimeSpan.FromDays(1)));
        var (op, _) = Make();

        await op.RunAsync(store, new FakeLockStore());

        store.TagReads.Should().Be(1);
        store.Puts.Should().HaveCount(1);
        store.TagWrites.Should().HaveCount(1);
        store.TagWrites[0].Tags.Should().ContainKey("ghostd_state", "the replace-all Set Tags keeps the tags the query did not return");
    }

    [Fact]
    public async Task Ghost_gone_or_hydrated_between_query_and_write_is_skipped_without_writes()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        var (op, console) = Make();
        store.OnTagRead = _ => store.Ghosts.Clear();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Writes.Should().Be(0);
        console.Out.ToString()!.Should().Contain("skipped=1");
    }

    [Fact]
    public void Summary_console_drops_every_line_that_is_not_whitelisted()
    {
        var inner = new TestConsole();
        var quiet = new SummaryConsole(inner);

        quiet.Out.Write("[ghost          ] some/blob.bin: Completed\n");
        quiet.Out.Write("SUMMARY ghost: blobs=3 ");
        quiet.Out.Write("ghosted=1\r\n");
        quiet.Error.Write("Unhandled exception: https://x/y?sig=abc\n");
        quiet.Out.Write("Stats: Stats { TotalSize = 5 }\n");

        inner.Out.ToString().Should().Be("SUMMARY ghost: blobs=3 ghosted=1" + Environment.NewLine);
        inner.Error.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task Summary_exit_code_is_zero_just_under_six_days()
    {
        var store = new FakeGhostStore(Ghost("edge", TimeSpan.FromDays(1), TimeSpan.FromDays(5.9)));
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);
    }

    [Fact]
    public void Block_id_has_the_length_of_nexis_ids_and_never_matches_the_prefix()
    {
        var ts = new Timestamp(Now.UtcDateTime);
        var prefix = ts.ToBlockIdPrefix();
        var id = KeepAlive.BlockId(prefix);

        id.Length.Should().Be(ts.ToBlockId(0).Length);
        id.StartsWith(prefix, StringComparison.Ordinal).Should().BeFalse();
        id.Should().Be(KeepAlive.BlockId(prefix), "the id is fixed");
        Convert.FromBase64String(id).Should().NotBeEmpty("it must be valid base64 for the service");
        var act = () => KeepAlive.BlockId("");
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Ghost_under_an_ignored_prefix_is_still_found_and_refreshed()
    {
        // keepalive finds ghosts by tag query, never by listing, so .ghostignore.json does not affect it
        GhostIgnoreRules.Parse("""{"version":1,"ignore":{"prefixes":["jobs/"]}}""").Classify("jobs/state.json", global::Azure.Storage.Blobs.Models.BlobType.Block, null)
            .Should().Be(GhostCandidate.Ignored);
        var store = new FakeGhostStore(Ghost("jobs/state.json", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Puts.Should().ContainSingle().Which.Name.Should().Be("jobs/state.json");
        store.TagWrites.Should().ContainSingle();
    }

    [Fact]
    public async Task Keepalive_is_unaffected_by_a_bad_ghostignore_file()
    {
        // keepalive never reads .ghostignore.json (it has no access to it: tag query only), so even an untrusted file changes nothing
        GhostIgnoreRules.FromContent("not json").Error.Should().NotBeNull();
        var store = new FakeGhostStore(Ghost("jobs/a.bin", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)), Ghost("other/b.bin", TimeSpan.FromHours(-1), TimeSpan.FromDays(5)));
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Puts.Should().HaveCount(2);
        store.TagWrites.Should().HaveCount(2);
    }

    // ---- 2026-11-30 (owner): tag writes are read-modify-write with the full set as the condition; 3-day interval

    [Fact]
    public void The_default_interval_is_three_days_and_the_condition_names_every_tag_read()
    {
        Make().Op.KeepAliveInterval.Should().Be(TimeSpan.FromDays(3));
        Helpers.ExactTagCondition(new Dictionary<string, string> { ["ghostd_state"] = "ghost", ["b"] = "it's" })
            .Should().Be("\"b\" = 'it''s' AND \"ghostd_state\" = 'ghost'");
        Helpers.ExactTagCondition(new Dictionary<string, string>()).Should().BeNull();
    }

    [Fact]
    public async Task A_tag_another_writer_changed_is_kept_and_the_write_is_retried_on_the_fresh_set()
    {
        var store = new FakeGhostStore(Ghost("a", dueIn: TimeSpan.FromHours(-1), lastAgo: TimeSpan.FromDays(4)));
        store.BeforeSetTags = (name, call) => { if (call == 0) store.Current[name] = new Dictionary<string, string>(store.Ghosts[0].Tags) { ["ghostd_size"] = "21" }; };
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.SetTagCalls.Should().Be(2);
        var final = store.Current["a"]!;
        final["ghostd_size"].Should().Be("21");   // not put back to the 20 read first
        final["ghostd_keepalive_time"].Should().Be(Now.UtcDateTime.ToString("o"));
        store.Puts.Should().ContainSingle();
    }

    [Fact]
    public async Task A_ghost_hydrated_during_the_pass_is_not_retried_and_its_tags_are_left_alone()
    {
        var store = new FakeGhostStore(Ghost("a", dueIn: TimeSpan.FromHours(-1), lastAgo: TimeSpan.FromDays(4)));
        store.BeforeSetTags = (name, call) => store.Current[name] = new Dictionary<string, string> { ["ghostd_state"] = "active" };
        var (op, console) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.SetTagCalls.Should().Be(1);
        store.Current["a"]!.Should().ContainKey("ghostd_state").WhoseValue.Should().Be("active");
        console.Out.ToString().Should().Contain("kept_alive=1").And.Contain("tags_not_updated=1").And.Contain("failed=0");
    }

    [Fact]
    public async Task A_ghost_whose_tags_keep_changing_gets_at_most_two_retries()
    {
        var store = new FakeGhostStore(Ghost("a", dueIn: TimeSpan.FromHours(-1), lastAgo: TimeSpan.FromDays(4)));
        store.BeforeSetTags = (name, call) => store.Current[name] = new Dictionary<string, string>(store.Ghosts[0].Tags) { ["ghostd_size"] = (100 + call).ToString() };
        var (op, console) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.SetTagCalls.Should().Be(1 + KeepAliveOperation.TagRetries);
        store.TagWrites.Should().BeEmpty();
        console.Out.ToString().Should().Contain("kept_alive=1").And.Contain("tags_not_updated=1").And.Contain("failed=0");
    }

    [Fact]
    public async Task A_tag_write_that_errors_after_the_block_is_put_does_not_fail_the_pass()
    {
        var store = new FakeGhostStore(Ghost("a", dueIn: TimeSpan.FromHours(-1), lastAgo: TimeSpan.FromDays(4)));
        store.SetTagsThrows = _ => new RequestFailedException(500, "server busy", "ServerBusy", null);
        var (op, console) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Puts.Should().ContainSingle();
        console.Out.ToString().Should().Contain("kept_alive=1").And.Contain("tags_not_updated=1").And.Contain("failed=0").And.Contain("stale_over_6d=0");
    }

    [Fact]
    public async Task One_server_time_from_the_start_of_the_scan_decides_due_and_is_written_on_every_blob()
    {
        var server = Now + TimeSpan.FromHours(2);   // the machine clock (Now) is 2 h behind the storage server
        var store = new FakeGhostStore(
            Ghost("a", null, TimeSpan.FromDays(3) - TimeSpan.FromHours(1)),   // 2 d 23 h by the machine clock, 3 d 1 h by the server's: due
            Ghost("b", null, TimeSpan.FromDays(4)));
        store.ServerNow = server;
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.TagWrites.Select(w => w.Name).Should().BeEquivalentTo("a", "b");
        store.TagWrites.Select(w => w.Tags["ghostd_keepalive_time"]).Distinct().Should().Equal(server.UtcDateTime.ToString("o"));
    }

    [Fact]
    public async Task An_old_due_tag_is_dropped_by_the_next_write()
    {
        var store = new FakeGhostStore(Ghost("a", TimeSpan.FromDays(9), TimeSpan.FromDays(4)));   // due tag says "not before 9 days"; the time says due
        var (op, _) = Make();

        (await op.RunAsync(store, new FakeLockStore())).Should().Be(0);

        store.Current["a"]!.Should().NotContainKey("ghostd_keepalive_due");
    }
}
