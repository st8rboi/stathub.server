using Stathub.Modules.Leagues.Application.Interfaces;
using Stathub.Modules.Matches.Application;
using Stathub.Modules.Media.Application;
using Stathub.Modules.Teams.Application.Interfaces;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Media.Infrastructure;

internal sealed class SchedulePostSource(
    ITournamentReader tournamentReader,
    IDivisionReader divisionReader,
    MatchService matchService,
    ITeamReader teamReader) : ISchedulePostSource
{
    public async Task<bool> IsTournamentMatchAsync(Guid tournamentId, Guid matchId, CancellationToken cancellationToken) =>
        (await matchService.GetByIdAsync(matchId, cancellationToken)).TournamentId == tournamentId;

    public async Task<SchedulePostTournament> GetTournamentAsync(
        Guid tournamentId, CancellationToken cancellationToken)
    {
        var tournament = await tournamentReader.GetPublicInfoAsync(tournamentId, cancellationToken)
            ?? throw new NotFoundException($"Турнир '{tournamentId}' не найден.");
        var divisions = await divisionReader.ListByTournamentAsync(tournamentId, cancellationToken);

        return new SchedulePostTournament(
            tournament.Name,
            tournament.LeagueName,
            tournament.LeagueLogoUrl,
            divisions.Select(division => new SchedulePostDivision(division.DivisionId, division.Name)).ToArray());
    }

    public async Task<IReadOnlyList<SchedulePostFixture>> GetFixturesAsync(
        Guid tournamentId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken)
    {
        var matches = await matchService.ListTournamentScheduleAsync(tournamentId, fromUtc, beforeUtc, cancellationToken);
        return matches.Select(match => new SchedulePostFixture(
            match.Id, match.Number, match.DivisionId, match.HomeTeamId, match.AwayTeamId, match.ScheduledTimeUtc)).ToArray();
    }

    public async Task<IReadOnlyDictionary<Guid, SchedulePostTeamDto>> GetTeamsAsync(
        IReadOnlyCollection<Guid> teamIds, CancellationToken cancellationToken)
    {
        var teams = await teamReader.GetNamesAsync(teamIds, cancellationToken);
        return teams.ToDictionary(team => team.Id, team => new SchedulePostTeamDto(team.Name, team.LogoUrl));
    }
}
