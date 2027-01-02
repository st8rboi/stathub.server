using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Stathub.WebApi.IntegrationTests;

/// <summary>Права судьи и изоляция организаций на маршрутах, где Id приходит из URL или тела запроса.</summary>
[Collection(ApiCollection.Name)]
public sealed class AccessControlTests(StathubApiFactory factory)
{
    [Fact]
    public async Task Career_ShowsAssignmentsAcrossLeagues()
    {
        var first = await CreateScenarioAsync();
        var second = await CreateScenarioAsync();
        var id = await (await first.Referee.GetAsync("/auth/me")).ReadStringAsync("id");
        var client = second.Organizer.Client;
        (await client.PostAsync($"/accounts/referees/{id}", null)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/accounts/assignments", new
        {
            userId = id, role = "Referee", scopeType = "Match", scopeId = second.MatchId
        })).EnsureSuccessStatusCode();
        var calendar = await first.Referee.GetFromJsonAsync<JsonElement[]>("/referee/matches");
        Assert.Equal(2, calendar!.Length);
        Assert.Contains(calendar, item => item.GetProperty("id").GetGuid() == second.MatchId
            && !string.IsNullOrWhiteSpace(item.GetProperty("leagueName").GetString()));
        (await first.Referee.GetAsync($"/matches/{second.MatchId}/state")).EnsureSuccessStatusCode();
        var career = await client.GetFromJsonAsync<JsonElement[]>($"/accounts/referees/{id}/career");
        Assert.Equal(2, career!.Length);
        Assert.All(career, league => Assert.Equal(1, league.GetProperty("count").GetInt32()));
    }

    [Fact]
    public async Task RefereeDirectory_ReusesAccountAndDetectsNamesakes()
    {
        var first = await factory.CreateOrganizerAsync();
        var second = await factory.CreateOrganizerAsync();
        var login = $"ref-{Guid.NewGuid():N}";
        var password = StathubApiFactory.Password;
        var id = await (await first.Client.PostAsJsonAsync("/accounts/users", new
        {
            login, password, role = "Referee", displayName = $"Семён {login}"
        })).ReadIdAsync();
        var duplicate = await second.Client.PostAsJsonAsync("/accounts/users", new
        {
            login = login + "b", password, role = "Referee", displayName = $"{login}   СЕМЕН"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var path = $"/accounts/referees/{id}";
        Assert.Equal(HttpStatusCode.NoContent, (await second.Client.PostAsync(path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await second.Client.PostAsync(path, null)).StatusCode);
        var rows = await second.Client.GetFromJsonAsync<JsonElement[]>("/accounts/referees");
        var row = Assert.Single(rows!, r => r.GetProperty("id").GetGuid() == id);
        Assert.True(row.GetProperty("member").GetBoolean());
        Assert.Equal(2, row.GetProperty("organizations").GetArrayLength());
        Assert.False(row.TryGetProperty("email", out _));
        using var referee = await factory.LoginAsync(login);
        Assert.Equal(HttpStatusCode.Forbidden, (await referee.GetAsync("/accounts/referees")).StatusCode);
    }

    [Fact]
    public async Task Unpublish_OnlyOwnerCanHideLeagueAndRepublishSameMatch()
    {
        var scenario = await CreateScenarioAsync();
        var owner = scenario.Organizer.Client;
        var stranger = await factory.CreateOrganizerAsync();
        using var visitor = factory.CreateClient();
        var league = $"/leagues/{scenario.Organizer.LeagueId}";
        var match = $"/public/matches/{scenario.MatchId}";
        var slug = await (await owner.GetAsync(league)).ReadStringAsync("slug");
        var page = $"/public/leagues/{slug}";

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"{league}/publish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scenario.Referee.PostAsync($"{league}/unpublish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PostAsync($"{league}/unpublish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync(match)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"{league}/unpublish", null)).StatusCode);
        Assert.Equal("Draft", await (await owner.GetAsync(league)).ReadStringAsync("status"));
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync($"{league}/unpublish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(match)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"{league}/publish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync(match)).StatusCode);
    }

    [Fact]
    public async Task Referee_CannotCreateMatch_EvenOnOwnStage()
    {
        var scenario = await CreateScenarioAsync();

        var response = await scenario.Referee.PostAsJsonAsync("/matches", new
        {
            stageId = scenario.StageId,
            homeTeamId = scenario.HomeTeamId,
            awayTeamId = scenario.AwayTeamId,
            startTimeUtc = "2026-05-11T12:00:00Z"
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Referee_CannotCreateMatch_OnOtherTenantStage()
    {
        var scenario = await CreateScenarioAsync();
        var stranger = await CreateScenarioAsync();

        var response = await scenario.Referee.PostAsJsonAsync("/matches", new
        {
            stageId = stranger.StageId,
            homeTeamId = stranger.HomeTeamId,
            awayTeamId = stranger.AwayTeamId,
            startTimeUtc = "2026-05-11T12:00:00Z"
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Organizer_CreatesMatch_OnOwnStage_ButNotOnOtherTenantStage()
    {
        var scenario = await CreateScenarioAsync();
        var stranger = await CreateScenarioAsync();

        var own = await scenario.Organizer.Client.PostAsJsonAsync("/matches", new
        {
            stageId = scenario.StageId,
            homeTeamId = scenario.HomeTeamId,
            awayTeamId = scenario.AwayTeamId,
            startTimeUtc = "2026-05-11T12:00:00Z"
        });

        var foreign = await scenario.Organizer.Client.PostAsJsonAsync("/matches", new
        {
            stageId = stranger.StageId,
            homeTeamId = stranger.HomeTeamId,
            awayTeamId = stranger.AwayTeamId,
            startTimeUtc = "2026-05-11T12:00:00Z"
        });

        Assert.Equal(HttpStatusCode.Created, own.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task Referee_ReadsRoster_ButCannotChangeIt()
    {
        var scenario = await CreateScenarioAsync();
        var playerId = await scenario.Organizer.CreatePlayerAsync();
        var newTeamId = await scenario.Organizer.CreateTeamAsync();
        var referee = scenario.Referee;
        // Читать состав можно и по этапу матча, и по дивизиону; менять — только по дивизиону.
        var stageRoute = $"/stages/{scenario.StageId}";
        var stage = $"/divisions/{scenario.Organizer.GetDivisionId(scenario.StageId)}";

        foreach (var route in new[] { stageRoute, stage })
        {
            Assert.Equal(HttpStatusCode.OK, (await referee.GetAsync($"{route}/teams")).StatusCode);
            Assert.Equal(
                HttpStatusCode.OK,
                (await referee.GetAsync($"{route}/teams/{scenario.HomeRegistrationId}")).StatusCode);
        }

        var writes = new[]
        {
            await referee.PostAsJsonAsync($"{stage}/teams", new { teamId = newTeamId }),
            await referee.PostAsJsonAsync(
                $"{stage}/teams/{scenario.HomeRegistrationId}/players",
                new { playerId }),
            await referee.PostAsync(
                $"{stage}/teams/{scenario.HomeRegistrationId}/players/{Guid.NewGuid()}/release",
                null),
            await referee.PostAsJsonAsync($"{stage}/transfers", new
            {
                playerId,
                fromTeamId = scenario.HomeTeamId,
                toTeamId = scenario.AwayTeamId
            }),
            await referee.PostAsync($"{stage}/teams/{scenario.HomeRegistrationId}/withdraw", null)
        };

        Assert.All(writes, response => Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode));
    }

    [Fact]
    public async Task Organizer_CannotChangeOtherTenantRoster()
    {
        var scenario = await CreateScenarioAsync();
        var stranger = await factory.CreateOrganizerAsync();

        var response = await stranger.Client.PostAsync(
            $"/divisions/{scenario.Organizer.GetDivisionId(scenario.StageId)}/teams/{scenario.HomeRegistrationId}/withdraw",
            null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Coach_CannotListStageMatches()
    {
        var scenario = await CreateScenarioAsync();
        var coach = await scenario.Organizer.CreateStaffAsync("Coach");

        var response = await coach.GetAsync($"/matches?stageId={scenario.StageId}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Referee_SeesOnlyAssignedMatches()
    {
        var scenario = await CreateScenarioAsync();
        await scenario.Organizer.CreateMatchAsync(scenario.StageId, scenario.HomeTeamId, scenario.AwayTeamId);

        var response = await scenario.Referee.GetAsync($"/matches?stageId={scenario.StageId}");
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var match = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(scenario.MatchId, match.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Organizer_CannotPayOrCancelOtherTenantCharge()
    {
        var scenario = await CreateScenarioAsync();
        var client = scenario.Organizer.Client;

        await factory.EnableProAsync(scenario.Organizer);
        (await client.PutAsJsonAsync($"/finance/tournaments/{scenario.TournamentId}/fee", new { amount = 1000 }))
            .EnsureSuccessStatusCode();

        await scenario.Organizer.CreateMatchAsync(scenario.StageId, scenario.HomeTeamId, scenario.AwayTeamId);

        var charges = await client.GetAsync($"/finance/stages/{scenario.StageId}/charges");
        charges.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await charges.Content.ReadAsStringAsync());
        var chargeId = document.RootElement[0].GetProperty("id").GetGuid();

        var stranger = await factory.CreateOrganizerAsync();

        var pay = await stranger.Client.PostAsJsonAsync($"/finance/charges/{chargeId}/pay", new { method = "Cash" });
        var cancel = await stranger.Client.PostAsJsonAsync($"/finance/charges/{chargeId}/cancel", new { comment = "x" });
        var ownCancel = await client.PostAsJsonAsync($"/finance/charges/{chargeId}/cancel", new { comment = "ok" });

        Assert.Equal(HttpStatusCode.NotFound, pay.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, ownCancel.StatusCode);
    }

    [Fact]
    public async Task Organizer_CannotLiftOtherTenantDisqualification()
    {
        var scenario = await CreateScenarioAsync();
        var playerId = await scenario.Organizer.CreatePlayerAsync();
        await scenario.Organizer.RegisterPlayerAsync(scenario.HomeTeamId, playerId);

        var disqualificationId = await (await scenario.Organizer.Client.PostAsJsonAsync(
            $"/discipline/tournaments/{scenario.TournamentId}",
            new { teamId = scenario.HomeTeamId, playerId, reason = "Red card", matchesBanned = 1 })).ReadIdAsync();

        var stranger = await factory.CreateOrganizerAsync();

        var foreign = await stranger.Client.PostAsJsonAsync(
            $"/discipline/disqualifications/{disqualificationId}/lift",
            new { comment = "x" });

        var own = await scenario.Organizer.Client.PostAsJsonAsync(
            $"/discipline/disqualifications/{disqualificationId}/lift",
            new { comment = "ok" });

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
    }

    [Fact]
    public async Task Admin_CannotGrantTenantWideRole_ThroughAssignments()
    {
        var scenario = await CreateScenarioAsync();
        await factory.EnableProAsync(scenario.Organizer);
        var admin = await scenario.Organizer.CreateStaffAsync("Admin");
        var adminId = await (await admin.GetAsync("/auth/me")).ReadStringAsync("id");

        // Назначение со скоупом Tenant сделало бы администратора организатором.
        var asOrganizer = await admin.PostAsJsonAsync("/accounts/assignments", new
        {
            userId = adminId,
            role = "Organizer",
            scopeType = "Tenant"
        });

        var tenantWide = await admin.PostAsJsonAsync("/accounts/assignments", new
        {
            userId = adminId,
            role = "Admin",
            scopeType = "Tenant"
        });

        Assert.Equal(HttpStatusCode.BadRequest, asOrganizer.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tenantWide.StatusCode);
        Assert.Equal("Admin", await (await admin.GetAsync("/auth/me")).ReadStringAsync("role"));
    }

    [Fact]
    public async Task RepeatedMatchAssignment_ReturnsSameAssignment()
    {
        var scenario = await CreateScenarioAsync();
        var refereeId = await (await scenario.Referee.GetAsync("/auth/me")).ReadStringAsync("id");

        var body = new
        {
            userId = refereeId,
            role = "Referee",
            scopeType = "Match",
            scopeId = scenario.MatchId
        };

        // Судья уже назначен на матч в сценарии: повтор не должен создавать второе назначение.
        var first = await scenario.Organizer.Client.PostAsJsonAsync("/accounts/assignments", body);
        var second = await scenario.Organizer.Client.PostAsJsonAsync("/accounts/assignments", body);

        Assert.Equal(await first.ReadIdAsync(), await second.ReadIdAsync());

        using var list = JsonDocument.Parse(
            await scenario.Organizer.Client.GetStringAsync("/accounts/assignments"));

        Assert.Single(
            list.RootElement.EnumerateArray(),
            item => item.GetProperty("scopeType").GetString() == "Match"
                    && item.GetProperty("scopeId").GetGuid() == scenario.MatchId);
    }

    private async Task<Scenario> CreateScenarioAsync()
    {
        var organizer = await factory.CreateOrganizerAsync();

        var tournamentId = await organizer.CreateTournamentAsync();
        var stageId = await organizer.CreateStageAsync(tournamentId);

        var homeTeamId = await organizer.CreateTeamAsync();
        var awayTeamId = await organizer.CreateTeamAsync();

        var homeRegistrationId = await organizer.RegisterTeamAsync(stageId, homeTeamId);
        await organizer.RegisterTeamAsync(stageId, awayTeamId);

        var matchId = await organizer.CreateMatchAsync(stageId, homeTeamId, awayTeamId);
        var referee = await organizer.CreateStaffAsync("Referee", matchId);

        return new Scenario(
            organizer,
            referee,
            tournamentId,
            stageId,
            homeTeamId,
            awayTeamId,
            homeRegistrationId,
            matchId);
    }

    private sealed record Scenario(
        TestOrganizer Organizer,
        HttpClient Referee,
        Guid TournamentId,
        Guid StageId,
        Guid HomeTeamId,
        Guid AwayTeamId,
        Guid HomeRegistrationId,
        Guid MatchId);
}
