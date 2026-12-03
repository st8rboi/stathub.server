namespace Stathub.Modules.Media.Application;

public sealed record SchedulePostDto(
    string TournamentName,
    string LeagueName,
    string? LeagueLogoUrl,
    int? RoundNumber,
    DateOnly From,
    DateOnly Through,
    IReadOnlyList<DivisionScheduleDto> Divisions);

public sealed record DivisionScheduleDto(
    Guid DivisionId,
    string Name,
    IReadOnlyList<SchedulePostMatchDto> Matches);

public sealed record SchedulePostMatchDto(
    Guid MatchId,
    DateTimeOffset StartsAt,
    SchedulePostTeamDto Home,
    SchedulePostTeamDto Away);

public sealed record SchedulePostTeamDto(string Name, string? LogoUrl);
