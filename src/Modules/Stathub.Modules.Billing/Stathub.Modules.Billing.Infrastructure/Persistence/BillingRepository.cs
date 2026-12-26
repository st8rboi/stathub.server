using Microsoft.EntityFrameworkCore;
using Stathub.Modules.Billing.Application;
using Stathub.Modules.Billing.Domain;

namespace Stathub.Modules.Billing.Infrastructure.Persistence;

internal sealed class BillingRepository(BillingDbContext db) : IBillingRepository
{
    private IQueryable<Subscription> ForTenant(Guid tenantId) =>
        db.Subscriptions.AsNoTracking().Where(s => s.TenantId == tenantId).OrderByDescending(s => s.Id);

    public Task<Subscription?> LatestAsync(Guid tenantId, CancellationToken cancellationToken) =>
        ForTenant(tenantId).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> LatestForAllAsync(CancellationToken cancellationToken) =>
        await db.Subscriptions.AsNoTracking().GroupBy(s => s.TenantId)
            .Select(g => g.OrderByDescending(s => s.Id).First()).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> HistoryAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await ForTenant(tenantId).ToListAsync(cancellationToken);

    public async Task AppendAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync(cancellationToken);
    }
}
