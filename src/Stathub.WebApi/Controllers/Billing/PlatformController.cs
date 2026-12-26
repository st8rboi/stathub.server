using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stathub.Modules.Billing.Application;
using Stathub.Modules.Billing.Domain;
using Stathub.Modules.Identity.Application;
using Stathub.Modules.Identity.Application.Interfaces;
using Stathub.WebApi.Infrastructure.Auth;

namespace Stathub.WebApi.Controllers.Billing;

public sealed record AssignSubscriptionRequest(
    [property: System.Text.Json.Serialization.JsonRequired] Plan Plan, DateTime? ExpiresAtUtc);

[ApiController]
[Route("platform")]
[Authorize(Policy = AuthPolicies.SuperAdmin)]
public sealed class PlatformController(
    AccountService accounts, SubscriptionService subscriptions, ICurrentUser user) : ControllerBase
{
    [HttpGet("organizations")]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var organizations = await accounts.ListOrganizationsAsync(cancellationToken);
        var plans = await subscriptions.ListAsync(organizations.Select(o => o.Id), cancellationToken);
        return Ok(organizations.Select(o => new { o.Id, o.Name, o.Slug, o.Status, Subscription = plans[o.Id] }));
    }

    [HttpPut("organizations/{tenantId:guid}/subscription")]
    public async Task<ActionResult<SubscriptionDto>> Assign(
        Guid tenantId, AssignSubscriptionRequest request, CancellationToken cancellationToken)
    {
        await accounts.EnsureOrganizationAsync(tenantId, cancellationToken);
        return Ok(await subscriptions.AssignAsync(
            tenantId, request.Plan, request.ExpiresAtUtc, user.UserId, cancellationToken));
    }

    [HttpGet("organizations/{tenantId:guid}/subscription/history")]
    public async Task<IActionResult> History(Guid tenantId, CancellationToken cancellationToken)
    {
        await accounts.EnsureOrganizationAsync(tenantId, cancellationToken);
        return Ok(await subscriptions.HistoryAsync(tenantId, cancellationToken));
    }
}
