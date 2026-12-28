using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Media.Application;

public sealed record BroadcastMatchDto(
    Guid MatchId, int Number, Guid DivisionId, DateTime StartsAt,
    SchedulePostTeamDto Home, SchedulePostTeamDto Away, bool HasKey);

public interface IBroadcastRepository
{
    Task<HashSet<Guid>> ListConfiguredAsync(Guid tournamentId, Guid[] matchIds, CancellationToken ct);
    Task<string?> GetKeyAsync(Guid tournamentId, Guid matchId, CancellationToken ct);
    Task SaveKeyAsync(Guid tournamentId, Guid matchId, string key, CancellationToken ct);
    Task DeleteKeyAsync(Guid tournamentId, Guid matchId, CancellationToken ct);
}

public sealed class BroadcastService(ISchedulePostSource source, IMediaAccess access, IBroadcastRepository repository)
{
    public async Task<IReadOnlyList<BroadcastMatchDto>> ListAsync(
        Guid tournamentId, DateTimeOffset from, DateTimeOffset before, CancellationToken ct)
    {
        await EnsureAccessAsync(ct);
        if (before <= from || before - from > TimeSpan.FromDays(32))
            throw new DomainException("Выберите период до 32 дней.");

        var fixtures = await source.GetFixturesAsync(tournamentId, from.UtcDateTime, before.UtcDateTime, ct);
        if (fixtures.Count == 0) return [];

        var teamIds = fixtures.SelectMany(m => new[] { m.HomeTeamId, m.AwayTeamId }).Distinct().ToArray();
        var teams = await source.GetTeamsAsync(teamIds, ct);
        var configured = await repository.ListConfiguredAsync(tournamentId, fixtures.Select(m => m.Id).ToArray(), ct);

        return fixtures.OrderBy(m => m.ScheduledTimeUtc).ThenBy(m => m.Number)
            .Select(m => new BroadcastMatchDto(m.Id, m.Number, m.DivisionId, m.ScheduledTimeUtc,
                Team(m.HomeTeamId), Team(m.AwayTeamId), configured.Contains(m.Id)))
            .ToArray();

        SchedulePostTeamDto Team(Guid id) => teams.TryGetValue(id, out var team)
            ? team : throw new NotFoundException($"Команда '{id}' не найдена.");
    }

    public async Task<string> GetKeyAsync(Guid tournamentId, Guid matchId, CancellationToken ct)
    {
        await EnsureMatchAsync(tournamentId, matchId, ct);
        return await repository.GetKeyAsync(tournamentId, matchId, ct)
            ?? throw new NotFoundException("Ключ трансляции ещё не добавлен.");
    }

    public async Task SaveKeyAsync(Guid tournamentId, Guid matchId, string? key, CancellationToken ct)
    {
        await EnsureMatchAsync(tournamentId, matchId, ct);
        key = key?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 1024 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new DomainException("Введите ключ до 1024 символов без пробелов и переносов строки.");
        if (key.Contains("://", StringComparison.Ordinal))
            throw new DomainException("Вставьте только ключ вещания без адреса сервера.");

        await repository.SaveKeyAsync(tournamentId, matchId, key, ct);
    }

    public async Task DeleteKeyAsync(Guid tournamentId, Guid matchId, CancellationToken ct)
    {
        await EnsureMatchAsync(tournamentId, matchId, ct);
        await repository.DeleteKeyAsync(tournamentId, matchId, ct);
    }

    private async Task EnsureMatchAsync(Guid tournamentId, Guid matchId, CancellationToken ct)
    {
        await EnsureAccessAsync(ct);
        if (!await source.IsTournamentMatchAsync(tournamentId, matchId, ct))
            throw new NotFoundException("Матч не найден.");
    }

    private async Task EnsureAccessAsync(CancellationToken ct)
    {
        if (!await access.CanUseMediaAsync(ct))
            throw new ForbiddenException("Медиа доступны на тарифе Premium.");
    }
}
