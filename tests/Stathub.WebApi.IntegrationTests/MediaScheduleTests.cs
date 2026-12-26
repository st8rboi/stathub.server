using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Stathub.WebApi.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class MediaScheduleTests(StathubApiFactory factory)
{
    [Fact]
    public async Task Schedule_UsesLocalDateAndOnlyOwnerCanReadIt()
    {
        var organizer = await factory.CreateOrganizerAsync();
        var outsider = await factory.CreateOrganizerAsync();
        var tournamentId = await organizer.CreateTournamentAsync();
        var stageId = await organizer.CreateStageAsync(tournamentId);
        var homeId = await organizer.CreateTeamAsync();
        var awayId = await organizer.CreateTeamAsync();
        await organizer.RegisterTeamAsync(stageId, homeId);
        await organizer.RegisterTeamAsync(stageId, awayId);

        var matchId = await CreateMatchAsync(new DateTime(2026, 5, 9, 20, 0, 0, DateTimeKind.Utc));
        await CreateMatchAsync(new DateTime(2026, 5, 10, 19, 0, 0, DateTimeKind.Utc));

        var timeZone = OperatingSystem.IsWindows() ? "Ekaterinburg Standard Time" : "Asia/Yekaterinburg";
        var url = $"/tournaments/{tournamentId}/media/schedule" +
            $"?from=2026-05-10&through=2026-05-10&timeZone={Uri.EscapeDataString(timeZone)}&roundNumber=2";

        using var forbidden = await outsider.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);

        (await organizer.Client.PostAsync($"/leagues/{organizer.LeagueId}/publish", null)).EnsureSuccessStatusCode();
        using var viewer = factory.CreateClient();
        var publicUrl = $"/public/matches/{matchId}";
        var page = await viewer.GetFromJsonAsync<JsonElement>(publicUrl);
        var number = page.GetProperty("match").GetProperty("number").GetInt32();
        var overlay = $"/public/matches/by-number/{number}";
        var legacy = $"{publicUrl}/overlay";
        async Task AssertLockedAsync()
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await organizer.Client.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(overlay)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(legacy)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(publicUrl)).StatusCode);
        }

        await AssertLockedAsync();
        await factory.EnableProAsync(organizer);
        await AssertLockedAsync();
        using var admin = await factory.CreateSuperAdminAsync();
        var profile = await organizer.Client.GetFromJsonAsync<JsonElement>("/auth/me");
        var subscription = $"/platform/organizations/{profile.GetProperty("tenantId").GetGuid()}/subscription";
        (await admin.PutAsJsonAsync(subscription,
            new { plan = "Premium", expiresAtUtc = DateTime.UtcNow.AddMonths(1) })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(overlay)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(legacy)).StatusCode);
        var post = await organizer.Client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(2, post.GetProperty("roundNumber").GetInt32());
        var division = Assert.Single(post.GetProperty("divisions").EnumerateArray());
        var match = Assert.Single(division.GetProperty("matches").EnumerateArray());
        Assert.Equal(matchId, match.GetProperty("matchId").GetGuid());
        var startsAt = match.GetProperty("startsAt").GetDateTimeOffset();
        Assert.Equal(new DateTime(2026, 5, 10, 1, 0, 0), startsAt.DateTime);
        Assert.Equal(TimeSpan.FromHours(5), startsAt.Offset);
        Assert.False(string.IsNullOrWhiteSpace(match.GetProperty("home").GetProperty("name").GetString()));

        (await admin.PutAsJsonAsync(subscription, new { plan = "Start" })).EnsureSuccessStatusCode();
        await AssertLockedAsync();

        async Task<Guid> CreateMatchAsync(DateTime startTimeUtc) =>
            await (await organizer.Client.PostAsJsonAsync("/matches", new
            {
                stageId,
                homeTeamId = homeId,
                awayTeamId = awayId,
                startTimeUtc
            })).ReadIdAsync();
    }
}
