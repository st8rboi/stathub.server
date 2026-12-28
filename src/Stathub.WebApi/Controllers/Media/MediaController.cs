using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stathub.Infrastructure.Storage;
using Stathub.WebApi.Infrastructure.Uploads;
using Stathub.Modules.Identity.Domain.Enums;
using Stathub.Modules.Media.Application;
using Stathub.WebApi.Contracts.Media;
using Stathub.WebApi.Infrastructure.Auth;

namespace Stathub.WebApi.Controllers.Media;

[ApiController]
[Authorize(Policy = AuthPolicies.Organizer)]
[Route("tournaments/{tournamentId:guid}/media")]
public sealed class MediaController(
    TenantOwnershipGuard ownershipGuard,
    MediaBackgroundService backgrounds,
    ILogoStorage storage,
    ILogger<MediaController> logger,
    BroadcastService broadcasts,
    SchedulePostService schedulePostService) : ControllerBase
{
    [HttpGet("backgrounds")]
    public async Task<ActionResult<MediaBackgroundsDto>> GetBackgrounds(Guid tournamentId, CancellationToken ct)
    {
        var leagueId = await ownershipGuard.EnsureTournamentAsync(tournamentId, ct);
        return Ok(await backgrounds.GetAsync(tournamentId, leagueId, ct));
    }

    [HttpPost("backgrounds/{kind}")]
    [RequestSizeLimit(LogoFile.MaxRequestBytes)]
    public async Task<IActionResult> UploadBackground(Guid tournamentId, BackgroundKind kind, IFormFile file, CancellationToken ct)
    {
        var leagueId = await ownershipGuard.EnsureTournamentAsync(tournamentId, ct);
        await using var stream = file.OpenReadStream();
        var upload = await BackgroundFile.ValidateAsync(stream, file.ContentType, ct);
        var url = await backgrounds.ChangeAsync(tournamentId, leagueId, kind, new BackgroundFile(storage, logger), upload, ct);
        return Ok(new { url });
    }

    [HttpDelete("backgrounds/{kind}")]
    public async Task<IActionResult> DeleteBackground(Guid tournamentId, BackgroundKind kind, CancellationToken ct)
    {
        var leagueId = await ownershipGuard.EnsureTournamentAsync(tournamentId, ct);
        await backgrounds.ChangeAsync(tournamentId, leagueId, kind, new BackgroundFile(storage, logger), null, ct);
        return NoContent();
    }

    [Authorize(Roles = nameof(UserRole.Organizer))]
    [HttpGet("broadcasts")]
    public async Task<ActionResult<IReadOnlyList<BroadcastMatchDto>>> GetBroadcasts(
        Guid tournamentId,
        [FromQuery, Required] DateTimeOffset? from,
        [FromQuery, Required] DateTimeOffset? before,
        CancellationToken cancellationToken)
    {
        await ownershipGuard.EnsureTournamentAsync(tournamentId, cancellationToken);
        return Ok(await broadcasts.ListAsync(tournamentId, from.GetValueOrDefault(), before.GetValueOrDefault(), cancellationToken));
    }

    [Authorize(Roles = nameof(UserRole.Organizer))]
    [HttpGet("broadcasts/{matchId:guid}/key")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetBroadcastKey(Guid tournamentId, Guid matchId, CancellationToken cancellationToken)
    {
        await ownershipGuard.EnsureTournamentAsync(tournamentId, cancellationToken);
        return Ok(new { key = await broadcasts.GetKeyAsync(tournamentId, matchId, cancellationToken) });
    }

    [Authorize(Roles = nameof(UserRole.Organizer))]
    [HttpPut("broadcasts/{matchId:guid}/key")]
    public async Task<IActionResult> SaveBroadcastKey(
        Guid tournamentId, Guid matchId, SaveBroadcastKeyRequest request, CancellationToken cancellationToken)
    {
        await ownershipGuard.EnsureTournamentAsync(tournamentId, cancellationToken);
        await broadcasts.SaveKeyAsync(tournamentId, matchId, request.Key, cancellationToken);
        return NoContent();
    }

    [Authorize(Roles = nameof(UserRole.Organizer))]
    [HttpDelete("broadcasts/{matchId:guid}/key")]
    public async Task<IActionResult> DeleteBroadcastKey(Guid tournamentId, Guid matchId, CancellationToken cancellationToken)
    {
        await ownershipGuard.EnsureTournamentAsync(tournamentId, cancellationToken);
        await broadcasts.DeleteKeyAsync(tournamentId, matchId, cancellationToken);
        return NoContent();
    }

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
