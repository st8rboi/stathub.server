using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Stathub.Modules.Billing.Infrastructure.Persistence;
using Stathub.Modules.Identity.Domain.Enums;
using Stathub.Modules.Identity.Infrastructure.Persistence;
using Stathub.Modules.Leagues.Application.Interfaces;
using Stathub.Modules.Leagues.Domain.Entities;
using Stathub.Modules.Leagues.Domain.Enums;
using Stathub.Modules.Leagues.Domain.ValueObjects;
using Stathub.Modules.Leagues.Infrastructure.Persistence;
using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.ValueObjects;
using Stathub.Modules.Matches.Infrastructure.Persistence;
using Stathub.Modules.Players.Domain.Entities;
using Stathub.Modules.Players.Infrastructure.Persistence;
using Stathub.Modules.Rosters.Domain.Entities;
using Stathub.Modules.Rosters.Infrastructure.Persistence;
using Stathub.Modules.Standings.Application;
using Stathub.Modules.Statistics.Application;
using Stathub.Modules.Teams.Domain.Entities;
using Stathub.Modules.Teams.Infrastructure.Persistence;
using Stathub.Shared.Domain;
using Stathub.Shared.Exceptions;
using Stathub.WebApi.Infrastructure.Public;

namespace Stathub.WebApi.Infrastructure.Ops;

/// <summary>
/// Разовый перенос сверенного снимка ЛПЧ в черновик. check принимает slug организации,
/// apply и verify — её UUID. Файлы lpchamp-1068853.json и необязательный choices.json
/// находятся рядом с DLL, вне wwwroot. Команда не запускает миграции и HTTP-сервер.
/// </summary>
internal static class LpchampDraftOps
{
    private const string Slug = "lpchamp";
    private const string SnapshotHash = "A868A626849E298C257ED23DBE94F02C6E1D35D7AF9B213767FE603147623E8C";

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        try
        {
            Require(args is ["lpchamp-draft", "check" or "apply" or "verify", _],
                "lpchamp-draft check <tenant-slug> | apply <tenant-id> | verify <tenant-id>");
            var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "lpchamp-1068853.json"));
            Require(Convert.ToHexString(SHA256.HashData(bytes)) == SnapshotHash, "Файл отличается от сверенной выгрузки ЛПЧ.");
            var data = JsonSerializer.Deserialize<Snapshot>(bytes, JsonSerializerOptions.Web)!;
            await using var scope = services.CreateAsyncScope();
            await ExecuteAsync(scope.ServiceProvider, data, args[1], args[2]);
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or DomainException or IOException or JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ошибка {ex.GetBaseException().GetType().Name}. Проверьте подключение, схему и состояние командой verify.");
            return 1;
        }
    }

    private static async Task ExecuteAsync(IServiceProvider sp, Snapshot data, string action, string target)
    {
        var identity = sp.GetRequiredService<IdentityDbContext>();
        var leagues = sp.GetRequiredService<LeaguesDbContext>();
        var players = sp.GetRequiredService<PlayersDbContext>();
        var teams = sp.GetRequiredService<TeamsDbContext>();
        var rosters = sp.GetRequiredService<RostersDbContext>();
        var matches = sp.GetRequiredService<MatchesDbContext>();
        DbContext[] contexts = [identity, sp.GetRequiredService<BillingDbContext>(), leagues, teams, players, rosters, matches];
        await using var connection = new NpgsqlConnection(leagues.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        foreach (var db in contexts)
        {
            db.Database.SetDbConnection(connection);
            await db.Database.UseTransactionAsync(tx);
        }
        if (action != "apply")
            await leagues.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
        await leagues.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'");
        Guid.TryParse(target, out var tenantId);
        var tenant = action == "check"
            ? await identity.Tenants.SingleOrDefaultAsync(t => t.Slug == target)
            : await identity.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId);
        if (tenant == null || tenant.Status != TenantStatus.Active)
            throw new InvalidDataException("Активная организация не найдена. Проверьте slug или UUID организации.");
        Console.WriteLine($"Организация {tenant.Name} ({tenant.Slug}), ID {tenant.Id}");
        if (action == "apply")
        {
            var key = $"leagues:create:{tenant.Id:N}";
            await leagues.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
            await leagues.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1068853)");
        }

        var league = await leagues.Leagues.SingleOrDefaultAsync(l => l.Slug == Slug);
        Require(league == null || (league.Status == LeagueStatus.Draft && league.OrganizerId == tenant.Id &&
                                  league.Name == data.League && league.Sport == Sport.Football),
            "Slug lpchamp уже занят другой лигой или лига не в Draft. Изменения запрещены.");
        var ids = data.Matches.Values.SelectMany(m => m.Events).Select(e => e.Id).ToArray();
        var found = await matches.MatchEvents.CountAsync(e => ids.Contains(e.Id));
        if (league != null && await leagues.Tournaments.AnyAsync(t => t.LeagueId == league.Id))
        {
            var existing = await leagues.Tournaments
                .SingleOrDefaultAsync(t => t.LeagueId == league.Id && t.Name == data.Name && t.StartDate == data.Start);
            if (existing == null || found != ids.Length)
                throw new InvalidDataException("У лиги уже есть данные. Требуется сверка, повторная запись запрещена.");
            await VerifyAsync(sp, data, league.Id, existing.Id);
            Console.WriteLine("Черновик уже загружен. Изменений нет.");
            return;
        }
        Require(action != "verify", "Черновик с турниром пока не загружен.");
        Require(found == 0, "Часть событий уже есть в другой записи. Проверьте существующий импорт.");
        if (league == null)
        {
            Require(!await leagues.Leagues.AnyAsync(l => l.OrganizerId == tenant.Id && l.Name == data.League),
                "В организации уже есть лига с таким названием.");
            var limit = await sp.GetRequiredService<ILeagueLimitProvider>().GetActiveLeagueLimitAsync(tenant.Id, default);
            Require(limit == null || await sp.GetRequiredService<ILeagueRepository>().CountActiveAsync(tenant.Id, default) < limit,
                "Достигнут лимит активных лиг организации.");
            league = League.Create(tenant.Id, data.League, Slug, Sport.Football, "Пермь", "Пермский край");
            leagues.Leagues.Add(league);
        }

        var decisionsFile = Path.Combine(AppContext.BaseDirectory, "choices.json");
        var decisions = File.Exists(decisionsFile)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllBytesAsync(decisionsFile))!
            : new Dictionary<string, string>();
        if (action == "apply")
        {
            // Исключаем гонку с созданием одноимённых игроков и команд между сверкой и записью.
            await players.Database.ExecuteSqlRawAsync("LOCK TABLE players.players IN SHARE ROW EXCLUSIVE MODE");
            await teams.Database.ExecuteSqlRawAsync("LOCK TABLE teams.teams IN SHARE ROW EXCLUSIVE MODE");
            if (leagues.Entry(league).State != EntityState.Added)
            {
                var id = league.Id;
                await leagues.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM leagues.leagues WHERE \"Id\" = {id} FOR UPDATE");
                await leagues.Entry(league).ReloadAsync();
                Require(league.Status == LeagueStatus.Draft && league.OrganizerId == tenant.Id &&
                        league.Slug == Slug && league.Name == data.League &&
                        !await leagues.Tournaments.AnyAsync(t => t.LeagueId == id), "Черновик изменился.");
            }
        }
        var people = await players.Players.AsNoTracking().Select(p => new Candidate(p.Id, p.FullName, p.BirthDate)).ToListAsync();
        var clubs = await teams.Teams.AsNoTracking().Select(t => new Candidate(t.Id, t.Name, null)).ToListAsync();
        var personIds = Resolve(data.Players.Keys, "player", people, decisions, id => data.Players[id].FullName,
            id => data.Players[id].Birth(data.Start), id =>
            {
                var p = data.Players[id];
                return players.Players.Add(Player.Create(p.FullName, p.Birth(data.Start))).Entity.Id;
            });
        var teamIds = Resolve(data.Teams.Keys, "team", clubs, decisions, id => data.Teams[id].Name,
            _ => null, id => teams.Teams.Add(Team.Create(data.Teams[id].Name, "Пермь")).Entity.Id);
        Require(decisions.Count == 0, "Лишние ключи choices.json: " + string.Join(", ", decisions.Keys));
        Require(personIds.Count == data.Players.Count && teamIds.Count == data.Teams.Count,
            "Подтвердите совпадения в choices.json. Для каждого ключа укажите UUID или new и повторите check.");
        var cup = Tournament.Create(league.Id, data.Name, data.Start, data.End);
        var divisionId = cup.Divisions.Single().Id;
        var stage = cup.AddStage(divisionId, data.Stage, StageFormatType.Round,
            new PointsRule(3, 1, 0), new MatchFormatRule(20, 2, false, false));
        cup.Start();
        leagues.Tournaments.Add(cup);
        BuildRosters(data, rosters, cup.Id, divisionId, teamIds, personIds);
        foreach (var game in data.Matches.Values)
            BuildMatch(game, matches, cup.Id, divisionId, stage.Id, teamIds, personIds);
        Console.WriteLine($"Новых игроков {players.Players.Local.Count}, новых команд {teams.Teams.Local.Count}, " +
                          $"заявок игроков {rosters.PlayerRegistrations.Local.Count}, матчей {matches.Matches.Local.Count}.");
        if (action == "check")
        {
            Console.WriteLine($"Проверка пройдена без записи. Для этой организации: lpchamp-draft apply {tenant.Id}");
            return;
        }
        foreach (var db in contexts)
        {
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await VerifyAsync(sp, data, league.Id, cup.Id);
        await tx.CommitAsync();
        Console.WriteLine($"Сохранено. Статус лиги Draft. Для проверки: lpchamp-draft verify {tenant.Id}");
    }

    private static Dictionary<string, Guid> Resolve(IEnumerable<string> keys, string kind, List<Candidate> directory,
        Dictionary<string, string> decisions, Func<string, string> name, Func<string, DateOnly?> birth, Func<string, Guid> create)
    {
        var result = new Dictionary<string, Guid>();
        foreach (var id in keys)
        {
            var key = $"{kind}:{id}";
            var label = name(id);
            var date = birth(id);
            var parts = Parts(label);
            var candidates = directory.Where(c =>
            {
                var words = Parts(c.Name);
                if (parts.SequenceEqual(words)) return true;
                if (kind == "team") return false;
                var shared = parts.Intersect(words).Count();
                return shared >= 2 || (shared > 0 && date.HasValue && c.Birth == date);
            }).ToArray();
            if (decisions.Remove(key, out var choice) && choice != "new")
            {
                Require(Guid.TryParse(choice, out var selected) && directory.Any(c => c.Id == selected),
                    $"Нет записи {key} с указанным UUID.");
                result.Add(id, selected);
            }
            else if (choice == "new" || candidates.Length == 0)
                result.Add(id, create(id));
            else
                Console.Error.WriteLine($"{key} {label} {date} -> " +
                    string.Join(" | ", candidates.Select(c => $"{c.Id} {c.Name} {c.Birth}")));
        }
        Require(result.Values.Distinct().Count() == result.Count, $"Повторное использование UUID ({kind}).");
        return result;
    }

    private static string[] Parts(string text) => text.Trim().ToUpperInvariant().Replace('Ё', 'Е')
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static void BuildRosters(Snapshot data, RostersDbContext rosters, Guid tournament, Guid division,
        Dictionary<string, Guid> teams, Dictionary<string, Guid> players)
    {
        // Даты отзаявок отсутствуют: день после последней игры, иначе день после начала турнира.
        var left = new Dictionary<string, DateOnly>();
        foreach (var tid in data.SourceTable.Keys)
        foreach (var r in data.Teams[tid].Registrations.Where(r => r.Released))
        {
            var last = data.Matches.Values.Where(m => m.HasPlayer(tid, r.PlayerId))
                .Select(m => m.LocalDate).DefaultIfEmpty(data.Start).Max();
            left.Add(r.PlayerId, last.AddDays(1));
        }
        var active = new HashSet<Guid>();
        foreach (var tid in data.SourceTable.Keys)
        {
            var entry = TournamentTeam.Create(division, tournament, teams[tid]);
            foreach (var r in data.Teams[tid].Registrations)
            {
                var joined = r.Released ? data.Start : left.GetValueOrDefault(r.PlayerId, data.Start);
                Require(r.Released || active.Add(players[r.PlayerId]), "Две активных заявки одного игрока.");
                var stint = entry.RegisterPlayer(players[r.PlayerId], joined);
                if (r.Released) entry.ReleasePlayer(stint.Id, left[r.PlayerId]);
            }
            rosters.TournamentTeams.Add(entry);
        }
    }

    private static void BuildMatch(Fixture game, MatchesDbContext db, Guid tournament, Guid division, Guid stage,
        Dictionary<string, Guid> teams, Dictionary<string, Guid> players)
    {
        // Календарь в пермском времени. В источнике известна только минута события.
        var time = new DateTimeOffset(game.LocalDate.ToDateTime(game.LocalTime), TimeSpan.FromHours(5)).UtcDateTime;
        var match = Match.Create(stage, tournament, division, teams[game.Home], teams[game.Away],
            time, MatchFormat.Create(2, 20, false, false));
        var events = new List<MatchEvent>();
        void Add(MatchEventType type, DateTime at, Incident? e = null)
        {
            var item = MatchEvent.Create(e?.Id ?? Guid.NewGuid(), match.Id, type,
                e == null ? null : teams[e.TeamId], e == null ? null : players[e.PlayerId],
                e?.RelatedPlayerId is string assist ? players[assist] : null, null, e?.Reason, at, events.Count + 1);
            match.EnsureCanAccept(item);
            if (item.IsLifecycle) match.ApplyLifecycle(item);
            events.Add(item);
        }

        Add(MatchEventType.MatchStarted, time);
        for (var period = 1; period <= 2; period++)
        {
            if (period == 2)
            {
                Add(MatchEventType.PeriodEnded, time.AddMinutes(20));
                Add(MatchEventType.PeriodStarted, time.AddMinutes(20).AddMilliseconds(1));
            }
            foreach (var e in game.Events.Where(e => (e.Minute - 1) / 20 + 1 == period))
                Add(Enum.Parse<MatchEventType>(e.Type), time.AddMinutes(e.Minute - 1).AddMilliseconds(events.Count), e);
        }
        Add(MatchEventType.MatchFinished, time.AddMinutes(40));
        match.RebuildScoreProjection(events);
        Require(events.Count == game.Events.Length + 4 && match.HomeScore == game.Score[0] &&
                match.AwayScore == game.Score[1], "Счёт не совпадает с протоколом.");
        db.Matches.Add(match);
        db.MatchEvents.AddRange(events);
    }

    private static async Task VerifyAsync(IServiceProvider sp, Snapshot data, Guid leagueId, Guid cupId)
    {
        var leagues = sp.GetRequiredService<LeaguesDbContext>();
        var matches = sp.GetRequiredService<MatchesDbContext>();
        var rosters = sp.GetRequiredService<RostersDbContext>();
        Require(await leagues.Leagues.AsNoTracking().AnyAsync(l => l.Id == leagueId && l.Status == LeagueStatus.Draft),
            "Статус лиги отличается от Draft.");
        var stage = await leagues.Stages.AsNoTracking().SingleAsync(s => s.TournamentId == cupId);
        var games = await matches.Matches.AsNoTracking().Where(m => m.StageId == stage.Id).ToListAsync();
        var matchIds = games.Select(m => m.Id).ToArray();
        var incidents = await matches.MatchEvents.AsNoTracking().Where(e => matchIds.Contains(e.MatchId)).ToListAsync();
        var entries = await rosters.TournamentTeams.AsNoTracking().Include(t => t.Registrations)
            .Where(t => t.DivisionId == stage.DivisionId).ToListAsync();
        var registrations = entries.SelectMany(t => t.Registrations).ToArray();
        Require(entries.Count == 11 && registrations.Length == 200 &&
                registrations.Select(r => r.PlayerId).Distinct().Count() == 198, "Ошибка сверки заявок.");
        Require(games.Count == 24 && incidents.Count == 191 + 4 * games.Count, "Ошибка сверки матчей.");
        var byId = incidents.ToDictionary(e => e.Id);
        var teamIds = new Dictionary<string, Guid>();
        var checkedGames = new HashSet<Guid>();
        foreach (var fixture in data.Matches.Values)
        {
            var game = games.Single(m => m.Id == byId[fixture.Events.First().Id].MatchId);
            Require(checkedGames.Add(game.Id) && game.Status == MatchStatus.Finished &&
                    game.HomeScore == fixture.Score[0] && game.AwayScore == fixture.Score[1] &&
                    fixture.Events.All(e => byId[e.Id].MatchId == game.Id && byId[e.Id].Type.ToString() == e.Type),
                "Ошибка сверки протокола.");
            teamIds.TryAdd(fixture.Home, game.HomeTeamId);
            teamIds.TryAdd(fixture.Away, game.AwayTeamId);
            Require(teamIds[fixture.Home] == game.HomeTeamId && teamIds[fixture.Away] == game.AwayTeamId,
                "Ошибка сверки участников.");
        }
        var table = await sp.GetRequiredService<StandingsService>().GetStageStandingsAsync(stage.Id);
        foreach (var (tid, expected) in data.SourceTable)
        {
            var row = table.Rows.Single(x => x.TeamId == teamIds[tid]);
            Require((row.Played, row.Points, row.GoalsFor, row.GoalsAgainst) ==
                    (expected.Games, expected.Points, expected.GoalsFor, expected.GoalsAgainst), "Ошибка сверки таблицы.");
        }
        var stats = await sp.GetRequiredService<PlayerStatisticsService>().GetDivisionStatisticsAsync(stage.DivisionId);
        Require(stats.Sum(s => s.Goals) == 182 && stats.Sum(s => s.OwnGoals) == 3 &&
                stats.Sum(s => s.Assists) == 119 && stats.Sum(s => s.YellowCards) == 6, "Ошибка сверки статистики.");

        var read = sp.GetRequiredService<PublicReadService>();
        await ExpectHidden(() => read.GetLeaguePageAsync(Slug, default));
        await ExpectHidden(() => read.GetStagePageAsync(stage.Id, default));
        await ExpectHidden(() => read.GetTournamentStatisticsAsync(cupId, null, null, null, default));
        await ExpectHidden(() => read.GetMatchPageAsync(games[0].Id, default));
        Console.WriteLine($"Draft {leagueId}. Турнир {cupId}. 198 игроков, 24 матча, 191 событие. Витрина закрыта.");
    }

    private static async Task ExpectHidden(Func<Task> request)
    {
        try { await request(); }
        catch (NotFoundException) { return; }
        throw new InvalidDataException("Публичная витрина открывает черновик.");
    }

    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
    }

    private sealed record Candidate(Guid Id, string Name, DateOnly? Birth);
    private sealed record Snapshot(string League, string Name, string Stage, DateOnly Start, DateOnly End,
        Dictionary<string, Club> Teams, Dictionary<string, Person> Players,
        Dictionary<string, TableRow> SourceTable, Dictionary<string, Fixture> Matches);
    private sealed record TableRow(int Games, int Points, int GoalsFor, int GoalsAgainst);
    private sealed record Club(string Name, Registration[] Registrations);
    private sealed record Registration(string PlayerId, bool Released);
    private sealed record Person(string FullName, DateOnly? BirthDate)
    {
        public DateOnly? Birth(DateOnly start) => BirthDate > start ? null : BirthDate;
    }
    private sealed record Incident(Guid Id, string Type, string TeamId, string PlayerId, string? RelatedPlayerId,
        int Minute, string? Reason);
    private sealed record Fixture(string Home, string Away, DateOnly LocalDate, TimeOnly LocalTime, int[] Score,
        Incident[] Events, Dictionary<string, Dictionary<string, string[]>> Lineups)
    {
        public bool HasPlayer(string team, string pid) =>
            Lineups.TryGetValue(team, out var squad) && squad.Values.Any(ids => ids.Contains(pid)) ||
            Events.Any(e => e.TeamId == team && (e.PlayerId == pid || e.RelatedPlayerId == pid));
    }
}
