using Azure.Storage.Blobs.Models;
using FluentAssertions;

namespace Nexis.Azure.Utilities.Tests;

public class GhostIgnoreTests
{
    private static GhostIgnoreRules Jobs => GhostIgnoreRules.Parse("""{"version":1,"ignore":{"prefixes":["jobs/"]}}""");

    [Fact]
    public void Parses_version_1_prefixes() => Jobs.Prefixes.Should().Equal("jobs/");

    [Fact]
    public void Unknown_fields_are_ignored()
    {
        var r = GhostIgnoreRules.Parse("""{"version":1,"future":{"x":1},"ignore":{"prefixes":["a/"],"patterns":["*.tmp"]}}""");
        r.Prefixes.Should().Equal("a/");
    }

    [Fact]
    public void Missing_ignore_section_means_nothing_ignored() => GhostIgnoreRules.Parse("""{"version":1}""").Prefixes.Should().BeEmpty();

    [Theory]
    [InlineData("""{"version":2,"ignore":{"prefixes":["jobs/"]}}""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"ignore":{"prefixes":["jobs/"]}}""")]
    [InlineData("""{"version":"1"}""")]
    [InlineData("""{"version":1,"ignore":{"prefixes":"jobs/"}}""")]
    [InlineData("""{"version":1,"ignore":{"prefixes":[1]}}""")]
    public void Untrusted_files_throw(string json)
    {
        var act = () => GhostIgnoreRules.Parse(json);
        act.Should().Throw<GhostIgnoreException>();
    }

    [Fact]
    public void Newer_version_message_is_one_line_without_content()
    {
        var act = () => GhostIgnoreRules.Parse("""{"version":7}""");
        act.Should().Throw<GhostIgnoreException>().Which.Message.Should().NotContain("\n").And.Contain("7");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":9}""")]
    public void Untrusted_file_ghosts_nothing_not_even_a_dirty_ghost(string content)
    {
        var rules = GhostIgnoreRules.FromContent(content);
        rules.Error.Should().NotBeNull().And.NotContain("\n");
        var c = rules.Classify("any/file", BlobType.Block, null);
        c.Should().Be(GhostCandidate.Ignored);
        rules.LeaveAlone(c, isGhostOrTransitioning: false).Should().BeTrue();
        rules.LeaveAlone(c, isGhostOrTransitioning: true).Should().BeTrue("a dirty ghost's re-ghost is ghosting too");
        Jobs.LeaveAlone(Jobs.Classify("jobs/a", BlobType.Block, null), isGhostOrTransitioning: true).Should().BeFalse("trusted file: existing ghosts keep today's handling");
        Jobs.LeaveAlone(Jobs.Classify("jobs/a", BlobType.Block, null), isGhostOrTransitioning: false).Should().BeTrue();
        rules.Classify(".ghostignore.json", BlobType.Block, null).Should().Be(GhostCandidate.IgnoreFile);
        rules.Classify("a", BlobType.Append, null).Should().Be(GhostCandidate.NotBlock);
    }

    [Fact]
    public void Missing_and_good_content_have_no_error()
    {
        GhostIgnoreRules.FromContent(null).Error.Should().BeNull();
        GhostIgnoreRules.FromContent("""{"version":1}""").Error.Should().BeNull();
    }

    [Fact]
    public void Missing_file_is_None() => GhostIgnoreRules.None.Classify("jobs/a", BlobType.Block, null).Should().Be(GhostCandidate.Consider);

    [Theory]
    [InlineData("jobs/log", null, GhostCandidate.Ignored)]
    [InlineData("jobs/", null, GhostCandidate.Ignored)]
    [InlineData("jobsx/log", null, GhostCandidate.Consider)]
    [InlineData("Jobs/log", null, GhostCandidate.Consider)]
    [InlineData("a/jobs/log", null, GhostCandidate.Consider)]
    [InlineData("index/jobs/log", "index/", GhostCandidate.Ignored)]
    [InlineData("index/other/log", "index/", GhostCandidate.Consider)]
    [InlineData("jobs/log", "index/", GhostCandidate.Consider)]
    public void Prefix_is_relative_to_scan_root(string name, string? scan, GhostCandidate expected)
        => Jobs.Classify(name, BlobType.Block, scan).Should().Be(expected);

    [Fact]
    public void Ignore_file_itself_is_never_a_candidate()
    {
        Jobs.Classify(".ghostignore.json", BlobType.Block, null).Should().Be(GhostCandidate.IgnoreFile);
        Jobs.Classify("index/.ghostignore.json", BlobType.Block, "index/").Should().Be(GhostCandidate.IgnoreFile);
        Jobs.Classify("index/sub/.ghostignore.json", BlobType.Block, "index/").Should().Be(GhostCandidate.Consider);
        GhostIgnoreRules.FileBlobName("index/").Should().Be("index/.ghostignore.json");
        GhostIgnoreRules.FileBlobName(null).Should().Be(".ghostignore.json");
    }

    [Fact]
    public void Non_block_blobs_are_skipped_regardless_of_ignore_file()
    {
        GhostIgnoreRules.None.Classify("a", BlobType.Append, null).Should().Be(GhostCandidate.NotBlock);
        GhostIgnoreRules.None.Classify("a", BlobType.Page, null).Should().Be(GhostCandidate.NotBlock);
        Jobs.Classify("jobs/log", BlobType.Append, null).Should().Be(GhostCandidate.NotBlock);
        GhostIgnoreRules.None.Classify("a", BlobType.Block, null).Should().Be(GhostCandidate.Consider);
    }

    private static Dictionary<string, string> Transitioning(string snap) => new() { ["ghostd_state"] = "transitioning", ["ghostd_snapshot"] = snap };

    [Fact]
    public void Untrusted_file_still_retains_a_transitioning_blobs_snapshot()
    {
        var rules = GhostIgnoreRules.FromContent("not json");
        var tags = Transitioning("snap1");
        rules.LeaveAlone(rules.Classify("a/b", BlobType.Block, null), isGhostOrTransitioning: true).Should().BeTrue();
        GhostIgnoreRules.SnapshotToRetain(tags).Should().Be("snap1");
    }

    [Fact]
    public void Trusted_ignored_prefix_transitioning_blob_is_retained_and_handled_as_today()
    {
        var c = Jobs.Classify("jobs/x", BlobType.Block, null);
        c.Should().Be(GhostCandidate.Ignored);
        Jobs.LeaveAlone(c, isGhostOrTransitioning: true).Should().BeFalse("it finishes ghosting through the normal path");
        GhostIgnoreRules.SnapshotToRetain(Transitioning("snap2")).Should().Be("snap2");
    }

    [Fact]
    public void Non_block_blob_with_a_snapshot_tag_is_retained()
    {
        Jobs.Classify("jobs/x", BlobType.Append, null).Should().Be(GhostCandidate.NotBlock);
        GhostIgnoreRules.SnapshotToRetain(new Dictionary<string, string> { ["ghostd_snapshot"] = "snap3" }).Should().Be("snap3");
        GhostIgnoreRules.SnapshotToRetain(new Dictionary<string, string>()).Should().BeNull();
    }
}
