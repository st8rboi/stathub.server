using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;

namespace Stathub.Modules.Matches.Application.Dtos;

public sealed record MatchDto(
    Guid Id,
    // Короткий сквозной номер — для ссылки на оверлей трансляции
    int Number,
    Guid StageId,
    Guid TournamentId,
    Guid DivisionId,
    // Группа кругового этапа; null — этап без групп
    Guid? GroupId,
    Guid HomeTeamId,
    Guid AwayTeamId,
    DateTime CreatedAtUtc,
    DateTime ScheduledTimeUtc,
    DateTime? StartedAtUtc,
    MatchStatus Status,
    int HomeScore,
    int AwayScore,
    // Снимок регламента матча: заполняется при создании из правил этапа
    int PeriodsCount,
    int PeriodDurationMinutes,
    bool ExtraTimeEnabled,
    bool PenaltyShootoutEnabled,
    bool BonusGoalEnabled,
    // Текущий период: 0 — матч ещё не начат
    int CurrentPeriod,
    DateTime? PeriodStartedAtUtc,
    // Секундомер: часы периода = (PausedAtUtc ?? сейчас) - PeriodStartedAtUtc - PeriodPausedMilliseconds
    DateTime? PausedAtUtc,
    long PeriodPausedMilliseconds,
    DateTime? FinishedAtUtc,
    // Сколько событий протокола ждут разбора организатором
    int EventsForReview,
    int? RoundNumber = null
    )
{
    internal static MatchDto From(Match match) => new(
        match.Id,
        match.Number,
        match.StageId,
        match.TournamentId,
        match.DivisionId,
        match.GroupId,
        match.HomeTeamId,
        match.AwayTeamId,
        match.CreatedAtUtc,
        match.ScheduledTimeUtc,
        match.StartedAtUtc,
        match.Status,
        match.HomeScore,
        match.AwayScore,
        match.PeriodsCount,
        match.PeriodDurationMinutes,
        match.ExtraTimeEnabled,
        match.PenaltyShootoutEnabled,
        match.BonusGoalEnabled,
        match.CurrentPeriod,
        match.PeriodStartedAtUtc,
        match.PausedAtUtc,
        match.PeriodPausedMilliseconds,
        match.FinishedAtUtc,
        match.EventsForReview,
        match.RoundNumber
    );
}
