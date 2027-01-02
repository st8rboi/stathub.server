using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Stathub.WebApi.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class PlatformAccessTests(StathubApiFactory factory)
{
    private static async Task<Guid> TenantAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/auth/me")).GetProperty("tenantId").GetGuid();

    private static Task<HttpResponseMessage> CreateLeagueAsync(HttpClient client) =>
        client.PostAsJsonAsync("/leagues", new
        {
            name = "League", slug = $"test-{Guid.NewGuid():N}", sport = "Football", city = "Perm", dataSource = "Native"
        });

    [Fact]
    public async Task PlatformSession_HasNoTenant_EvenAfterRefresh()
    {
        using var admin = await factory.CreateSuperAdminAsync();
        var profile = await admin.GetFromJsonAsync<JsonElement>("/auth/me");
        Assert.True(profile.GetProperty("isSuperAdmin").GetBoolean());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("tenantId").ValueKind);
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("role").ValueKind);
        Assert.Empty(profile.GetProperty("memberships").EnumerateArray());
        var login = profile.GetProperty("login").GetString();
        var response = await admin.PostAsJsonAsync("/auth/login", new { login, password = StathubApiFactory.Password });
        var refresh = await admin.PostAsJsonAsync("/auth/refresh",
            new { refreshToken = await response.ReadStringAsync("refreshToken") });
        refresh.EnsureSuccessStatusCode();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await refresh.ReadStringAsync("accessToken"));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/platform/organizations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/leagues")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/subscriptions/current")).StatusCode);
        var organizer = await factory.CreateOrganizerAsync();
        var tenantId = await TenantAsync(organizer.Client);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/auth/login",
            new { login, password = StathubApiFactory.Password, tenantId })).StatusCode);
    }

    [Fact]
    public async Task ChangingSubscription_RequiresPlatformRole_AndKeepsHistory()
    {
        var org = await factory.CreateOrganizerAsync();
        var other = await factory.CreateOrganizerAsync();
        using var admin = await factory.CreateSuperAdminAsync();
        var tenantId = await TenantAsync(org.Client);
        var path = $"/platform/organizations/{tenantId}/subscription";
        var pro = new { plan = "Pro", expiresAtUtc = DateTime.UtcNow.AddMonths(1) };
        Assert.Equal(HttpStatusCode.Forbidden, (await org.Client.PutAsJsonAsync(path, pro)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await org.Client.GetAsync("/platform/organizations")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync(
            $"/platform/organizations/{Guid.NewGuid()}/subscription", pro)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { plan = "Premium" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { })).StatusCode);
        (await admin.PutAsJsonAsync(path, pro)).EnsureSuccessStatusCode();
        using var staff = await org.CreateStaffAsync("Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PutAsJsonAsync(path, pro)).StatusCode);
        var list = await admin.GetFromJsonAsync<JsonElement[]>("/platform/organizations");
        var entry = Assert.Single(list!, x => x.GetProperty("id").GetGuid() == tenantId);
        Assert.Equal("Pro", entry.GetProperty("subscription").GetProperty("effectivePlan").GetString());
        var otherView = await other.Client.GetFromJsonAsync<JsonElement>($"/subscriptions/current?tenantId={tenantId}");
        Assert.Equal("Start", otherView.GetProperty("subscription").GetProperty("effectivePlan").GetString());

        for (var i = 0; i < 3; i++)
            (await CreateLeagueAsync(org.Client)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await CreateLeagueAsync(org.Client)).StatusCode);
        (await admin.PutAsJsonAsync(path, new { plan = "Premium", pro.expiresAtUtc })).EnsureSuccessStatusCode();
        (await CreateLeagueAsync(org.Client)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync(path, new { plan = "Start" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await CreateLeagueAsync(org.Client)).StatusCode);
        var current = await org.Client.GetFromJsonAsync<JsonElement>("/subscriptions/current");
        Assert.Equal(4, current.GetProperty("activeLeagues").GetInt32());
        var history = await admin.GetFromJsonAsync<JsonElement[]>(path + "/history");
        Assert.Equal(new[] { "Start", "Premium", "Pro" }, history!.Select(x => x.GetProperty("plan").GetString()));
        var adminId = (await admin.GetFromJsonAsync<JsonElement>("/auth/me")).GetProperty("id").GetGuid();
        Assert.All(history!, item => Assert.Equal(adminId, item.GetProperty("changedByUserId").GetGuid()));
    }

    [Fact]
    public async Task StaffLimits_CountDistinctPeopleAndPreserveExistingAccess()
    {
        var org = await factory.CreateOrganizerAsync();
        Task<HttpResponseMessage> CreateAsync(string role) => org.Client.PostAsJsonAsync("/accounts/users", new
        {
            login = $"test-{Guid.NewGuid():N}", displayName = role, confirmNamesake = true, password = StathubApiFactory.Password, role
        });

        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync("Admin")).StatusCode);
        using var coach = await org.CreateStaffAsync("Coach");
        using var referee = await org.CreateStaffAsync("Referee");
        var attempts = await Task.WhenAll(CreateAsync("Statistician"), CreateAsync("Referee"));
        Assert.Single(attempts, r => r.IsSuccessStatusCode);
        Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Conflict);

        var coachId = (await coach.GetFromJsonAsync<JsonElement>("/auth/me")).GetProperty("id").GetGuid();
        var refereeId = (await referee.GetFromJsonAsync<JsonElement>("/auth/me")).GetProperty("id").GetGuid();
        var tournament = await org.CreateTournamentAsync();
        var stage = await org.CreateStageAsync(tournament);
        var home = await org.CreateTeamAsync();
        var away = await org.CreateTeamAsync();
        await org.RegisterTeamAsync(stage, home);
        await org.RegisterTeamAsync(stage, away);
        var match = await org.CreateMatchAsync(stage, home, away);
        Task<HttpResponseMessage> AssignAsync(Guid userId, string role) =>
            org.Client.PostAsJsonAsync("/accounts/assignments", new { userId, role, scopeType = "Match", scopeId = match });

        Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(coachId, "Referee")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(coachId, "Admin")).StatusCode);
        (await AssignAsync(refereeId, "Referee")).EnsureSuccessStatusCode();

        await factory.EnableProAsync(org);
        using var assistant = await org.CreateStaffAsync("Admin");
        (await AssignAsync(coachId, "Statistician")).EnsureSuccessStatusCode();
        using var platform = await factory.CreateSuperAdminAsync();
        (await platform.PutAsJsonAsync($"/platform/organizations/{await TenantAsync(org.Client)}/subscription",
            new { plan = "Start" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await CreateAsync("Referee")).StatusCode);
        (await AssignAsync(coachId, "Statistician")).EnsureSuccessStatusCode();
        (await AssignAsync(refereeId, "Statistician")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await assistant.GetAsync("/accounts/users")).StatusCode);
    }

    [Fact]
    public async Task FreePlan_ConcurrentCreatesShareOneSlot_ArchiveFreesIt()
    {
        var org = await factory.CreateOrganizerAsync();
        var responses = await Task.WhenAll(CreateLeagueAsync(org.Client), CreateLeagueAsync(org.Client));
        var leagueId = await Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created).ReadIdAsync();
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        (await org.Client.PostAsync($"/leagues/{leagueId}/archive", null)).EnsureSuccessStatusCode();
        (await CreateLeagueAsync(org.Client)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Downgrade_PreservesFinanceHistoryAndStopsNewCharges()
    {
        var org = await factory.CreateOrganizerAsync();
        var tournament = await org.CreateTournamentAsync();
        var stage = await org.CreateStageAsync(tournament);
        var home = await org.CreateTeamAsync();
        var away = await org.CreateTeamAsync();
        await org.RegisterTeamAsync(stage, home);
        await org.RegisterTeamAsync(stage, away);
        var feePath = $"/finance/tournaments/{tournament}/fee";
        var chargesPath = $"/finance/stages/{stage}/charges";
        using var admin = await factory.CreateSuperAdminAsync();
        var path = $"/platform/organizations/{await TenantAsync(org.Client)}/subscription";
        (await admin.PutAsJsonAsync(path, new { plan = "Pro", expiresAtUtc = DateTime.UtcNow.AddDays(10) }))
            .EnsureSuccessStatusCode();
        (await org.Client.PutAsJsonAsync(feePath, new { amount = 100 })).EnsureSuccessStatusCode();
        var match = await org.CreateMatchAsync(stage, home, away);
        (await admin.PutAsJsonAsync(path, new { plan = "Start" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await org.Client.PutAsJsonAsync(feePath, new { amount = 200 })).StatusCode);
        var matchPath = $"/matches/{match}";
        Assert.Equal(HttpStatusCode.Forbidden, (await org.Client.DeleteAsync(matchPath)).StatusCode);
        var startTimeUtc = "2026-05-11T12:00:00Z";
        Assert.Equal(HttpStatusCode.Forbidden, (await org.Client.PutAsJsonAsync(matchPath,
            new { homeTeamId = away, awayTeamId = home, startTimeUtc })).StatusCode);
        (await org.Client.PutAsJsonAsync(matchPath,
            new { homeTeamId = home, awayTeamId = away, startTimeUtc })).EnsureSuccessStatusCode();
        await org.CreateMatchAsync(stage, away, home);
        var charges = await org.Client.GetFromJsonAsync<JsonElement[]>(chargesPath);
        Assert.Equal(2, charges!.Length);
        var chargeId = charges[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await org.Client.PostAsJsonAsync(
            $"/finance/charges/{chargeId}/pay", new { method = "Cash" })).StatusCode);
    }
}
