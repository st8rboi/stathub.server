using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.Services;
using Stathub.Modules.Matches.Domain.ValueObjects;
using Stathub.Shared.Exceptions;
using Xunit;

namespace Stathub.Modules.Matches.Domain.Tests;

public sealed class BonusBallTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly Match match = Create(true);
    private readonly List<MatchEvent> events = [];

    private static Match Create(bool enabled) => Match.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Start, MatchFormat.Create(2, 45, false, false, enabled));

    private MatchEvent Add(MatchEventType type, double seconds, Guid? team = null, Guid? target = null,
        GoalKind? kind = null)
    {
        var item = MatchEvent.Create(Guid.NewGuid(), match.Id, type, team, null, null, target, null,
            Start.AddSeconds(seconds), events.Count + 1, goalKind: kind);
        events.Add(item);
        return item;
    }

    [Fact]
    public void OpponentKeepsBonus_OwnerEndsIt_RegardlessOfDeliveryOrder()
    {
        Add(MatchEventType.Goal, 0, match.HomeTeamId);
        Add(MatchEventType.BonusBallStarted, 5, match.HomeTeamId);
        Add(MatchEventType.Goal, 10, match.AwayTeamId);
        Add(MatchEventType.Goal, 12, match.AwayTeamId, kind: GoalKind.Penalty);
        Add(MatchEventType.Goal, 13, match.HomeTeamId);
        Add(MatchEventType.Goal, 14, match.HomeTeamId);
        events.Reverse();
        match.RebuildScoreProjection(events);
        Assert.Equal(4, match.HomeScore);
        Assert.Equal(4, match.AwayScore);
        Assert.Null(BonusBall.Compute(events).TeamId);
    }

    [Fact]
    public void PauseFreezesTimer_ExactlyThreeMinutesIsOutsideBonus()
    {
        Add(MatchEventType.BonusBallStarted, 0, match.AwayTeamId);
        Add(MatchEventType.MatchPaused, 60);
        Add(MatchEventType.Goal, 200, match.HomeTeamId);
        Add(MatchEventType.MatchResumed, 300);
        Add(MatchEventType.Goal, 419.999, match.HomeTeamId);
        Add(MatchEventType.Goal, 420, match.AwayTeamId);
        match.RebuildScoreProjection(events);
        Assert.Equal(4, match.HomeScore);
        Assert.Equal(1, match.AwayScore);
        Assert.False(BonusBall.Compute(events).IsActiveAt(Start.AddSeconds(420)));
    }

    [Theory]
    [InlineData(MatchEventType.PeriodEnded)]
    [InlineData(MatchEventType.PeriodStarted)]
    [InlineData(MatchEventType.MatchFinished)]
    public void WhistleClearsBonus(MatchEventType type)
    {
        Add(MatchEventType.BonusBallStarted, 0, match.HomeTeamId);
        Add(type, 10);
        Add(MatchEventType.Goal, 15, match.AwayTeamId);
        match.RebuildScoreProjection(events);
        Assert.Equal(1, match.AwayScore);
        Assert.Null(BonusBall.Compute(events).TeamId);
    }

    [Fact]
    public void OwnersOwnGoalAndMissedPenaltyKeepOriginalTimer()
    {
        Add(MatchEventType.BonusBallStarted, 0, match.HomeTeamId);
        Add(MatchEventType.PenaltyMissed, 5, match.HomeTeamId);
        Add(MatchEventType.OwnGoal, 10, match.HomeTeamId);
        match.RebuildScoreProjection(events);
        Assert.Equal(0, match.HomeScore);
        Assert.Equal(2, match.AwayScore);
        var bonus = BonusBall.Compute(events);
        Assert.Equal(match.HomeTeamId, bonus.TeamId);
        Assert.Equal(Start.AddMinutes(3), bonus.ExpiresAtUtc);

        Add(MatchEventType.Goal, 30, match.HomeTeamId, kind: GoalKind.Penalty);
        match.RebuildScoreProjection(events);
        Assert.Equal(2, match.HomeScore);
        Assert.Null(BonusBall.Compute(events).TeamId);
    }

    [Fact]
    public void OpponentsOwnGoalCountsTwiceAndEndsBonus()
    {
        Add(MatchEventType.BonusBallStarted, 0, match.AwayTeamId);
        Add(MatchEventType.OwnGoal, 10, match.HomeTeamId);
        match.RebuildScoreProjection(events);
        Assert.Equal(0, match.HomeScore);
        Assert.Equal(2, match.AwayScore);
        Assert.Null(BonusBall.Compute(events).TeamId);

        Add(MatchEventType.Goal, 20, match.HomeTeamId);
        match.RebuildScoreProjection(events);
        Assert.Equal(1, match.HomeScore);
        Assert.Equal(2, match.AwayScore);
    }

    [Fact]
    public void VoidReplaysSubsequentGoals_WithoutRestartingTimer()
    {
        var activation = Add(MatchEventType.BonusBallStarted, 0, match.HomeTeamId);
        var goal = Add(MatchEventType.Goal, 40, match.HomeTeamId);
        Add(MatchEventType.Goal, 60, match.AwayTeamId);
        Add(MatchEventType.EventVoided, 70, target: goal.Id);
        match.RebuildScoreProjection(events);
        Assert.Equal(0, match.HomeScore);
        Assert.Equal(2, match.AwayScore);
        Assert.Equal(Start.AddMinutes(3), BonusBall.Compute(events).ExpiresAtUtc);
        Add(MatchEventType.EventVoided, 75, target: activation.Id);
        match.RebuildScoreProjection(events);
        Assert.Equal(1, match.AwayScore);
        Assert.Null(BonusBall.Compute(events).TeamId);
    }

    [Fact]
    public void ActivationRequiresTeamAndLivePlayWithRuleEnabled()
    {
        Assert.Throws<DomainException>(() => Add(MatchEventType.BonusBallStarted, 0));
        var activation = Add(MatchEventType.BonusBallStarted, 1, match.HomeTeamId);
        match.Start(Start);
        match.EnsureCanAccept(activation);
        match.Stop(Start.AddSeconds(1));
        Assert.Throws<DomainException>(() => match.EnsureCanAccept(activation));

        var disabled = Create(false);
        disabled.Start(Start);
        var item = MatchEvent.Create(Guid.NewGuid(), disabled.Id, MatchEventType.BonusBallStarted,
            disabled.HomeTeamId, null, null, null, null, Start, 1);
        Assert.Throws<DomainException>(() => disabled.EnsureCanAccept(item));
    }
}
