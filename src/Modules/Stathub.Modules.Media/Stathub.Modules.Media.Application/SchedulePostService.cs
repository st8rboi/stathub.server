using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Media.Application;

public interface IMediaAccess
{
    Task<bool> CanUseMediaAsync(CancellationToken cancellationToken);
}

public sealed class SchedulePostService(ISchedulePostSource source, IMediaAccess access)
{
    public async Task<SchedulePostDto> GetAsync(
        Guid tournamentId,
        DateOnly from,
        DateOnly through,
        string timeZone,
        int? roundNumber,
        CancellationToken cancellationToken)
    {
        if (!await access.CanUseMediaAsync(cancellationToken))
            throw new ForbiddenException("Медиа доступны на тарифе Premium.");

        if (from == DateOnly.MinValue || through == DateOnly.MaxValue || through < from)
            throw new DomainException("Укажите корректные даты начала и окончания тура.");

        if (roundNumber is <= 0)
            throw new DomainException("Номер тура должен быть положительным.");

        if (string.IsNullOrWhiteSpace(timeZone) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone))
            throw new DomainException("Укажите действительный часовой пояс расписания.");

        var fromUtc = GetDateBoundaryUtc(from, zone);
        var beforeUtc = GetDateBoundaryUtc(through.AddDays(1), zone);
        var tournament = await source.GetTournamentAsync(tournamentId, cancellationToken);
        var fixtures = await source.GetFixturesAsync(tournamentId, fromUtc, beforeUtc, cancellationToken);

        var teamIds = fixtures.SelectMany(match => new[] { match.HomeTeamId, match.AwayTeamId }).Distinct().ToArray();
        IReadOnlyDictionary<Guid, SchedulePostTeamDto> teams = teamIds.Length == 0
            ? new Dictionary<Guid, SchedulePostTeamDto>()
            : await source.GetTeamsAsync(teamIds, cancellationToken);

        var matchesByDivision = fixtures.ToLookup(match => match.DivisionId);
        var divisions = tournament.Divisions
            .Where(division => matchesByDivision.Contains(division.Id))
            .Select(division => new DivisionScheduleDto(
                division.Id,
                division.Name,
                matchesByDivision[division.Id]
                    .OrderBy(match => match.ScheduledTimeUtc)
                    .ThenBy(match => match.Id)
                    .Select(match => new SchedulePostMatchDto(
                        match.Id,
                        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(
                            match.ScheduledTimeUtc, DateTimeKind.Utc)), zone),
                        GetTeam(match.HomeTeamId),
                        GetTeam(match.AwayTeamId)))
                    .ToArray()))
            .ToArray();

        return new SchedulePostDto(
            tournament.Name, tournament.LeagueName, tournament.LeagueLogoUrl, roundNumber, from, through, divisions);

        SchedulePostTeamDto GetTeam(Guid id) =>
            teams.TryGetValue(id, out var team)
                ? team
                : throw new NotFoundException($"Команда '{id}' из расписания не найдена.");
    }

    private static DateTime GetDateBoundaryUtc(DateOnly date, TimeZoneInfo zone)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(midnight))
            throw new DomainException("Начало выбранной даты отсутствует в этом часовом поясе.");

        return zone.IsAmbiguousTime(midnight)
            ? new DateTimeOffset(midnight, zone.GetAmbiguousTimeOffsets(midnight).Max()).UtcDateTime
            : TimeZoneInfo.ConvertTimeToUtc(midnight, zone);
    }
}
