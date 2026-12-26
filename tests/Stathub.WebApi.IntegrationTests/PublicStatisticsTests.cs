using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Stathub.WebApi.IntegrationTests;

/// <summary>
/// Статистика витрины на реальном объёме: в дивизионе легко больше 100 игроков с событиями,
/// а полный список отдаётся файлом .xlsx.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PublicStatisticsTests(StathubApiFactory factory)
{
    private const int PlayersPerTeam = 55;

    [Fact]
    public async Task DivisionWithMoreThan100Scorers_ReturnsStatistics_AndFullXlsx()
    {
        var (tournamentId, scorers) = await CreateScoringTournamentAsync();
        var anonymous = factory.CreateClient();

        var statistics = await anonymous.GetAsync($"/public/tournaments/{tournamentId}/statistics");
        Assert.Equal(HttpStatusCode.OK, statistics.StatusCode);

        using (var json = JsonDocument.Parse(await statistics.Content.ReadAsStringAsync()))
            Assert.Equal(scorers, json.RootElement.GetProperty("rows").GetArrayLength());

        var file = await anonymous.GetAsync($"/public/tournaments/{tournamentId}/statistics.xlsx");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            file.Content.Headers.ContentType?.MediaType);
        Assert.EndsWith(".xlsx", file.Content.Headers.ContentDisposition?.FileNameStar);

        await using var stream = await file.Content.ReadAsStreamAsync();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("xl/workbook.xml"));

        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheet = await reader.ReadToEndAsync();

        // Все бомбардиры в файле, без ссылок на фото и логотипы.
        Assert.Contains($"Scorer {scorers - 1}", sheet);
        Assert.DoesNotContain("/uploads/", sheet);
    }

    [Fact]
    public async Task RoundFilter_UsesCalendarDates_AndLimitsStatisticsAndXlsx()
    {
        var organizer = await factory.CreateOrganizerAsync();
        var tournament = await organizer.CreateTournamentAsync();
        var stage = await organizer.CreateStageAsync(tournament);
        (await organizer.Client.PostAsync($"/leagues/{organizer.LeagueId}/publish", null)).EnsureSuccessStatusCode();

        var home = await organizer.CreateTeamAsync();
        var away = await organizer.CreateTeamAsync();
        await organizer.RegisterTeamAsync(stage, home);
        await organizer.RegisterTeamAsync(stage, away);

        var firstScorer = await (await organizer.Client.PostAsJsonAsync("/players", new { fullName = "First Scorer" })).ReadIdAsync();
        var secondScorer = await (await organizer.Client.PostAsJsonAsync("/players", new { fullName = "Second Scorer" })).ReadIdAsync();
        await organizer.RegisterPlayerAsync(home, firstScorer);
        await organizer.RegisterPlayerAsync(away, secondScorer);

        foreach (var (startTimeUtc, team, scorer) in new[]
        {
            ("2026-05-09T22:00:00Z", home, firstScorer),
            ("2026-05-12T01:00:00Z", home, firstScorer),
            ("2026-05-14T21:00:00Z", away, secondScorer)
        })
        {
            var match = await (await organizer.Client.PostAsJsonAsync("/matches", new
            {
                stageId = stage,
                homeTeamId = home,
                awayTeamId = away,
                startTimeUtc
            })).ReadIdAsync();

            var now = DateTime.UtcNow.AddMinutes(-2);
            var appended = await organizer.Client.PostAsJsonAsync($"/matches/{match}/events", new
            {
                events = new[]
                {
                    Event("MatchStarted", null, null, now, 1),
                    Event("Goal", team, scorer, now.AddSeconds(1), 2)
                }
            });
            appended.EnsureSuccessStatusCode();
        }

        using var anonymous = factory.CreateClient();
        var statisticsUrl = $"/public/tournaments/{tournament}/statistics";
        const string timeZone = "timeZone=Asia%2FYekaterinburg";
        var overall = await anonymous.GetFromJsonAsync<JsonElement>($"{statisticsUrl}?{timeZone}");
        Assert.Equal(2, overall.GetProperty("rows").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, overall.GetProperty("selectedRound").ValueKind);

        var rounds = overall.GetProperty("rounds");
        Assert.Equal(2, rounds.GetArrayLength());
        Assert.Equal("2026-05-10", rounds[0].GetProperty("firstDay").GetString());
        Assert.Equal("2026-05-12", rounds[0].GetProperty("lastDay").GetString());
        Assert.Equal("2026-05-15", rounds[1].GetProperty("firstDay").GetString());

        var roundKey = rounds[0].GetProperty("key").GetString()!;
        var filter = $"round={Uri.EscapeDataString(roundKey)}&{timeZone}";
        var filtered = await anonymous.GetFromJsonAsync<JsonElement>($"{statisticsUrl}?{filter}");
        Assert.Equal(roundKey, filtered.GetProperty("selectedRound").GetProperty("key").GetString());
        var row = Assert.Single(filtered.GetProperty("rows").EnumerateArray());
        Assert.Equal(firstScorer, row.GetProperty("playerId").GetGuid());
        Assert.Equal(2, row.GetProperty("goals").GetInt32());
        Assert.Equal(2, row.GetProperty("matches").GetInt32());

        var secondRoundKey = Uri.EscapeDataString(rounds[1].GetProperty("key").GetString()!);
        var secondRound = await anonymous.GetFromJsonAsync<JsonElement>($"{statisticsUrl}?round={secondRoundKey}&{timeZone}");
        Assert.Equal(secondScorer, Assert.Single(secondRound.GetProperty("rows").EnumerateArray()).GetProperty("playerId").GetGuid());

        Assert.False(overall.GetProperty("canExportStatistics").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"{statisticsUrl}.xlsx?{filter}")).StatusCode);
        await factory.EnableProAsync(organizer);
        var after = await anonymous.GetFromJsonAsync<JsonElement>(statisticsUrl);
        Assert.True(after.GetProperty("canExportStatistics").GetBoolean());
        using var file = await anonymous.GetAsync($"{statisticsUrl}.xlsx?{filter}");
        file.EnsureSuccessStatusCode();
        await using var stream = await file.Content.ReadAsStreamAsync();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheet = await reader.ReadToEndAsync();
        Assert.Contains("1 тур", sheet);
        Assert.Contains("First Scorer", sheet);
        Assert.DoesNotContain("Second Scorer", sheet);

        using var unknownRound = await anonymous.GetAsync($"{statisticsUrl}?round=unknown&{timeZone}");
        Assert.Equal(HttpStatusCode.NotFound, unknownRound.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssignedKeeperGetsOpponentXgMinusFinalScore(bool assignAfterFinish)
    {
        var organizer = await factory.CreateOrganizerAsync();
        var tournament = await organizer.CreateTournamentAsync();
        var stage = await organizer.CreateStageAsync(tournament);
        (await organizer.Client.PostAsync($"/leagues/{organizer.LeagueId}/publish", null)).EnsureSuccessStatusCode();
        var home = await organizer.CreateTeamAsync();
        var away = await organizer.CreateTeamAsync();
        var entry = await organizer.RegisterTeamAsync(stage, home);
        await organizer.RegisterTeamAsync(stage, away);
        var keeper = await (await organizer.Client.PostAsJsonAsync("/players", new { fullName = "Иванов" })).ReadIdAsync();
        (await organizer.Client.PostAsJsonAsync($"/divisions/{organizer.GetDivisionId(stage)}/teams/{entry}/players",
            new { playerId = keeper })).EnsureSuccessStatusCode();

        var match = await organizer.CreateMatchAsync(stage, home, away);
        var now = DateTime.UtcNow.AddMinutes(-2);
        var events = new List<object>();
        if (!assignAfterFinish)
            events.Add(Event("GoalkeeperAssigned", home, keeper, now, 1));

        events.AddRange([
            Event("MatchStarted", null, null, now, 2),
            new { id = Guid.NewGuid(), type = "Shot", teamId = away, expectedGoals = 0.65m,
                clientTimestampUtc = now.AddSeconds(1), sequenceNumber = 3 },
            Event("Goal", away, null, now.AddSeconds(2), 4),
            Event("MatchFinished", null, null, now.AddSeconds(3), 5)]);
        (await organizer.Client.PostAsJsonAsync($"/matches/{match}/events", new { events })).EnsureSuccessStatusCode();

        var anonymous = factory.CreateClient();
        var statisticsUrl = $"/public/tournaments/{tournament}/statistics";
        if (assignAfterFinish)
        {
            var before = await anonymous.GetFromJsonAsync<JsonElement>(statisticsUrl);
            Assert.DoesNotContain(before.GetProperty("rows").EnumerateArray(),
                row => row.GetProperty("playerId").GetGuid() == keeper);

            var correction = await organizer.Client.PostAsJsonAsync($"/matches/{match}/events", new
            {
                events = new[] { Event("GoalkeeperAssigned", home, keeper, DateTime.UtcNow, 6) }
            });
            correction.EnsureSuccessStatusCode();
            var result = await correction.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Empty(result.GetProperty("rejectedEvents").EnumerateArray());
            Assert.Equal("Finished", result.GetProperty("state").GetProperty("match").GetProperty("status").GetString());
        }

        var json = await anonymous.GetFromJsonAsync<JsonElement>(statisticsUrl);
        var row = Assert.Single(json.GetProperty("rows").EnumerateArray());
        Assert.Equal(keeper, row.GetProperty("playerId").GetGuid());
        Assert.Equal(-0.35m, row.GetProperty("preventedGoals").GetDecimal());
    }

    private async Task<(Guid TournamentId, int Scorers)> CreateScoringTournamentAsync()
    {
        var organizer = await factory.CreateOrganizerAsync();
        await factory.EnableProAsync(organizer);
        var tournamentId = await organizer.CreateTournamentAsync();
        var stageId = await organizer.CreateStageAsync(tournamentId);
        var divisionId = organizer.GetDivisionId(stageId);

        (await organizer.Client.PostAsync($"/leagues/{organizer.LeagueId}/publish", null)).EnsureSuccessStatusCode();

        var homeTeamId = await organizer.CreateTeamAsync();
        var awayTeamId = await organizer.CreateTeamAsync();
        var homeEntryId = await organizer.RegisterTeamAsync(stageId, homeTeamId);
        var awayEntryId = await organizer.RegisterTeamAsync(stageId, awayTeamId);

        var goals = new List<object>();
        var now = DateTime.UtcNow;
        var sequence = 1L;
        goals.Add(Event("MatchStarted", null, null, now.AddMinutes(-60), sequence++));

        var index = 0;
        foreach (var (teamId, entryId) in new[] { (homeTeamId, homeEntryId), (awayTeamId, awayEntryId) })
        {
            for (var number = 0; number < PlayersPerTeam; number++, index++)
            {
                var playerId = await (await organizer.Client.PostAsJsonAsync(
                    "/players",
                    new { fullName = $"Scorer {index}" })).ReadIdAsync();

                (await organizer.Client.PostAsJsonAsync(
                    $"/divisions/{divisionId}/teams/{entryId}/players",
                    new { playerId })).EnsureSuccessStatusCode();

                goals.Add(Event("Goal", teamId, playerId, now.AddMinutes(-59).AddSeconds(index), sequence++));
            }
        }

        var matchId = await organizer.CreateMatchAsync(stageId, homeTeamId, awayTeamId);
        var appended = await organizer.Client.PostAsJsonAsync($"/matches/{matchId}/events", new { events = goals });
        appended.EnsureSuccessStatusCode();

        return (tournamentId, index);
    }

    private static object Event(string type, Guid? teamId, Guid? playerId, DateTime at, long sequence) => new
    {
        id = Guid.NewGuid(),
        type,
        teamId,
        playerId,
        relatedPlayerId = (Guid?)null,
        targetEventId = (Guid?)null,
        reason = (string?)null,
        clientTimestampUtc = at,
        sequenceNumber = sequence
    };
}
