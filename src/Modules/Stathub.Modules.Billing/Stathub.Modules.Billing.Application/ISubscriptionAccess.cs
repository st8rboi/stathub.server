using Stathub.Modules.Billing.Domain;

namespace Stathub.Modules.Billing.Application;

public sealed record SubscriptionDto(
    Guid TenantId, Plan AssignedPlan, Plan EffectivePlan, DateTime? ExpiresAtUtc,
    DateTime? GraceEndsAtUtc, bool InGracePeriod, int? ActiveLeagueLimit, bool CanManageFinance,
    int? StaffLimit, bool CanAppointAdmins, bool CanExportStatistics, bool CanUseMedia);

public interface ISubscriptionAccess
{
    Task<SubscriptionDto> GetAsync(Guid tenantId, CancellationToken cancellationToken);
}

public interface IBillingRepository
{
    Task<Subscription?> LatestAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> LatestForAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> HistoryAsync(Guid tenantId, CancellationToken cancellationToken);
    Task AppendAsync(Subscription subscription, CancellationToken cancellationToken);
}
