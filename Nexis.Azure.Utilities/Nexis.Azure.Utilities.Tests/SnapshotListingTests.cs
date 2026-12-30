using System.CommandLine.IO;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using FluentAssertions;

namespace Nexis.Azure.Utilities.Tests;

/// <summary>Whole ghosting passes on the emulator: which snapshots are found in the listing and deleted.</summary>
public class SnapshotListingTests : IClassFixture<Emulator>
{
    private readonly Emulator emulator;
    private readonly BlobContainerClient container;
    private readonly Uri uri;

    public SnapshotListingTests(Emulator emulator)
    {
        this.emulator = emulator;
        if (!File.Exists(Environment.GetEnvironmentVariable("AZURITE_MAIN"))) { container = null!; uri = null!; return; }
        emulator.SetClockAhead(TimeSpan.Zero);
        (container, uri) = emulator.NewContainer();
    }

    private static readonly byte[] Content = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();

    /// <summary>Below the smallest size: never ghosted.</summary>
    private static readonly byte[] Small = Content[..50];

    private BlockBlobClient Block(string name) => container.GetBlockBlobClient(name);

    private async Task Upload(string name, byte[]? content = null) => await Block(name).UploadAsync(new MemoryStream(content ?? Content));

    private async Task<string> Snapshot(string name) => (await Block(name).CreateSnapshotAsync()).Value.Snapshot;

    private async Task<List<string>> Snapshots()
    {
        var found = new List<string>();
        await foreach (var b in container.GetBlobsAsync(BlobTraits.None, BlobStates.Snapshots)) if (b.Snapshot != null) found.Add(b.Name);
        return found;
    }

    private async Task<IDictionary<string, string>> Tags(string name) => (await Block(name).GetTagsAsync()).Value.Tags;

    /// <summary>One pass. The expiry decides whether files are old enough to be ghosted, and leftover snapshots old enough to go.</summary>
    private async Task<(int Exit, string Output)> Pass(string expiry = "1h", bool dryRun = false)
    {
        var console = new TestConsole();
        var exit = await new DehydrateOperation(console, CancellationToken.None)
        {
            Uri = uri, Expiry = PastTime.Parse(expiry), Runner = "test", MinDehydrationSize = 100, DryRun = dryRun,
        }.RunAsync();
        return (exit, console.Out.ToString()!);
    }

    private void HoursLater(double hours) => emulator.SetClockAhead(TimeSpan.FromHours(hours));

    /// <summary>What a pass leaves that stopped after clearing the file, before any block was copied.</summary>
    private async Task<string> LeaveHalfDone(string name)
    {
        await Upload(name);
        var snapshot = await Snapshot(name);
        await Block(name).CommitBlockListAsync([], new CommitBlockListOptions
        {
            Tags = new Dictionary<string, string>
            {
                ["ghostd_state"] = "transitioning", ["ghostd_size"] = Content.Length.ToString(), ["ghostd_block_prefix"] = "gd+20260101+000000+", ["ghostd_snapshot"] = snapshot,
            },
        });
        return snapshot;
    }

    [EmulatorFact]
    public async Task A_leftover_goes_in_a_pass_with_nothing_to_ghost_but_only_when_old_enough()
    {
        await Upload("a", Small); await Snapshot("a");

        var young = await Pass();
        young.Exit.Should().Be(0);
        young.Output.Should().Contain("ghosted=0");
        (await Snapshots()).Should().Equal("a");

        HoursLater(1.5);
        (await Pass(dryRun: true)).Exit.Should().Be(0);
        (await Snapshots()).Should().Equal("a");

        (await Pass("2h")).Output.Should().Contain("too new");
        var old = await Pass();
        old.Output.Should().Contain("ghosted=0").And.Contain("blobs=1 ");
        (await Snapshots()).Should().BeEmpty();
        (await Block("a").DownloadContentAsync()).Value.Content.ToArray().Should().Equal(Small);
    }

    [EmulatorFact]
    public async Task Ghosting_a_file_leaves_no_snapshot_and_its_data_comes_back()
    {
        await Upload("a");
        HoursLater(1.5);
        (await Pass("1h")).Output.Should().Contain("ghosted=1");
        (await Snapshots()).Should().BeEmpty();
        (await Tags("a"))["ghostd_state"].Should().Be("ghost");
        (await DehydrateOperation.HydrateIfGhostAsync(Block("a"), CancellationToken.None)).Should().BeTrue();
        (await Block("a").DownloadContentAsync()).Value.Content.ToArray().Should().Equal(Content);
    }

    [EmulatorFact]
    public async Task A_half_done_file_is_finished_from_its_snapshot_which_goes_in_the_next_pass()
    {
        await LeaveHalfDone("a");
        HoursLater(3);
        var first = await Pass("1h");
        first.Exit.Should().Be(0);
        first.Output.Should().Contain("ghosted=1").And.Contain("all snapshots of this blob are retained");
        (await Snapshots()).Should().Equal("a");
        (await Tags("a")).Should().Contain("ghostd_state", "ghost").And.NotContainKey("ghostd_snapshot");

        (await Pass("1h")).Exit.Should().Be(0);
        (await Snapshots()).Should().BeEmpty();
        (await DehydrateOperation.HydrateIfGhostAsync(Block("a"), CancellationToken.None)).Should().BeTrue();
        (await Block("a").DownloadContentAsync()).Value.Content.ToArray().Should().Equal(Content);
    }

    [EmulatorFact]
    public async Task A_half_done_file_that_cannot_be_finished_yet_keeps_its_snapshot()
    {
        var snapshot = await LeaveHalfDone("a");
        // Read lately: the pass leaves it for later
        var tags = await Tags("a");
        tags["ghostd_last_access"] = DateTime.UtcNow.AddHours(3).ToString("o");
        await Block("a").SetTagsAsync(tags);
        HoursLater(3);
        (await Pass("1h")).Output.Should().Contain("ghosted=0");
        (await Block("a").WithSnapshot(snapshot).DownloadContentAsync()).Value.Content.ToArray().Should().Equal(Content);
    }

    [EmulatorFact]
    public async Task A_cleared_file_that_lost_its_tags_keeps_the_snapshot_with_its_data()
    {
        var snapshot = await LeaveHalfDone("a");
        await Block("a").SetTagsAsync(new Dictionary<string, string> { ["other"] = "1" });
        HoursLater(3);
        await Pass("1h");
        (await Block("a").WithSnapshot(snapshot).DownloadContentAsync()).Value.Content.ToArray().Should().Equal(Content);
    }

    [EmulatorFact]
    public async Task A_file_that_failed_in_this_pass_keeps_its_snapshots_the_others_do_not()
    {
        await Upload("good", Small); await Snapshot("good");
        await Upload("bad"); await Snapshot("bad");
        // A ghost marked dirty whose blocks are gone: waking it fails
        await Block("bad").CommitBlockListAsync([], new CommitBlockListOptions
        {
            Tags = new Dictionary<string, string> { ["ghostd_state"] = "ghost", ["ghostd_size"] = "5000", ["ghostd_block_prefix"] = "gd+x+" },
            Metadata = new Dictionary<string, string> { ["ghostd_dirty_time"] = DateTime.UtcNow.ToString("o") },
        });
        HoursLater(3);
        var pass = await Pass();
        pass.Exit.Should().Be(1);
        pass.Output.Should().Contain("failed=1").And.Contain("all snapshots of this blob are retained");
        (await Snapshots()).Should().Equal("bad");
    }

    [EmulatorFact]
    public async Task Ignored_files_and_other_kinds_of_blob_keep_their_snapshots()
    {
        await Upload(GhostIgnoreRules.FileName, """{ "version": 1, "ignore": { "prefixes": ["awake/"] } }"""u8.ToArray());
        await Upload("awake/a"); await Snapshot("awake/a");
        await Upload("b"); await Snapshot("b");
        var page = container.GetPageBlobClient("page");
        await page.CreateAsync(512); await page.CreateSnapshotAsync();
        HoursLater(3);
        (await Pass()).Exit.Should().Be(0);
        (await Snapshots()).Should().BeEquivalentTo("awake/a", "page");
    }

    [EmulatorFact]
    public async Task With_an_ignore_file_that_cannot_be_read_nothing_is_deleted_from_files_with_data()
    {
        await Upload(GhostIgnoreRules.FileName, "nonsense"u8.ToArray());
        await Upload("a"); await Snapshot("a");
        HoursLater(3);
        (await Pass("1h")).Exit.Should().Be(1);
        (await Snapshots()).Should().Equal("a");
    }

    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData(null, "2030-01-01T10:00:00Z", true, false)]
    [InlineData(null, "2030-01-01T10:00:00Z", null, true)]
    [InlineData("2030-01-01T10:00:00Z", null, null, true)]
    public void A_file_is_told_from_its_snapshots_and_old_versions(string? snapshot, string? version, bool? latest, bool old)
        => DehydrateOperation.IsSnapshotOrOldVersion(BlobsModelFactory.BlobItem(name: "a", snapshot: snapshot, versionId: version, isLatestVersion: latest)).Should().Be(old);

    [EmulatorFact]
    public async Task A_pass_lists_the_container_once()
    {
        for (var i = 0; i < 3; i++) { await Upload("f" + i); await Snapshot("f" + i); }
        HoursLater(3);
        int Listings() { using var log = new StreamReader(new FileStream(emulator.DebugLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); return log.ReadToEnd().Split('\n').Count(l => l.Contains("BlobStorageContextMiddleware: RequestMethod=GET") && l.Contains(container.Name) && l.Contains("comp=list&")); }
        var before = Listings();
        (await Pass("1h")).Output.Should().Contain("ghosted=3");
        (Listings() - before).Should().Be(1);
        (await Snapshots()).Should().BeEmpty();
    }
}
