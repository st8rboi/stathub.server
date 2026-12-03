using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stathub.Modules.Media.Application;
using Stathub.WebApi.Infrastructure.Auth;

namespace Stathub.WebApi.Controllers.Media;

[ApiController]
[Authorize(Policy = AuthPolicies.Organizer)]
[Route("tournaments/{tournamentId:guid}/media")]
public sealed class MediaController(
    TenantOwnershipGuard ownershipGuard,
    SchedulePostService schedulePostService) : ControllerBase
{
    [HttpGet("schedule")]
    public async Task<ActionResult<SchedulePostDto>> GetSchedule(
        Guid tournamentId,
        [FromQuery, Required] DateOnly? from,
        [FromQuery, Required] DateOnly? through,
        [FromQuery, Required] string timeZone,
        [FromQuery] int? roundNumber,
        CancellationToken cancellationToken)
    {
        await ownershipGuard.EnsureTournamentAsync(tournamentId, cancellationToken);
        return Ok(await schedulePostService.GetAsync(
            tournamentId, from.GetValueOrDefault(), through.GetValueOrDefault(), timeZone, roundNumber, cancellationToken));
    }
}
