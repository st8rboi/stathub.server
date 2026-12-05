using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;

namespace Stathub.Modules.Matches.Domain.Services;

public sealed record GoalkeeperStatistics(Guid TeamId, Guid PlayerId, decimal PreventedGoals)
{
    public static IEnumerable<GoalkeeperStatistics> Calculate(Guid homeId, Guid awayId, int homeScore,
        int awayScore, IReadOnlyCollection<MatchEvent> events)
    {
        var statistics = MatchStatistics.Compute(homeId, awayId, events);
        if (statistics.IsEmpty)
            yield break;

        var voided = events.Where(item => item.Type == MatchEventType.EventVoided)
            .Select(item => item.TargetEventId).ToHashSet();
        var assignments = events.Where(item => item.Type == MatchEventType.GoalkeeperAssigned && !voided.Contains(item.Id))
            .GroupBy(item => item.TeamId);
        foreach (var team in assignments)
        {
            var keeper = team.OrderByDescending(item => item.SequenceNumber).ThenByDescending(item => item.Id).First();
            if (keeper.TeamId == homeId)
                yield return new(homeId, keeper.PlayerId!.Value, statistics.Away.ExpectedGoals - awayScore);
            else if (keeper.TeamId == awayId)
                yield return new(awayId, keeper.PlayerId!.Value, statistics.Home.ExpectedGoals - homeScore);
        }
    }
}
