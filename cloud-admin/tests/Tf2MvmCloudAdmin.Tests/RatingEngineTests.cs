using Tf2MvmCloudAdmin;
using Xunit;

namespace Tf2MvmCloudAdmin.Tests;

public sealed class RatingEngineTests
{
    [Theory]
    [InlineData(Role.Owner | Role.Admin, 3)]
    [InlineData(Role.Admin | Role.Evaluator, 2)]
    [InlineData(Role.Creator | Role.Owner | Role.Admin | Role.Evaluator, 3)]
    public void MultipleRolesContributeTheirHighestWeight(Role roles, double weight) =>
        Assert.Equal(weight, new Weights().Maximum(roles));

    [Theory]
    [InlineData(8, Tier.Red)]
    [InlineData(7.5, Tier.Orange)]
    [InlineData(5, Tier.Orange)]
    [InlineData(4.5, Tier.Yellow)]
    [InlineData(2, Tier.Yellow)]
    [InlineData(1.5, Tier.Green)]
    public void PositiveWeightOffsetsNegativeWeightAtEveryBoundary(double netNegative, Tier expected)
    {
        var weights = new Weights(EvaluatorWeight: netNegative + 1, AdminWeight: 1);
        var rated = RatingEngine.Calculate(
            [new(1, Role.Evaluator, Direction.Negative, "负面", 100), new(2, Role.Admin, Direction.Positive, "正面", 200)], weights)!;
        Assert.Equal(expected, rated.Tier);
        Assert.Equal(-netNegative, rated.NetScore);
        Assert.Equal(expected == Tier.Green ? "正面" : "负面", rated.Reason);
    }

    [Fact]
    public void ReliableRequiresTwoAdminsOneSeniorAndThreeDistinctPeople()
    {
        var weights = new Weights(OwnerWeight: 5, AdminWeight: 7);
        Assert.Equal(Tier.Green, Grade(Role.Owner, Role.Owner, Role.Owner));
        Assert.Equal(Tier.Green, Grade(Role.Owner | Role.Admin, Role.Admin));
        Assert.Equal(Tier.Green, Grade(Role.Owner | Role.Admin, Role.Admin, Role.Evaluator));
        Assert.Equal(Tier.Green, Grade(Role.Creator, Role.Owner, Role.Admin));
        Assert.Equal(Tier.Reliable, Grade(Role.Owner | Role.Admin, Role.Admin, Role.Admin));
        Assert.Equal(Tier.Reliable, Grade(Role.Creator, Role.Admin, Role.Admin));

        Tier Grade(params Role[] roles) => RatingEngine.Calculate(roles.Select((role, index) =>
            new ActiveVote(index + 1, role, Direction.Positive, "", 100)), weights)!.Tier;
    }

    [Fact]
    public void ReasonsFollowSideWeightRecencyAndDeduplication()
    {
        ActiveVote[] votes =
        [
            new(1, Role.Creator, Direction.Negative, "最高权重", 10),
            new(2, Role.Admin, Direction.Negative, "旧记录", 20),
            new(3, Role.Admin, Direction.Negative, "较新记录", 40),
            new(4, Role.Owner, Direction.Negative, "最高权重", 30),
            new(5, Role.Creator, Direction.Positive, "正面原因", 50),
            new(6, Role.Owner, Direction.Negative, " ", 60)
        ];
        Assert.Equal("最高权重；较新记录", RatingEngine.Calculate(votes, new Weights())!.Reason);
        Assert.Equal("置顶说明", RatingEngine.Calculate(votes, new Weights(), "置顶说明")!.Reason);
        Assert.Equal(180, RatingEngine.Calculate(votes, new Weights(), new string('长', 220))!.Reason.Length);
        Assert.Null(RatingEngine.Calculate([], new Weights(), "空快照"));
    }

    [Fact]
    public void MatchFlagUsesUtcFourHourBucketsAndFallsBackToVoteDate()
    {
        const long hour = 3_600_000;
        var first = new ActiveVote(1, Role.Creator, Direction.Negative, "", hour,
            new MatchContext("MVM_BIGROCK", "EU SERVER", 2 * hour));
        var second = new ActiveVote(2, Role.Owner, Direction.Negative, "", 2 * hour,
            new MatchContext("mvm_bigrock", "eu server", 3 * hour));
        Assert.True(RatingEngine.Calculate([first, second], new Weights())!.ConcentratedSingleMatch);
        var separate = second with { Match = new MatchContext("mvm_bigrock", "eu server", 4 * hour) };
        Assert.Equal(2, RatingEngine.Calculate([first, separate], new Weights())!.DistinctNegativeMatches);
        Assert.False(RatingEngine.Calculate([first, separate], new Weights())!.ConcentratedSingleMatch);
        Assert.True(RatingEngine.Calculate([first with { Match = null }, second with { Match = null }],
            new Weights())!.ConcentratedSingleMatch);
    }

    [Fact]
    public void VotesWithoutSightingsSplitAtUtcMidnight()
    {
        var midnight = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var first = new ActiveVote(1, Role.Creator, Direction.Negative, "", midnight - 2);
        var second = new ActiveVote(2, Role.Owner, Direction.Negative, "", midnight - 1);
        Assert.True(RatingEngine.Calculate([first, second], new Weights())!.ConcentratedSingleMatch);
        var differentDay = RatingEngine.Calculate([first, second with { UpdatedAt = midnight }], new Weights())!;
        Assert.Equal(2, differentDay.DistinctNegativeMatches);
        Assert.False(differentDay.ConcentratedSingleMatch);
    }
}
