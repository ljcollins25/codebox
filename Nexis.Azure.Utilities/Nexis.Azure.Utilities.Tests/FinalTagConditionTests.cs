using FluentAssertions;
using System.Text.RegularExpressions;

namespace Nexis.Azure.Utilities.Tests;

/// <summary>The final SetTags of a ghost pass (2026-12-05): it was refused (412) for every blob that carried a ghostd_ tag, every pass, because the
/// condition was built from the tags read at the listing while the clearing commit had already replaced them.</summary>
public class FinalTagConditionTests
{
    /// <summary>Azure's x-ms-if-tags for the shape the code sends: "key" = 'value' joined by AND, `''` and `""` as escapes.</summary>
    private static bool Holds(string condition, IReadOnlyDictionary<string, string> tags) =>
        condition.Split(" AND ").All(part =>
        {
            var m = Regex.Match(part, "^\"?(?<k>(?:[^\"]|\"\")*?)\"? = (?:'(?<v>(?:[^']|'')*)'|(?<n>null))$");
            m.Success.Should().BeTrue(part);
            var key = m.Groups["k"].Value.Replace("\"\"", "\"");
            var has = tags.TryGetValue(key, out var v);
            return m.Groups["n"].Success ? !has : has && v == m.Groups["v"].Value.Replace("''", "'");
        });

    // A blob the listing showed with ghostd_ tags (an old ghost being refreshed, or a transitioning leftover) plus a tag of another writer
    private static readonly Dictionary<string, string> Read = new()
    {
        ["ghostd_state"] = "ghost", ["ghostd_size"] = "10", ["ghostd_block_prefix"] = "gd+1+", ["ghostd_last_access"] = "20261101+000000",
        ["ghostd_keepalive_time"] = "t0", ["owner"] = "index node's"
    };

    // What the clearing commit wrote: every ghostd_ tag replaced, the other writer's tag kept
    private static readonly Dictionary<string, string> Committed = new()
    {
        ["ghostd_state"] = "transitioning", ["ghostd_size"] = "12", ["ghostd_block_prefix"] = "gd+2+", ["ghostd_snapshot"] = "snap", ["owner"] = "index node's"
    };

    [Fact]
    public void The_condition_on_the_listed_tags_is_refused_after_the_commit_the_regression()
    {
        Holds(Helpers.ExactTagCondition(Read)!, Read).Should().BeTrue();
        Holds(Helpers.ExactTagCondition(Read)!, Committed).Should().BeFalse();
    }

    [Fact]
    public void The_final_condition_holds_for_the_tags_the_commit_wrote()
    {
        Holds(DehydrateOperation.FinalTagCondition(Committed), Committed).Should().BeTrue();
    }

    [Fact]
    public void The_final_condition_still_refuses_a_tag_another_writer_changed_after_the_commit()
    {
        var changed = new Dictionary<string, string>(Committed) { ["owner"] = "someone else" };
        Holds(DehydrateOperation.FinalTagCondition(Committed), changed).Should().BeFalse();
    }

    [Fact]
    public void A_blob_with_no_tags_gets_a_condition_that_still_holds_when_it_has_no_last_access()
    {
        var cond = DehydrateOperation.FinalTagCondition(new Dictionary<string, string>());
        Holds(cond, new Dictionary<string, string>()).Should().BeTrue();
        Holds(cond, new Dictionary<string, string> { ["ghostd_last_access"] = "x" }).Should().BeFalse();
    }

    private static (string, long)[] Blocks(string prefix, params long[] sizes) => sizes.Select((s, i) => (prefix + i, s)).ToArray();

    [Fact]
    public void A_refused_blob_with_all_its_blocks_staged_is_finished_without_staging_again()
    {
        var tags = new Dictionary<string, string> { ["ghostd_block_prefix"] = "gd+2+", ["ghostd_size"] = "30" };
        DehydrateOperation.StagingComplete(tags, Blocks("gd+2+", 10, 20)).Should().BeTrue();
    }

    [Fact]
    public void Partial_foreign_or_missing_blocks_are_not_a_finished_staging()
    {
        var tags = new Dictionary<string, string> { ["ghostd_block_prefix"] = "gd+2+", ["ghostd_size"] = "30" };
        DehydrateOperation.StagingComplete(tags, Blocks("gd+2+", 10)).Should().BeFalse();
        DehydrateOperation.StagingComplete(tags, Blocks("gd+1+", 10, 20)).Should().BeFalse();
        DehydrateOperation.StagingComplete(tags, []).Should().BeFalse();
        DehydrateOperation.StagingComplete(new Dictionary<string, string> { ["ghostd_block_prefix"] = "gd+2+", ["ghostd_size"] = "0" }, []).Should().BeFalse();
        DehydrateOperation.StagingComplete(new Dictionary<string, string>(), Blocks("gd+2+", 30)).Should().BeFalse();
    }
}
