using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.ValueObjects;
using Stathub.Shared.Exceptions;
using Xunit;

namespace Stathub.Modules.Matches.Domain.Tests;

/// <summary>
/// Доменные правила протокола: счёт — проекция лога событий, отмена не удаляет событие,
/// а отменённые события не учитываются в счёте.
/// </summary>
public sealed class MatchEventsTests
{
    private static readonly Guid HomeTeamId = Guid.NewGuid();
    private static readonly Guid AwayTeamId = Guid.NewGuid();

    [Fact]
    public void RebuildScoreProjection_CountsGoalsForBothTeams()
    {
        var match = CreateMatch();

        match.RebuildScoreProjection(new[]
        {
            Goal(match, HomeTeamId, 1),
            Goal(match, HomeTeamId, 2),
            Goal(match, AwayTeamId, 3)
        });

        Assert.Equal(2, match.HomeScore);
        Assert.Equal(1, match.AwayScore);
    }

    [Fact]
    public void RebuildScoreProjection_CreditsOwnGoalToOpponent()
    {
        var match = CreateMatch();

        // Автогол игрока хозяев засчитывается гостям.
        match.RebuildScoreProjection(new[] { OwnGoal(match, HomeTeamId, 1) });

        Assert.Equal(0, match.HomeScore);
        Assert.Equal(1, match.AwayScore);
    }

    [Fact]
    public void RebuildScoreProjection_IgnoresVoidedGoal()
    {
        var match = CreateMatch();
        var goal = Goal(match, HomeTeamId, 1);

        match.RebuildScoreProjection(new[] { goal, VoidGoal(match, goal, 2) });

        Assert.Equal(0, match.HomeScore);
        Assert.Equal(0, match.AwayScore);
    }

    [Fact]
    public void RebuildScoreProjection_IsIdempotent()
    {
        var match = CreateMatch();
        var events = new[] { Goal(match, HomeTeamId, 1), Goal(match, AwayTeamId, 2) };

        match.RebuildScoreProjection(events);
        match.RebuildScoreProjection(events);

        Assert.Equal(1, match.HomeScore);
        Assert.Equal(1, match.AwayScore);
    }

    [Fact]
    public void RebuildScoreProjection_ThrowsForTeamOutsideMatch()
    {
        var match = CreateMatch();
        var foreignEvent = Goal(match, Guid.NewGuid(), 1);

        Assert.Throws<DomainException>(() => match.RebuildScoreProjection(new[] { foreignEvent }));
    }

    [Fact]
    public void RebuildScoreProjection_ThrowsForEventOfAnotherMatch()
    {
        var match = CreateMatch();
        var otherMatch = CreateMatch();
        var foreignEvent = Goal(otherMatch, HomeTeamId, 1);

        Assert.Throws<DomainException>(() => match.RebuildScoreProjection(new[] { foreignEvent }));
    }

    [Fact]
    public void EnsureEventsCanBeChanged_ThrowsAfterFinish()
    {
        var match = CreateMatch();
        match.Start(DateTime.UtcNow);
        match.Finish(DateTime.UtcNow);

        Assert.Throws<DomainException>(match.EnsureEventsCanBeChanged);
    }

    [Fact]
    public void EnsureEventsCanBeChanged_AllowsRunningMatch()
    {
        var match = CreateMatch();
        match.Start(DateTime.UtcNow);

        match.EnsureEventsCanBeChanged();
    }

    [Fact]
    public void EnsureCanAccept_RejectsGoalBeforeKickOff()
    {
        var match = CreateMatch();

        Assert.Throws<DomainException>(() => match.EnsureCanAccept(Goal(match, HomeTeamId, 1)));
    }

    [Fact]
    public void EnsureCanAccept_AcceptsStatisticAndItsVoidBeforeKickOff()
    {
        var match = CreateMatch();
        var corner = Event(match, MatchEventType.Corner, HomeTeamId, 1);

        match.EnsureCanAccept(corner);
        match.EnsureCanAccept(VoidGoal(match, corner, 2));
    }

    [Fact]
    public void EnsureCanAccept_AcceptsKickOffOfScheduledMatch()
    {
        var match = CreateMatch();

        match.EnsureCanAccept(Event(match, MatchEventType.MatchStarted, teamId: null, 1));
    }

    [Fact]
    public void EnsureCanAccept_AfterFinish_RejectsRefereeButAcceptsOrganizerCorrection()
    {
        var match = CreateMatch();
        match.Start(DateTime.UtcNow.AddMinutes(-100));
        match.Finish(DateTime.UtcNow.AddMinutes(-5));
        var goal = Goal(match, AwayTeamId, 3);

        Assert.Throws<DomainException>(() => match.EnsureCanAccept(goal));
        match.EnsureCanAccept(goal, organizerCorrection: true);
    }

    [Fact]
    public void EnsureCanAccept_AfterFinish_OrganizerCannotChangeStatus()
    {
        var match = CreateMatch();
        match.Start(DateTime.UtcNow.AddMinutes(-100));
        match.Finish(DateTime.UtcNow.AddMinutes(-5));

        Assert.Throws<DomainException>(() => match.EnsureCanAccept(
            Event(match, MatchEventType.MatchStarted, teamId: null, 3),
            organizerCorrection: true));
    }

    [Fact]
    public void Finish_FromPause_IsAllowed()
    {
        var match = CreateMatch();
        var kickOff = DateTime.UtcNow.AddMinutes(-100);
        match.Start(kickOff);
        match.Stop(kickOff.AddMinutes(90));

        match.Finish(kickOff.AddMinutes(91));

        Assert.Equal(MatchStatus.Finished, match.Status);
    }

    [Fact]
    public void Finish_BeforeKickOffTime_Throws()
    {
        var match = CreateMatch();
        var kickOff = DateTime.UtcNow.AddMinutes(-100);
        match.Start(kickOff);

        Assert.Throws<DomainException>(() => match.Finish(kickOff.AddMinutes(-30)));
    }

    [Fact]
    public void Cancel_ClosesProtocol_AndCannotBeRepeated()
    {
        var match = CreateMatch();
        match.Start(DateTime.UtcNow.AddMinutes(-10));

        match.Cancel();

        Assert.Equal(MatchStatus.Cancelled, match.Status);
        Assert.Throws<DomainException>(() => match.EnsureCanAccept(Goal(match, HomeTeamId, 2), organizerCorrection: true));
        Assert.Throws<ConflictException>(match.Cancel);
    }

    [Fact]
    public void Create_ShotWithExpectedGoalsRoundingToZero_Throws()
    {
        Assert.Throws<DomainException>(() => MatchEvent.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            MatchEventType.Shot,
            HomeTeamId,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: null,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 1,
            expectedGoals: 0.004m));
    }

    [Fact]
    public void Create_OwnGoalWithAssist_Throws()
    {
        Assert.Throws<DomainException>(() => MatchEvent.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            MatchEventType.OwnGoal,
            HomeTeamId,
            playerId: Guid.NewGuid(),
            relatedPlayerId: Guid.NewGuid(),
            targetEventId: null,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 1));
    }

    [Fact]
    public void Lifecycle_TimesComeFromEvents_NotFromServerArrival()
    {
        var match = CreateMatch();
        var kickOff = DateTime.UtcNow.AddHours(-2);

        match.Start(kickOff);
        match.Stop(kickOff.AddMinutes(10));
        match.Resume(kickOff.AddMinutes(12));
        match.Finish(kickOff.AddMinutes(90));

        Assert.Equal(kickOff, match.StartedAtUtc);
        Assert.Equal(kickOff.AddMinutes(90), match.FinishedAtUtc);
        Assert.Equal(120_000, match.PeriodPausedMilliseconds);
    }

    [Fact]
    public void Resume_WithClockMovedBack_DoesNotMakePauseNegative()
    {
        var match = CreateMatch();
        var now = DateTime.UtcNow;

        match.Start(now);
        match.Stop(now);
        match.Resume(now.AddMinutes(-5));

        Assert.Equal(0, match.PeriodPausedMilliseconds);
    }

    [Fact]
    public void StartNextPeriod_DuringPause_KeepsClockStoppedAtZero()
    {
        var match = CreateMatch();
        var now = DateTime.UtcNow;

        match.Start(now);
        match.Stop(now.AddMinutes(45));
        match.StartNextPeriod(now.AddMinutes(60));

        Assert.Equal(MatchStatus.Pause, match.Status);
        Assert.Equal(now.AddMinutes(60), match.PausedAtUtc);
        Assert.Equal(now.AddMinutes(60), match.PeriodStartedAtUtc);
    }

    [Theory]
    [InlineData(false, 25)]
    [InlineData(true, 24)]
    public void ApplyLifecycle_PeriodEndFreezesClockAndNextPeriodStartsRunning(bool paused, int stoppedMinute)
    {
        var match = CreateMatch();
        var kickoff = DateTime.UtcNow;
        match.Start(kickoff);
        match.Stop(kickoff.AddMinutes(10));
        match.Resume(kickoff.AddMinutes(12));
        if (paused)
            match.Stop(kickoff.AddMinutes(24));

        var periodEnd = MatchEvent.Create(
            Guid.NewGuid(), match.Id, MatchEventType.PeriodEnded, null, null, null, null, null,
            kickoff.AddMinutes(25), sequenceNumber: 1);
        match.EnsureCanAccept(periodEnd);
        match.ApplyLifecycle(periodEnd);

        Assert.True(periodEnd.IsLifecycle);
        Assert.Equal(MatchStatus.Halftime, match.Status);
        Assert.Equal(1, match.CurrentPeriod);
        Assert.Equal(kickoff.AddMinutes(stoppedMinute), match.PausedAtUtc);
        Assert.Equal(120_000, match.PeriodPausedMilliseconds);
        Assert.Throws<DomainException>(() => match.Resume(kickoff.AddMinutes(26)));
        Assert.Throws<DomainException>(() => match.EndPeriod(kickoff.AddMinutes(26)));

        var nextStart = kickoff.AddMinutes(40);
        match.StartNextPeriod(nextStart);

        Assert.Equal(MatchStatus.InProgress, match.Status);
        Assert.Equal(2, match.CurrentPeriod);
        Assert.Equal(nextStart, match.PeriodStartedAtUtc);
        Assert.Equal(0, match.PeriodPausedMilliseconds);
        Assert.Null(match.PausedAtUtc);
        Assert.Throws<DomainException>(() => match.EndPeriod(nextStart.AddMinutes(25)));
    }

    [Fact]
    public void ApplyLifecycle_InvalidTransition_Throws()
    {
        var match = CreateMatch();
        var finish = MatchEvent.Create(
            Guid.NewGuid(),
            match.Id,
            MatchEventType.MatchFinished,
            teamId: null,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: null,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 1);

        Assert.Throws<DomainException>(() => match.ApplyLifecycle(finish));
    }

    [Fact]
    public void Create_WithoutClientGeneratedId_Throws()
    {
        Assert.Throws<DomainException>(() => MatchEvent.Create(
            Guid.Empty,
            Guid.NewGuid(),
            MatchEventType.Goal,
            HomeTeamId,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: null,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 1));
    }

    [Fact]
    public void Create_GoalWithoutTeam_Throws()
    {
        Assert.Throws<DomainException>(() => MatchEvent.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            MatchEventType.Goal,
            teamId: null,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: null,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 1));
    }

    [Fact]
    public void Create_VoidWithoutTarget_Throws()
    {
        Assert.Throws<DomainException>(() => MatchEvent.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            MatchEventType.EventVoided,
            teamId: null,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: null,
            reason: "ошибочное событие",
            DateTime.UtcNow,
            sequenceNumber: 1));
    }

    [Fact]
    public void Create_VoidOfItself_Throws()
    {
        var id = Guid.NewGuid();

        Assert.Throws<DomainException>(() => MatchEvent.Create(
            id,
            Guid.NewGuid(),
            MatchEventType.EventVoided,
            teamId: null,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: id,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 1));
    }

    [Fact]
    public void Create_WithNonPositiveSequenceNumber_Throws()
    {
        Assert.Throws<DomainException>(() => MatchEvent.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            MatchEventType.YellowCard,
            HomeTeamId,
            playerId: null,
            relatedPlayerId: null,
            targetEventId: null,
            reason: null,
            DateTime.UtcNow,
            sequenceNumber: 0));
    }

    private static Match CreateMatch() => Match.Create(
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        HomeTeamId,
        AwayTeamId,
        DateTime.UtcNow,
        MatchFormat.Create(periodsCount: 2, periodDurationMinutes: 45, extraTimeEnabled: false, penaltyShootoutEnabled: false));

    private static MatchEvent Goal(Match match, Guid teamId, long sequenceNumber) => MatchEvent.Create(
        Guid.NewGuid(),
        match.Id,
        MatchEventType.Goal,
        teamId,
        playerId: null,
        relatedPlayerId: null,
        targetEventId: null,
        reason: null,
        DateTime.UtcNow,
        sequenceNumber);

    private static MatchEvent Event(Match match, MatchEventType type, Guid? teamId, long sequenceNumber) => MatchEvent.Create(
        Guid.NewGuid(),
        match.Id,
        type,
        teamId,
        playerId: null,
        relatedPlayerId: null,
        targetEventId: null,
        reason: null,
        DateTime.UtcNow,
        sequenceNumber);

    private static MatchEvent OwnGoal(Match match, Guid teamId, long sequenceNumber) => MatchEvent.Create(
        Guid.NewGuid(),
        match.Id,
        MatchEventType.OwnGoal,
        teamId,
        playerId: null,
        relatedPlayerId: null,
        targetEventId: null,
        reason: null,
        DateTime.UtcNow,
        sequenceNumber);

    private static MatchEvent VoidGoal(Match match, MatchEvent target, long sequenceNumber) => MatchEvent.Create(
        Guid.NewGuid(),
        match.Id,
        MatchEventType.EventVoided,
        teamId: null,
        playerId: null,
        relatedPlayerId: null,
        targetEventId: target.Id,
        reason: "ошибка судьи",
        DateTime.UtcNow,
        sequenceNumber);
}
