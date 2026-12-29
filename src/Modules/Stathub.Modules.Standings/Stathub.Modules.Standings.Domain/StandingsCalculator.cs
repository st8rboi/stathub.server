
using Stathub.Modules.Standings.Domain.Enums;
using Stathub.Modules.Standings.Domain.Models;

namespace Stathub.Modules.Standings.Domain;

/// <summary>
/// Расчёт турнирной таблицы этапа из результатов матчей.
/// Таблица не хранится и пересчитывается при каждом запросе.
/// </summary>
public static class StandingsCalculator
{
    /// <summary>
    /// Формирует одну общую таблицу либо отдельные таблицы по группам.
    /// Команды отображаются даже без сыгранных матчей.
    /// </summary>
    public static IReadOnlyList<StandingsTable> CalculateTables(
        IReadOnlyCollection<StandingsMatch> matches,
        StandingsRules rules)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(rules);

        var qualifiers = Math.Max(rules.QualifiersCount ?? 0, 0);
        var eliminated = Math.Max(rules.EliminatedCount ?? 0, 0);

        if (rules.Groups is not { Count: > 0 } groups)
        {
            return
            [
                new StandingsTable(
                    null,
                    null,
                    Calculate(matches, rules, rules.TeamIds ?? []),
                    qualifiers,
                    eliminated)
            ];
        }

        return groups
            .OrderBy(group => group.Order)
            .Select(group =>
            {
                var groupMatches = matches
                    .Where(match => match.GroupId == group.Id)
                    .ToList();

                return new StandingsTable(
                    group.Id,
                    group.Name,
                    Calculate(groupMatches, rules, group.TeamIds),
                    qualifiers,
                    eliminated);
            })
            .ToList();
    }

    public static IReadOnlyList<StandingsEntry> Calculate(
        IReadOnlyCollection<StandingsMatch> matches,
        StandingsRules rules)
    {
        return Calculate(matches, rules, []);
    }

    /// <param name="teamIds">
    /// Команды, которые должны присутствовать в таблице,
    /// даже если ещё не сыграли.
    /// </param>
    public static IReadOnlyList<StandingsEntry> Calculate(
        IReadOnlyCollection<StandingsMatch> matches,
        StandingsRules rules,
        IReadOnlyCollection<Guid> teamIds)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(teamIds);

        var table = new Dictionary<Guid, Accumulator>();

        foreach (var teamId in teamIds)
        {
            GetOrCreate(table, teamId);
        }

        foreach (var match in matches)
        {
            var home = GetOrCreate(table, match.HomeTeamId);
            var away = GetOrCreate(table, match.AwayTeamId);

            home.AddResult(
                match.HomeScore,
                match.AwayScore,
                PointsFor(match.HomeScore, match.AwayScore, rules));

            away.AddResult(
                match.AwayScore,
                match.HomeScore,
                PointsFor(match.AwayScore, match.HomeScore, rules));
        }

        var entries = table.Values
            .Select(accumulator => accumulator.ToEntry())
            .ToList();

        var criteria = rules.Tiebreakers.Count == 0 ? StandingsRules.Default.Tiebreakers : rules.Tiebreakers;
        return entries.GroupBy(row => row.Points)
            .OrderByDescending(group => group.Key)
            .SelectMany(group => Rank(group.ToList(), 0))
            .ToList();

        IEnumerable<StandingsEntry> Rank(List<StandingsEntry> tied, int index)
        {
            if (tied.Count < 2)
                return tied;
            if (index == criteria.Count)
                return tied.OrderBy(row => row.TeamId);

            // Для трёх и более команд попарные сравнения могут дать цикл.
            // Считаем очки и разницу в матчах всей оставшейся группы.
            if (criteria[index] == StandingsTiebreaker.HeadToHead)
            {
                var direct = tied.ToDictionary(row => row.TeamId, _ => (Points: 0, Difference: 0));
                foreach (var match in matches)
                {
                    if (!direct.TryGetValue(match.HomeTeamId, out var home)
                        || !direct.TryGetValue(match.AwayTeamId, out var away))
                        continue;

                    var diff = match.HomeScore - match.AwayScore;
                    direct[match.HomeTeamId] = (home.Points + PointsFor(match.HomeScore, match.AwayScore, rules),
                        home.Difference + diff);
                    direct[match.AwayTeamId] = (away.Points + PointsFor(match.AwayScore, match.HomeScore, rules),
                        away.Difference - diff);
                }

                return tied.GroupBy(row => direct[row.TeamId])
                    .OrderByDescending(group => group.Key)
                    .SelectMany(group => Rank(group.ToList(), index + 1));
            }

            return tied.GroupBy(row => criteria[index] switch
                {
                    StandingsTiebreaker.GoalDifference => row.GoalDifference,
                    StandingsTiebreaker.GoalsScored => row.GoalsFor,
                    _ => throw new ArgumentOutOfRangeException(nameof(rules))
                })
                .OrderByDescending(group => group.Key)
                .SelectMany(group => Rank(group.ToList(), index + 1));
        }
    }

    private static int PointsFor(
        int scored,
        int conceded,
        StandingsRules rules)
    {
        if (scored > conceded)
            return rules.WinPoints;

        if (scored == conceded)
            return rules.DrawPoints;

        return rules.LossPoints;
    }

    private static Accumulator GetOrCreate(
        Dictionary<Guid, Accumulator> table,
        Guid teamId)
    {
        if (table.TryGetValue(teamId, out var accumulator))
            return accumulator;

        accumulator = new Accumulator(teamId);
        table[teamId] = accumulator;

        return accumulator;
    }

    private sealed class Accumulator(Guid teamId)
    {
        private int _played;
        private int _wins;
        private int _draws;
        private int _losses;
        private int _goalsFor;
        private int _goalsAgainst;
        private int _points;

        public void AddResult(int scored, int conceded, int points)
        {
            _played++;
            _goalsFor += scored;
            _goalsAgainst += conceded;
            _points += points;

            if (scored > conceded)
                _wins++;
            else if (scored == conceded)
                _draws++;
            else
                _losses++;
        }

        public StandingsEntry ToEntry() => new(
            teamId,
            _played,
            _wins,
            _draws,
            _losses,
            _goalsFor,
            _goalsAgainst,
            _goalsFor - _goalsAgainst,
            _points);
    }

}
