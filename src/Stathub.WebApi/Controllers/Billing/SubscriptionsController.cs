using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stathub.Modules.Billing.Application;
using Stathub.Modules.Identity.Application.Interfaces;
using Stathub.Modules.Leagues.Application;
using Stathub.WebApi.Infrastructure.Auth;

namespace Stathub.WebApi.Controllers.Billing;

[ApiController]
[Route("subscriptions")]
public sealed class SubscriptionsController(
    ISubscriptionAccess access, LeagueService leagues, ICurrentUser user) : ControllerBase
{
    [HttpGet("plans")]
    [Authorize]
    public IActionResult Plans() => Ok(SubscriptionService.Plans);

    [HttpGet("current")]
    [Authorize(Policy = AuthPolicies.Organizer)]
    public async Task<IActionResult> Current(CancellationToken cancellationToken) =>
        Ok(new
        {
            Subscription = await access.GetAsync(user.TenantId, cancellationToken),
            ActiveLeagues = await leagues.CountActiveAsync(user.TenantId, cancellationToken)
        });
}
