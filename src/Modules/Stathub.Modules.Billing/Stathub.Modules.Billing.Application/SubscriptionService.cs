using Stathub.Modules.Billing.Domain;

namespace Stathub.Modules.Billing.Application;

public sealed class SubscriptionService(IBillingRepository repository, TimeProvider clock) : ISubscriptionAccess
{
    public static IReadOnlyList<PlanLimits> Plans => Enum.GetValues<Plan>().Select(PlanLimits.For).ToArray();

    public async Task<SubscriptionDto> GetAsync(Guid tenantId, CancellationToken cancellationToken) =>
        Describe(tenantId, await repository.LatestAsync(tenantId, cancellationToken), clock.GetUtcNow().UtcDateTime);

    public async Task<IReadOnlyDictionary<Guid, SubscriptionDto>> ListAsync(
        IEnumerable<Guid> tenantIds, CancellationToken cancellationToken)
    {
        var latest = (await repository.LatestForAllAsync(cancellationToken)).ToDictionary(s => s.TenantId);
        var now = clock.GetUtcNow().UtcDateTime;
        return tenantIds.ToDictionary(id => id, id => Describe(id, latest.GetValueOrDefault(id), now));
    }

    public Task<IReadOnlyList<Subscription>> HistoryAsync(Guid tenantId, CancellationToken cancellationToken) =>
        repository.HistoryAsync(tenantId, cancellationToken);

    public async Task<SubscriptionDto> AssignAsync(
        Guid tenantId, Plan plan, DateTime? expiresAtUtc, Guid actorId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var subscription = Subscription.Assign(tenantId, plan, expiresAtUtc, actorId, now);
        await repository.AppendAsync(subscription, cancellationToken);
        return Describe(tenantId, subscription, now);
    }

    private static SubscriptionDto Describe(Guid tenantId, Subscription? latest, DateTime now)
    {
        // Отсутствие назначений у новой или существующей организации означает бесплатный Start.
        var limits = PlanLimits.For(latest?.EffectivePlan(now) ?? Plan.Start);
        return new SubscriptionDto(tenantId, latest?.Plan ?? Plan.Start, limits.Plan, latest?.ExpiresAtUtc,
            latest?.GraceEndsAtUtc, latest?.ExpiresAtUtc <= now && now < latest?.GraceEndsAtUtc,
            limits.ActiveLeagueLimit, limits.CanManageFinance,
            limits.StaffLimit, limits.CanAppointAdmins, limits.CanExportStatistics, limits.CanUseMedia);
    }
}
