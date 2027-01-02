using Stathub.Modules.Identity.Application.Dtos;
using Stathub.Modules.Identity.Application.Interfaces;
using Stathub.Modules.Identity.Domain.Entities;
using Stathub.Modules.Identity.Domain.Enums;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Identity.Application;

/// <summary>
/// Административное управление аккаунтами: платформа создаёт организатора,
/// организатор — судей и тренеров своей организации, а также назначает их на матчи.
/// </summary>
public sealed class AccountService(
    IUserRepository users,
    ITenantRepository tenants,
    IUserRoleAssignmentRepository assignments,
    IPasswordHasher passwordHasher,
    IStaffLimitProvider staffLimits)
{
    private static readonly UserRole[] StaffRoles = [UserRole.Admin, UserRole.Referee, UserRole.Statistician];

    // Считаем людей, а не назначения на матчи. Смена тарифа не отменяет действующие роли.
    private async Task EnsureStaffAccessAsync(
        Guid tenantId, UserRole role, Guid userId, bool isOwner, CancellationToken cancellationToken)
    {
        if (!StaffRoles.Contains(role)) return;

        var limits = await staffLimits.GetStaffLimitsAsync(tenantId, cancellationToken);
        if (role == UserRole.Admin && !limits.CanAppointAdmins)
            throw new ForbiddenException("Назначать администраторов можно на тарифах Pro и Premium.");

        if (isOwner || limits.Limit is not { } limit) return;

        var staff = await assignments.GetActiveUserIdsByRolesAsync(tenantId, StaffRoles, cancellationToken);
        if (staff.Count >= limit && !staff.Contains(userId))
            throw new ConflictException($"Достигнут лимит сотрудников ({limit}). Освободите место или смените тариф.");
    }

    public async Task<User> CreateSuperAdminAsync(
        string login, string displayName, string password, string? email = null,
        CancellationToken cancellationToken = default)
    {
        if (await users.GetByLoginAsync(User.NormalizeLogin(login), cancellationToken) is not null)
            throw new ConflictException("Логин уже занят.");

        AuthService.EnsurePasswordStrength(password);
        var user = User.CreateSuperAdmin(login, displayName, passwordHasher.Hash(password), email);
        await users.AddAsync(user, cancellationToken);
        await users.SaveChangesAsync(cancellationToken);
        return user;
    }

    public async Task<IReadOnlyList<OrganizationDto>> ListOrganizationsAsync(CancellationToken cancellationToken) =>
        (await tenants.ListAsync(cancellationToken))
            .Select(t => new OrganizationDto(t.Id, t.Name, t.Slug, t.Status)).ToList();

    public async Task EnsureOrganizationAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await tenants.GetByIdAsync(id, cancellationToken) is null)
            throw new NotFoundException("Организация не найдена.");
    }

    /// <summary>Ops-сценарий: новая организация и её владелец. Публичной регистрации нет.</summary>
    public async Task<(Tenant Tenant, User User)> CreateTenantWithOwnerAsync(
        string tenantName,
        string? tenantSlug,
        string login,
        string displayName,
        string password,
        string? email = null,
        CancellationToken cancellationToken = default)
    {
        var slug = Tenant.NormalizeSlug(tenantSlug, tenantName);
        if (await tenants.GetBySlugAsync(slug, cancellationToken) is not null)
            throw new ConflictException($"Организация со slug '{slug}' уже существует.");

        var normalizedLogin = User.NormalizeLogin(login);
        if (await users.GetByLoginAsync(normalizedLogin, cancellationToken) is not null)
            throw new ConflictException($"Логин '{normalizedLogin}' уже занят.");

        AuthService.EnsurePasswordStrength(password);

        var tenant = Tenant.Create(tenantName, slug);
        var user = User.Create(login, displayName, passwordHasher.Hash(password), email);
        var assignment = UserRoleAssignment.Create(user.Id, tenant.Id, UserRole.Organizer, RoleScopeType.Tenant);

        await tenants.AddAsync(tenant, cancellationToken);
        await users.AddAsync(user, cancellationToken);
        await assignments.AddAsync(assignment, cancellationToken);
        await tenants.SaveChangesAsync(cancellationToken);

        return (tenant, user);
    }

    private static string NameKey(string name) =>
        string.Join(" ", name.ToUpperInvariant().Replace('Ё', 'Е')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

    public async Task<object> RefereesAsync(Guid tenantId, CancellationToken ct) =>
        (await users.RefereesAsync(ct)).GroupBy(r => r.Id).Select(g => new
        {
            Id = g.Key, DisplayName = g.First().Name,
            Member = g.Any(r => r.TenantId == tenantId),
            Organizations = g.Select(r => r.Organization).ToArray()
        }).ToArray();

    public Task<bool> AttachRefereeAsync(Guid tenantId, Guid userId, Guid actor, CancellationToken ct) =>
        assignments.WithStaffLockAsync(tenantId, async () =>
        {
            var user = await users.GetByIdAsync(userId, ct);
            var roles = await assignments.GetActiveByUserAsync(userId, ct);
            if (user is null || !user.IsActive || user.IsSuperAdmin ||
                !roles.Any(a => a.Role == UserRole.Referee && a.ScopeType == RoleScopeType.Tenant))
                throw new NotFoundException("Судья не найден.");
            if (roles.Any(a => a.TenantId == tenantId && a.ScopeType == RoleScopeType.Tenant))
                throw new ConflictException("Аккаунт уже состоит в организации.");

            await EnsureStaffAccessAsync(tenantId, UserRole.Referee, userId, false, ct);
            await assignments.AddAsync(UserRoleAssignment.Create(userId, tenantId, UserRole.Referee,
                RoleScopeType.Tenant, grantedByUserId: actor), ct);
            await assignments.SaveChangesAsync(ct);
            return true;
        }, ct);

    /// <summary>Организатор создаёт аккаунт сотрудника (судья/статистик/тренер/админ) в своей организации.</summary>
    public async Task<UserSummaryDto> CreateUserAsync(
        Guid tenantId,
        Guid grantedByUserId,
        string login,
        string displayName,
        string password,
        UserRole role,
        string? email = null,
        CancellationToken cancellationToken = default,
        bool confirmNamesake = false)
    {
        if (role == UserRole.Organizer)
            throw new DomainException("Второго организатора выдаёт только платформа.");

        var normalizedLogin = User.NormalizeLogin(login);
        if (await users.GetByLoginAsync(normalizedLogin, cancellationToken) is not null)
            throw new ConflictException($"Логин '{normalizedLogin}' уже занят.");

        AuthService.EnsurePasswordStrength(password);

        var user = User.Create(login, displayName, passwordHasher.Hash(password), email);
        var assignment = UserRoleAssignment.Create(user.Id, tenantId, role, RoleScopeType.Tenant, grantedByUserId: grantedByUserId);

        return await assignments.WithStaffLockAsync(tenantId, async () =>
        {
            await EnsureStaffAccessAsync(tenantId, role, user.Id, false, cancellationToken);
            if (role == UserRole.Referee)
            {
                var key = NameKey(user.DisplayName);
                await users.LockNameAsync(key, cancellationToken);
                if (!confirmNamesake && (await users.RefereesAsync(cancellationToken)).Any(r => NameKey(r.Name) == key))
                    throw new ConflictException("Судья с таким ФИО уже есть. Проверьте справочник или подтвердите создание тёзки.");
            }
            await users.AddAsync(user, cancellationToken);
            await assignments.AddAsync(assignment, cancellationToken);
            await users.SaveChangesAsync(cancellationToken);

            return new UserSummaryDto(user.Id, user.Login, user.DisplayName, user.Email, user.IsActive, role, user.CreatedAtUtc);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<UserSummaryDto>> ListUsersAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var tenantAssignments = await assignments.GetActiveByTenantAsync(tenantId, cancellationToken);
        if (tenantAssignments.Count == 0)
            return [];

        var userIds = tenantAssignments.Select(a => a.UserId).Distinct().ToList();
        var userList = await users.GetByIdsAsync(userIds, cancellationToken);

        var roleByUser = tenantAssignments
            .GroupBy(a => a.UserId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(a => a.ScopeType == RoleScopeType.Tenant ? 0 : 1)
                    .ThenBy(a => (int)a.Role)
                    .Select(a => a.Role)
                    .First());

        return userList
            .Select(user => new UserSummaryDto(
                user.Id,
                user.Login,
                user.DisplayName,
                user.Email,
                user.IsActive,
                roleByUser[user.Id],
                user.CreatedAtUtc))
            .OrderBy(user => user.DisplayName)
            .ToList();
    }

    /// <summary>Назначение на конкретный объект: матч (судья, статистик), команду (тренер), лигу/турнир (админ).</summary>
    public async Task<AssignmentSummaryDto> AssignScopeAsync(
        Guid tenantId,
        Guid userId,
        UserRole role,
        RoleScopeType scopeType,
        Guid? scopeId,
        Guid grantedByUserId,
        CancellationToken cancellationToken = default)
    {
        // Роль на всю организацию выдаётся только при создании аккаунта (а организатора — платформой).
        // Иначе администратор назначением со скоупом Tenant сделал бы организатором кого угодно, включая себя.
        if (role == UserRole.Organizer)
            throw new DomainException("Второго организатора выдаёт только платформа.");

        if (scopeType == RoleScopeType.Tenant)
            throw new DomainException(
                "Роль на всю организацию задаётся при создании аккаунта. Назначить можно на матч, команду, лигу или турнир.");

        return await assignments.WithStaffLockAsync(tenantId, () =>
            GrantScopeAsync(tenantId, userId, role, scopeType, scopeId, grantedByUserId, cancellationToken), cancellationToken);
    }

    private async Task<AssignmentSummaryDto> GrantScopeAsync(
        Guid tenantId, Guid userId, UserRole role, RoleScopeType scopeType, Guid? scopeId, Guid grantedByUserId,
        CancellationToken cancellationToken)
    {
        var userAssignments = await assignments.GetActiveByUserAsync(userId, cancellationToken);
        if (!userAssignments.Any(a => a.TenantId == tenantId))
            throw new DomainException("Пользователь не состоит в этой организации.");

        var user = await users.GetByIdAsync(userId, cancellationToken)
            ?? throw new NotFoundException("Пользователь не найден.");

        if (!user.IsActive)
            throw new DomainException("Аккаунт отключён — назначить его нельзя.");

        // Идемпотентно: повторный запрос (двойной клик, повтор после обрыва связи) не плодит дубли.
        var assignment = userAssignments.FirstOrDefault(a =>
            a.TenantId == tenantId && a.Role == role && a.ScopeType == scopeType && a.ScopeId == scopeId);

        if (assignment is null)
        {
            var isOwner = userAssignments.Any(a => a.TenantId == tenantId && a.Role == UserRole.Organizer);
            await EnsureStaffAccessAsync(tenantId, role, userId, isOwner, cancellationToken);
            assignment = UserRoleAssignment.Create(
                userId,
                tenantId,
                role,
                scopeType,
                scopeId,
                grantedByUserId);

            await assignments.AddAsync(assignment, cancellationToken);
            await assignments.SaveChangesAsync(cancellationToken);
        }

        return new AssignmentSummaryDto(
            assignment.Id,
            userId,
            user.Login,
            user.DisplayName,
            role,
            scopeType,
            scopeId,
            assignment.GrantedAtUtc);
    }

    // Из других организаций доступны только личные назначения действующего судьи.
    private async Task<IEnumerable<UserRoleAssignment>> CalendarAssignmentsAsync(
        Guid userId, Guid tenantId, CancellationToken ct)
    {
        var roles = await assignments.GetActiveByUserAsync(userId, ct);
        var memberships = roles.Where(a => a.Role == UserRole.Referee && a.ScopeType == RoleScopeType.Tenant)
            .Select(a => a.TenantId).Distinct().ToList();
        if (!memberships.Contains(tenantId) || memberships.Count == 1)
            return roles.Where(a => a.TenantId == tenantId);

        var active = (await tenants.GetByIdsAsync(memberships, ct))
            .Where(t => t.Status == TenantStatus.Active).Select(t => t.Id).ToHashSet();
        return roles.Where(a => a.TenantId == tenantId ||
            (a.Role == UserRole.Referee && active.Contains(a.TenantId)));
    }

    /// <summary>Матчи, на которые назначен пользователь (для «Мои матчи» судьи и статистика).</summary>
    public async Task<IReadOnlyList<Guid>> GetAssignedMatchIdsAsync(
        Guid userId,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var calendar = await CalendarAssignmentsAsync(userId, tenantId, cancellationToken);

        return calendar
            .Where(assignment => assignment.ScopeType == RoleScopeType.Match
                                 && assignment.ScopeId is not null)
            .Select(assignment => assignment.ScopeId!.Value)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Роли пользователя на конкретном матче (судья, статистик). Пусто — матч ему не назначен.
    /// </summary>
    public async Task<IReadOnlyList<UserRole>> GetMatchRolesAsync(
        Guid userId,
        Guid tenantId,
        Guid matchId,
        CancellationToken cancellationToken = default)
    {
        var calendar = await CalendarAssignmentsAsync(userId, tenantId, cancellationToken);

        return calendar
            .Where(assignment => assignment.ScopeType == RoleScopeType.Match
                                 && assignment.ScopeId == matchId)
            .Select(assignment => assignment.Role)
            .Distinct()
            .ToList();
    }

    public async Task RevokeAsync(Guid tenantId, Guid assignmentId, CancellationToken cancellationToken = default)
    {
        var assignment = await assignments.GetByIdAsync(assignmentId, cancellationToken)
            ?? throw new NotFoundException("Назначение не найдено.");

        if (assignment.TenantId != tenantId)
            throw new NotFoundException("Назначение не найдено.");

        assignment.Revoke();
        await assignments.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Матч удалён — его назначения больше не действуют. Отзыв, а не удаление: история
    /// назначений сохраняется так же, как при обычном отзыве.
    /// </summary>
    public async Task RevokeMatchAssignmentsAsync(
        Guid tenantId,
        Guid matchId,
        CancellationToken cancellationToken = default)
    {
        var tenantAssignments = await assignments.GetActiveByTenantAsync(tenantId, cancellationToken);
        var matchAssignments = tenantAssignments
            .Where(assignment => assignment.ScopeType == RoleScopeType.Match && assignment.ScopeId == matchId)
            .ToList();

        if (matchAssignments.Count == 0)
            return;

        // GetActiveByTenantAsync читает без отслеживания — для изменения берём каждое назначение отдельно.
        foreach (var item in matchAssignments)
        {
            var assignment = await assignments.GetByIdAsync(item.Id, cancellationToken);
            assignment?.Revoke();
        }

        await assignments.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AssignmentSummaryDto>> ListAssignmentsAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var tenantAssignments = await assignments.GetActiveByTenantAsync(tenantId, cancellationToken);
        if (tenantAssignments.Count == 0)
            return [];

        var userIds = tenantAssignments.Select(a => a.UserId).Distinct().ToList();
        var userList = await users.GetByIdsAsync(userIds, cancellationToken);
        var usersById = userList.ToDictionary(user => user.Id);

        return tenantAssignments
            .Select(assignment => new AssignmentSummaryDto(
                assignment.Id,
                assignment.UserId,
                usersById.TryGetValue(assignment.UserId, out var user) ? user.Login : string.Empty,
                user?.DisplayName ?? string.Empty,
                assignment.Role,
                assignment.ScopeType,
                assignment.ScopeId,
                assignment.GrantedAtUtc))
            .OrderBy(assignment => assignment.ScopeType)
            .ThenBy(assignment => assignment.UserDisplayName)
            .ToList();
    }
}
