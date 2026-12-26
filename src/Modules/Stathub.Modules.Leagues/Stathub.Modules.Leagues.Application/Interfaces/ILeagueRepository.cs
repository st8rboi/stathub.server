using Stathub.Modules.Leagues.Domain.Entities;
using Stathub.Modules.Leagues.Domain.Enums;

namespace Stathub.Modules.Leagues.Application.Interfaces;

public interface ILeagueLimitProvider
{
    Task<int?> GetActiveLeagueLimitAsync(Guid organizerId, CancellationToken cancellationToken);
}

public interface ILeagueRepository
{
    Task WithCreationLockAsync(Guid organizerId, Func<Task> create, CancellationToken cancellationToken);

    Task<int> CountActiveAsync(Guid organizerId, CancellationToken cancellationToken);

    Task<League?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<League?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<League>> ListAsync(
        Guid? organizerId,
        LeagueStatus? status,
        CancellationToken cancellationToken = default);

    Task AddAsync(League league, CancellationToken cancellationToken = default);

    void Remove(League league);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
