using Stathub.Modules.Billing.Application;
using Stathub.Modules.Finance.Application;
using Stathub.Modules.Identity.Application.Interfaces;
using Stathub.Modules.Leagues.Application.Interfaces;
using Stathub.Modules.Media.Application;

namespace Stathub.WebApi.Infrastructure.Auth;

internal sealed class SubscriptionAccessAdapter(ISubscriptionAccess access, ICurrentUser user)
    : ILeagueLimitProvider, IFinanceAccess, IMediaAccess, IStaffLimitProvider
{
    public async Task<bool> CanUseMediaAsync(CancellationToken cancellationToken) =>
        (await access.GetAsync(user.TenantId, cancellationToken)).CanUseMedia;

    public async Task<StaffLimits> GetStaffLimitsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var plan = await access.GetAsync(tenantId, cancellationToken);
        return new StaffLimits(plan.StaffLimit, plan.CanAppointAdmins);
    }

    public async Task<int?> GetActiveLeagueLimitAsync(Guid organizerId, CancellationToken cancellationToken) =>
        (await access.GetAsync(organizerId, cancellationToken)).ActiveLeagueLimit;

    public async Task<bool> CanManageAsync(CancellationToken cancellationToken) =>
        (await access.GetAsync(user.TenantId, cancellationToken)).CanManageFinance;
}
