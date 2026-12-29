using FluentAssertions;

namespace Nexis.Azure.Utilities.Tests;

public class ServerClockTests
{
    private static readonly DateTimeOffset Server = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Now_is_the_server_time_plus_the_stopwatch()
    {
        var elapsed = TimeSpan.Zero;
        var clock = new ServerClock(Server, () => elapsed);
        clock.Now.Should().Be(Server);
        elapsed = TimeSpan.FromMinutes(7);
        clock.Now.Should().Be(Server.AddMinutes(7));
    }

    [Fact]
    public void The_stopwatch_runs_by_itself_and_the_machine_clock_does_not_matter()
    {
        var clock = new ServerClock(Server);
        var first = clock.Now;
        Thread.Sleep(30);
        (clock.Now - first).Should().BeGreaterThan(TimeSpan.FromMilliseconds(20));
        clock.Now.Should().BeCloseTo(Server, TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData("20m", 20)]
    [InlineData("1h", 60)]
    [InlineData("2d", 2880)]
    public void How_long_ago_is_counted_from_the_given_clock(string text, int minutes)
        => PastTime.Parse(text).At(Server).Should().Be(Server.AddMinutes(-minutes));

    [Fact]
    public void A_date_stays_that_date()
        => PastTime.Parse("2029-12-31T00:00:00Z").At(Server).Should().Be(new DateTimeOffset(2029, 12, 31, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Nonsense_is_refused() => FluentActions.Invoking(() => PastTime.Parse("soon")).Should().Throw<FormatException>();
}
