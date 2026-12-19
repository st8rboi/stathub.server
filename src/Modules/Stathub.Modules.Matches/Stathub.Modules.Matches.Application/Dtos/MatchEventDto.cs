using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;

namespace Stathub.Modules.Matches.Application.Dtos;

/// <summary>
/// Событие протокола в ответе API. <see cref="IsVoided"/> считается по логу:
/// отменённые события остаются в протоколе, но помечаются — в UI их показывают зачёркнутыми.
/// </summary>
public sealed record MatchEventDto(
    Guid Id,
    Guid MatchId,
    MatchEventType Type,
    Guid? TeamId,
    Guid? PlayerId,
    Guid? RelatedPlayerId,
    Guid? TargetEventId,
    string? Reason,
    DateTime ClientTimestampUtc,
    DateTime OccurredAtUtc,
    string? ReviewNote,
    long SequenceNumber,
    DateTime CreatedAtUtc,
    bool IsVoided,
    decimal? ExpectedGoals,
    GoalKind? GoalKind,
    int? ScoreValue)
{
    internal static MatchEventDto From(MatchEvent matchEvent, IReadOnlySet<Guid> voidedEventIds, int? scoreValue) => new(
        matchEvent.Id,
        matchEvent.MatchId,
        matchEvent.Type,
        matchEvent.TeamId,
        matchEvent.PlayerId,
        matchEvent.RelatedPlayerId,
        matchEvent.TargetEventId,
        matchEvent.Reason,
        matchEvent.ClientTimestampUtc,
        matchEvent.EffectiveTimeUtc,
        matchEvent.ReviewNote,
        matchEvent.SequenceNumber,
        matchEvent.CreatedAtUtc,
        voidedEventIds.Contains(matchEvent.Id),
        matchEvent.ExpectedGoals,
        matchEvent.GoalKind,
        scoreValue);
}
