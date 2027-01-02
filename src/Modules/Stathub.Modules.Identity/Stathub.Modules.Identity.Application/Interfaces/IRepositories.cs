using Stathub.Modules.Identity.Domain.Entities;
using Stathub.Modules.Identity.Domain.Enums;

namespace Stathub.Modules.Identity.Application.Interfaces;

public interface IUserRepository
{
    Task<List<(Guid Id, string Name, Guid TenantId, string Organization)>> RefereesAsync(CancellationToken ct);
    Task LockNameAsync(string name, CancellationToken ct);

    Task<User?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<User?> GetByLoginAsync(string normalizedLogin, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<User>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);

    Task AddAsync(User user, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

public interface ITenantRepository
{
    Task<IReadOnlyList<Tenant>> ListAsync(CancellationToken cancellationToken);

    Task<Tenant?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<Tenant?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Tenant>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);

    Task AddAsync(Tenant tenant, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

public sealed record StaffLimits(int? Limit, bool CanAppointAdmins);

public interface IStaffLimitProvider
{
    Task<StaffLimits> GetStaffLimitsAsync(Guid tenantId, CancellationToken cancellationToken);
}

public interface IUserRoleAssignmentRepository
{
    Task<T> WithStaffLockAsync<T>(Guid tenantId, Func<Task<T>> action, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> GetActiveUserIdsByRolesAsync(
        Guid tenantId, UserRole[] roles, CancellationToken cancellationToken);

    Task<IReadOnlyList<UserRoleAssignment>> GetActiveByUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserRoleAssignment>> GetActiveByTenantAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default);

    Task<UserRoleAssignment?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task AddAsync(UserRoleAssignment assignment, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

public interface IRefreshTokenRepository
{
    Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken cancellationToken = default);

    Task AddAsync(RefreshToken refreshToken, CancellationToken cancellationToken = default);

    /// <summary>Отзывает все активные токены пользователя (смена пароля, выход со всех устройств).</summary>
    Task RevokeAllForUserAsync(Guid userId, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
