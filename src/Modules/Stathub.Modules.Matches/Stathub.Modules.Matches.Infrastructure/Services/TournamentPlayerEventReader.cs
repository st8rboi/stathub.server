using Microsoft.EntityFrameworkCore;
using Stathub.Modules.Matches.Domain.Services;
using Stathub.Modules.Matches.Application.Dtos;
using Stathub.Modules.Matches.Application.Enums;
using Stathub.Modules.Matches.Application.Interfaces;
using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Infrastructure.Persistence;

namespace Stathub.Modules.Matches.Infrastructure.Services;

/// <summary>
/// События игроков дивизиона одним запросом. Отмены вычисляются здесь же: в БД флага
/// «отменено» нет, состояние выводится из лога (`EventVoided` → `TargetEventId`).
/// </summary>
internal sealed class TournamentPlayerEventReader(MatchesDbContext dbContext) : ITournamentPlayerEventReader
{
    private static readonly Dictionary<MatchEventType, TournamentPlayerEventKind> KindMap = new()
    {
        [MatchEventType.Goal] = TournamentPlayerEventKind.Goal,
        [MatchEventType.OwnGoal] = TournamentPlayerEventKind.OwnGoal,
        [MatchEventType.YellowCard] = TournamentPlayerEventKind.YellowCard,
        [MatchEventType.RedCard] = TournamentPlayerEventKind.RedCard,
        [MatchEventType.PenaltyMissed] = TournamentPlayerEventKind.PenaltyMissed
    };

    public async Task<IReadOnlyList<TournamentPlayerEventDto>> GetByDivisionAsync(
        Guid divisionId,
        CancellationToken cancellationToken = default)
    {
        var rows = await (
            from match in dbContext.Matches.AsNoTracking()
            join item in dbContext.MatchEvents.AsNoTracking() on match.Id equals item.MatchId
            where match.DivisionId == divisionId && match.Status != MatchStatus.Cancelled
            select new { match.Id, match.HomeTeamId, match.AwayTeamId, match.Status,
                match.HomeScore, match.AwayScore, Event = item }).ToListAsync(cancellationToken);

        var result = new List<TournamentPlayerEventDto>();
        foreach (var group in rows.GroupBy(row => row.Id))
        {
            var match = group.First();
            var events = group.Select(row => row.Event).ToList();
            var bonus = BonusBall.Compute(events);
            var voided = events.Where(item => item.Type == MatchEventType.EventVoided)
                .Select(item => item.TargetEventId).ToHashSet();
            var active = events.Where(item => !voided.Contains(item.Id)).ToList();
            foreach (var item in active)
            {
                if ((item.PlayerId.HasValue || item.RelatedPlayerId.HasValue) && KindMap.TryGetValue(item.Type, out var kind))
                    result.Add(new(item.MatchId, item.PlayerId, item.TeamId, item.RelatedPlayerId, kind,
                        bonus.ValueFor(item), item.GoalKind == GoalKind.Penalty));
            }

            if (match.Status != MatchStatus.Finished)
                continue;

            foreach (var keeper in GoalkeeperStatistics.Calculate(match.HomeTeamId, match.AwayTeamId,
                         match.HomeScore, match.AwayScore, events))
                result.Add(new(match.Id, keeper.PlayerId, keeper.TeamId, null, TournamentPlayerEventKind.Goalkeeper,
                    PreventedGoals: keeper.PreventedGoals));
        }
        return result;
    }
}
