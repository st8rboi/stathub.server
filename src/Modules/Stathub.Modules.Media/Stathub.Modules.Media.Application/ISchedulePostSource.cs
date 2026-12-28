namespace Stathub.Modules.Media.Application;

public interface ISchedulePostSource
{
    Task<bool> IsTournamentMatchAsync(Guid tournamentId, Guid matchId, CancellationToken cancellationToken);

    Task<SchedulePostTournament> GetTournamentAsync(Guid tournamentId, CancellationToken cancellationToken);

    Task<IReadOnlyList<SchedulePostFixture>> GetFixturesAsync(
        Guid tournamentId,
        DateTime fromUtc,
        DateTime beforeUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, SchedulePostTeamDto>> GetTeamsAsync(
        IReadOnlyCollection<Guid> teamIds,
        CancellationToken cancellationToken);
}

public sealed record SchedulePostTournament(
    string Name,
    string LeagueName,
    string? LeagueLogoUrl,
    IReadOnlyList<SchedulePostDivision> Divisions);

public sealed record SchedulePostDivision(Guid Id, string Name);

public sealed record SchedulePostFixture(
    Guid Id,
    int Number,
    Guid DivisionId,
    Guid HomeTeamId,
    Guid AwayTeamId,
    DateTime ScheduledTimeUtc);
