using Stathub.Modules.Billing.Application;
using Stathub.Modules.Finance.Application;
using Stathub.Modules.Identity.Application.Interfaces;
using Stathub.Modules.Leagues.Application.Interfaces;

namespace Stathub.WebApi.Infrastructure.Auth;

internal sealed class SubscriptionAccessAdapter(ISubscriptionAccess access, ICurrentUser user)
    : ILeagueLimitProvider, IFinanceAccess
{
    public async Task<int?> GetActiveLeagueLimitAsync(Guid organizerId, CancellationToken cancellationToken) =>
        (await access.GetAsync(organizerId, cancellationToken)).ActiveLeagueLimit;

    public async Task<bool> CanManageAsync(CancellationToken cancellationToken) =>
        (await access.GetAsync(user.TenantId, cancellationToken)).CanManageFinance;
}
