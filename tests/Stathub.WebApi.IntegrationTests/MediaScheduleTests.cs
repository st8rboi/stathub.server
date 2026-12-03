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

        var post = await organizer.Client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(2, post.GetProperty("roundNumber").GetInt32());
        var division = Assert.Single(post.GetProperty("divisions").EnumerateArray());
        var match = Assert.Single(division.GetProperty("matches").EnumerateArray());
        Assert.Equal(matchId, match.GetProperty("matchId").GetGuid());
        var startsAt = match.GetProperty("startsAt").GetDateTimeOffset();
        Assert.Equal(new DateTime(2026, 5, 10, 1, 0, 0), startsAt.DateTime);
        Assert.Equal(TimeSpan.FromHours(5), startsAt.Offset);
        Assert.False(string.IsNullOrWhiteSpace(match.GetProperty("home").GetProperty("name").GetString()));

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
