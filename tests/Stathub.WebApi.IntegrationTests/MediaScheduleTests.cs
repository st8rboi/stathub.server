using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Stathub.WebApi.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class MediaScheduleTests(StathubApiFactory factory)
{
    [Fact]
    public async Task BroadcastKeys_ArePrivateAndScopedToTournamentAndMatch()
    {
        var owner = await factory.CreateOrganizerAsync();
        var outsider = await factory.CreateOrganizerAsync();
        var tournament = await owner.CreateTournamentAsync();
        var stageId = await owner.CreateStageAsync(tournament);
        var homeTeamId = await owner.CreateTeamAsync();
        var awayTeamId = await owner.CreateTeamAsync();
        await owner.RegisterTeamAsync(stageId, homeTeamId);
        await owner.RegisterTeamAsync(stageId, awayTeamId);
        var matchId = await (await owner.Client.PostAsJsonAsync("/matches", new
        {
            stageId, homeTeamId, awayTeamId, startTimeUtc = new DateTime(2026, 5, 9, 20, 0, 0, DateTimeKind.Utc)
        })).ReadIdAsync();
        var root = $"/tournaments/{tournament}/media/broadcasts";
        var list = $"{root}?from=2026-05-09T19:00:00Z&before=2026-05-10T19:00:00Z";
        var url = $"{root}/{matchId}/key";
        var key = new { key = "test-prism-secret" };

        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.PutAsJsonAsync(url, key)).StatusCode);
        using var admin = await factory.CreateSuperAdminAsync();
        var profile = await owner.Client.GetFromJsonAsync<JsonElement>("/auth/me");
        var subscription = $"/platform/organizations/{profile.GetProperty("tenantId").GetGuid()}/subscription";
        (await admin.PutAsJsonAsync(subscription,
            new { plan = "Premium", expiresAtUtc = DateTime.UtcNow.AddMonths(1) })).EnsureSuccessStatusCode();

        var other = await owner.CreateTournamentAsync();
        var wrongMatch = $"/tournaments/{other}/media/broadcasts/{matchId}/key";
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.PutAsJsonAsync(wrongMatch, key)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.PutAsJsonAsync(url, new { key = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.PutAsJsonAsync(url, new { key = "rtmp://host/live" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.Client.PutAsJsonAsync(url, key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.Client.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.Client.PutAsJsonAsync(url, key)).StatusCode);
        using var staff = await owner.CreateStaffAsync("Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PutAsJsonAsync(url, key)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.DeleteAsync(url)).StatusCode);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);

        var matches = await owner.Client.GetFromJsonAsync<JsonElement>(list);
        var row = Assert.Single(matches.EnumerateArray());
        Assert.Equal(matchId, row.GetProperty("matchId").GetGuid());
        Assert.True(row.GetProperty("hasKey").GetBoolean());
        Assert.True(row.GetProperty("number").GetInt32() > 0);
        Assert.DoesNotContain(key.key, row.GetRawText());
        Assert.False(row.TryGetProperty("key", out _));
        using var response = await owner.Client.GetAsync(url);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(key.key, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString());

        (await owner.Client.PutAsJsonAsync(url, new { key = " replacement " })).EnsureSuccessStatusCode();
        Assert.Equal("replacement", (await owner.Client.GetFromJsonAsync<JsonElement>(url)).GetProperty("key").GetString());
        (await owner.Client.DeleteAsync(url)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync(url)).StatusCode);
        Assert.False((await owner.Client.GetFromJsonAsync<JsonElement>(list))[0].GetProperty("hasKey").GetBoolean());
    }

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
