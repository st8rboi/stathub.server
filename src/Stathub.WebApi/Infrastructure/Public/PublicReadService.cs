using System.Runtime.InteropServices;
using System.Text;
using Stathub.Modules.Billing.Application;
using Stathub.Modules.Leagues.Application;
using Stathub.Modules.Leagues.Application.Dtos;
using Stathub.Modules.Leagues.Application.Interfaces;
using Stathub.Modules.Leagues.Domain.Enums;
using Stathub.Modules.Matches.Application;
using Stathub.Modules.Matches.Application.Dtos;
using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.Services;
using Stathub.Modules.Media.Application;
using Stathub.Modules.Players.Application;
using Stathub.Modules.Players.Application.Dtos;
using Stathub.Modules.Rosters.Application;
using Stathub.Modules.Rosters.Application.Dtos;
using Stathub.Modules.Rosters.Domain.Enums;
using Stathub.Modules.Standings.Application;
using Stathub.Modules.Statistics.Application;
using Stathub.Modules.Teams.Application;
using Stathub.Modules.Teams.Application.Dtos;
using Stathub.Shared.Exceptions;
using Stathub.WebApi.Contracts.Public;

namespace Stathub.WebApi.Infrastructure.Public;

/// <summary>
/// Композиция публичной витрины: собирает ответы из модулей (лиги, матчи, таблица, команды)
/// в одном месте, чтобы контроллеры остались тонким маппингом HTTP.
/// Это read-only BFF-слой — здесь нет бизнес-правил, только склейка и переименование полей.
/// </summary>
public sealed class PublicReadService(
    LeagueService leagueService,
    TournamentService tournamentService,
    IStagePublicReader stagePublicReader,
    MatchService matchService,
    MatchEventService matchEventService,
    StandingsService standingsService,
    TeamService teamService,
    PlayerService playerService,
    ITournamentReader tournamentReader,
    IDivisionReader divisionReader,
    PlayerStatisticsService playerStatisticsService,
    RosterService rosterService,
    MediaBackgroundService backgrounds,
    ISubscriptionAccess subscriptions)
{
    public async Task<IReadOnlyList<PublicLeagueDto>> ListLeaguesAsync(
        string? query,
        string? city,
        CancellationToken cancellationToken)
    {
        var leagues = await leagueService.ListPublishedAsync(query, city, cancellationToken);
        if (leagues.Count < 2)
            return leagues.Select(ToPublicLeague).ToList();

        // Лиги, где сейчас играют, — первыми: иначе каталог, сайдбар и таблица на главной
        // открываются на свежесозданных пустых лигах.
        var activity = await GetLeagueActivityAsync(cancellationToken);

        return leagues
            .Select((league, index) => (league, index, at: activity.GetValueOrDefault(league.Slug)))
            .OrderByDescending(item => item.at)
            .ThenBy(item => item.index)
            .Select(item => ToPublicLeague(item.league))
            .ToList();
    }

    /// <summary>
    /// «Активность» лиги — ближайший к сегодняшнему дню матч её опубликованных турниров:
    /// сыгранные до сегодня и назначенные на ближайшую неделю. Чем свежее, тем выше лига.
    /// </summary>
    private async Task<Dictionary<string, DateTime>> GetLeagueActivityAsync(CancellationToken cancellationToken)
    {
        var horizon = DateTime.UtcNow.AddDays(7);
        var slots = await matchService.ListSlotsAsync(cancellationToken);
        var lastByStage = slots
            .Where(slot => slot.ScheduledTimeUtc <= horizon)
            .GroupBy(slot => slot.StageId)
            .ToDictionary(group => group.Key, group => group.Max(slot => slot.ScheduledTimeUtc));

        var published = new Dictionary<Guid, bool>();
        var activity = new Dictionary<string, DateTime>();

        foreach (var (stageId, lastUtc) in lastByStage)
        {
            var stage = await stagePublicReader.GetAsync(stageId, cancellationToken);
            if (stage is null) continue;
            if (!await IsPublishedAsync(stage.TournamentId, published, cancellationToken)) continue;

            if (!activity.TryGetValue(stage.LeagueSlug, out var known) || lastUtc > known)
                activity[stage.LeagueSlug] = lastUtc;
        }

        return activity;
    }

    public async Task<PublicLeaguePageDto> GetLeaguePageAsync(string slug, CancellationToken cancellationToken)
    {
        var league = await leagueService.GetBySlugAsync(slug, cancellationToken);

        // Публично видно только опубликованные лиги: черновики и архив не должны всплывать (doc §2.1).
        if (league.Status != LeagueStatus.Published)
            throw new NotFoundException($"Лига '{slug}' не опубликована.");

        var summaries = await tournamentService.ListByLeagueAsync(league.Id, cancellationToken);
        var tournaments = new List<PublicTournamentDto>(summaries.Count);

        foreach (var summary in summaries)
        {
            var details = await tournamentService.GetByIdAsync(league.Id, summary.Id, cancellationToken);

            tournaments.Add(new PublicTournamentDto(
                details.Id,
                details.Name,
                details.StartDate,
                details.EndDate,
                details.Status.ToString(),
                details.Stages.Select(ToStageSummary).ToList(),
                details.Divisions
                    .Select(division => new PublicDivisionDto(
                        division.Id,
                        division.Order,
                        division.Name,
                        division.Stages.Select(ToStageSummary).ToList()))
                    .ToList()));
        }

        var headerUrl = await backgrounds.GetHeaderAsync(league.Id, cancellationToken);
        return new PublicLeaguePageDto(ToPublicLeague(league), tournaments, headerUrl);
    }

    public async Task<PublicStagePageDto> GetStagePageAsync(Guid stageId, CancellationToken cancellationToken)
    {
        var stage = await stagePublicReader.GetAsync(stageId, cancellationToken)
            ?? throw new NotFoundException($"Этап '{stageId}' не найден.");

        // Публично виден только этап опубликованной лиги: черновики и архив не показываем.
        await EnsurePublishedAsync(stage.TournamentId, new Dictionary<Guid, bool>(), cancellationToken);

        var matches = await matchService.ListByStageAsync(stageId, cancellationToken);
        var teams = await GetTeamsAsync(CollectTeamIds(matches), cancellationToken);

        var publicMatches = matches
            .Select(match => ToPublicMatch(match, stage, teams))
            .ToList();

        var standings = await standingsService.GetStageStandingsAsync(stageId, cancellationToken);

        var tournament = await tournamentService.GetByIdAsync(stage.LeagueId, stage.TournamentId, cancellationToken);
        var divisionStages = tournament.Divisions
            .Where(division => division.Id == stage.DivisionId)
            .SelectMany(division => division.Stages)
            .Select(ToStageSummary)
            .ToList();

        return new PublicStagePageDto(
            ToPublicStage(stage),
            publicMatches,
            standings.Rows,
            standings.Groups,
            divisionStages);
    }

    /// <summary>Страница матча по короткому номеру — так оверлей трансляции находит матч.</summary>
    public async Task<PublicMatchPageDto> GetMatchPageByNumberAsync(int number, CancellationToken cancellationToken) =>
        await GetMatchPageAsync(await matchService.GetIdByNumberAsync(number, cancellationToken), cancellationToken, overlay: true);

    // Для анонимной витрины важен тариф владельца лиги, даже если у зрителя есть своя подписка.
    private async Task<SubscriptionDto> GetSubscriptionAsync(Guid leagueId, CancellationToken cancellationToken)
    {
        var league = await leagueService.GetByIdAsync(leagueId, cancellationToken);
        return await subscriptions.GetAsync(league.OrganizerId, cancellationToken);
    }

    public async Task<PublicMatchPageDto> GetMatchPageAsync(
        Guid matchId, CancellationToken cancellationToken, bool overlay = false)
    {
        var state = await matchEventService.GetStateAsync(matchId, cancellationToken);
        var stage = await stagePublicReader.GetAsync(state.Match.StageId, cancellationToken);

        if (stage is null)
            throw new NotFoundException($"Матч '{matchId}' не найден.");

        await EnsurePublishedAsync(stage.TournamentId, new Dictionary<Guid, bool>(), cancellationToken);
        if (overlay && !(await GetSubscriptionAsync(stage.LeagueId, cancellationToken)).CanUseMedia)
            throw new ForbiddenException("Оверлей трансляции доступен на тарифе Premium.");

        var teams = await GetTeamsAsync(
            [state.Match.HomeTeamId, state.Match.AwayTeamId],
            cancellationToken);

        var playerIds = state.Events
            .SelectMany(matchEvent => new[] { matchEvent.PlayerId, matchEvent.RelatedPlayerId })
            .OfType<Guid>()
            .Distinct()
            .ToList();

        var players = await GetPlayersAsync(playerIds, cancellationToken);

        // Публично — только «Фамилия Имя»: отчество не показываем нигде на витрине.
        var playerNames = players.ToDictionary(player => player.Id, player => PlayerDisplayName.ToDisplay(player.FullName));
        var playerPhotos = players.ToDictionary(player => player.Id, player => player.PhotoUrl);

        // Часы считаются по полному логу (с паузами), поэтому до фильтрации.
        var clock = MatchClock.Compute(state.Events
            .Select(matchEvent => (matchEvent.Type, matchEvent.OccurredAtUtc))
            .ToList());

        // Удары, фолы и угловые зритель видит цифрами на вкладке «Статистика», а не строками протокола;
        // вместе с ними скрываются и отмены этих событий.
        var statisticEventIds = state.Events
            .Where(matchEvent => MatchEvent.IsStatisticType(matchEvent.Type))
            .Select(matchEvent => matchEvent.Id)
            .ToHashSet();

        bool IsStatisticRow(MatchEventDto matchEvent) =>
            statisticEventIds.Contains(matchEvent.Id)
            || (matchEvent.Type == MatchEventType.EventVoided
                && matchEvent.TargetEventId is { } targetId
                && statisticEventIds.Contains(targetId));

        // Паузы внутри периода — служебная деталь судьи, зрителю они видны по стоящим часам.
        var events = state.Events
            .Select((matchEvent, index) => (matchEvent, mark: clock[index]))
            .Where(item => item.matchEvent.Type is not (MatchEventType.MatchPaused or MatchEventType.MatchResumed))
            .Where(item => !IsStatisticRow(item.matchEvent))
            .Select(item => new PublicEventDto(
                item.matchEvent.Id,
                item.matchEvent.Type.ToString(),
                item.matchEvent.TeamId is { } teamId ? teams.GetValueOrDefault(teamId)?.Name : null,
                item.matchEvent.PlayerId is { } playerId ? playerNames.GetValueOrDefault(playerId) : null,
                item.matchEvent.OccurredAtUtc,
                item.matchEvent.IsVoided,
                item.matchEvent.Reason,
                item.matchEvent.TeamId,
                item.matchEvent.RelatedPlayerId is { } relatedId ? playerNames.GetValueOrDefault(relatedId) : null,
                item.matchEvent.TargetEventId,
                item.mark?.Period,
                item.mark?.ElapsedSeconds,
                item.matchEvent.PlayerId is { } photoPlayerId ? playerPhotos.GetValueOrDefault(photoPlayerId) : null,
                item.matchEvent.GoalKind?.ToString(),
                item.matchEvent.PlayerId,
                item.matchEvent.RelatedPlayerId,
                item.matchEvent.ScoreValue))
            .ToList();

        return new PublicMatchPageDto(
            ToPublicMatch(state.Match, stage, teams),
            events,
            state.HasStatistics ? state.Statistics : null,
            state.BonusBall);
    }

    /// <summary>
    /// Страница команды. Команда общая для всех организаторов, поэтому видна только через
    /// этапы опубликованных лиг: заявки и матчи из черновиков и архива не показываются,
    /// а команда без публичных участий отдаёт 404.
    /// </summary>
    public async Task<PublicTeamPageDto> GetTeamPageAsync(
        Guid teamId,
        Guid? stageId,
        Guid? tournamentId,
        CancellationToken cancellationToken)
    {
        var team = await teamService.GetByIdAsync(teamId, cancellationToken);
        var entries = await rosterService.ListByTeamAsync(teamId, cancellationToken);
        var teamMatches = await matchService.ListByTeamAsync(teamId, cancellationToken);

        // Заявка принадлежит дивизиону, матчи — этапам. Участие — это этап: с матчами команды,
        // а если матчей в дивизионе ещё нет — первый этап дивизиона, куда команда заявлена.
        var entriesByDivision = entries
            .GroupBy(entry => entry.DivisionId)
            .ToDictionary(group => group.Key, group => group.First());
        var matchesByStage = teamMatches
            .GroupBy(match => match.StageId)
            .ToDictionary(group => group.Key, group => group.ToList());

        var stageIds = matchesByStage.Keys.ToHashSet();
        var divisionsWithMatches = teamMatches.Select(match => match.DivisionId).ToHashSet();

        foreach (var divisionId in entriesByDivision.Keys.Where(id => !divisionsWithMatches.Contains(id)))
        {
            var division = await divisionReader.GetAsync(divisionId, cancellationToken);
            if (division is { StageIds.Count: > 0 })
                stageIds.Add(division.StageIds[0]);
        }

        // Таблица может содержать команду ещё до первого матча на этом этапе.
        // Для такой ссылки ниже проверим участие по строкам самой таблицы.
        var fromStandings = stageId is { } linkedStage && stageIds.Add(linkedStage);
        var published = new Dictionary<Guid, bool>();
        var participations = new List<(StagePublicInfoDto Stage, DateTime LastActivityUtc)>();

        foreach (var id in stageIds)
        {
            var stage = await stagePublicReader.GetAsync(id, cancellationToken);
            if (stage is null) continue;
            if (fromStandings && id == stageId && !entriesByDivision.ContainsKey(stage.DivisionId)) continue;
            if (!await IsPublishedAsync(stage.TournamentId, published, cancellationToken)) continue;

            // Активность этапа — только начатые матчи: иначе заранее составленный плей-офф
            // «свежее» идущего круга, и команда открывается на пустом этапе без результатов.
            var lastMatchUtc = matchesByStage.TryGetValue(id, out var stageMatches)
                ? stageMatches
                    .Where(match => match.Status is not (MatchStatus.Scheduled or MatchStatus.Cancelled))
                    .Select(match => match.ScheduledTimeUtc)
                    .DefaultIfEmpty(DateTime.MinValue)
                    .Max()
                : DateTime.MinValue;
            var registeredUtc = entriesByDivision.TryGetValue(stage.DivisionId, out var entry)
                ? entry.CreatedAtUtc
                : DateTime.MinValue;

            participations.Add((stage, lastMatchUtc > registeredUtc ? lastMatchUtc : registeredUtc));
        }

        if (participations.Count == 0)
            throw new NotFoundException($"Команда '{teamId}' не найдена.");

        // Свежие участия первыми: по умолчанию открывается текущий сезон команды.
        participations = participations
            .OrderByDescending(item => item.LastActivityUtc)
            .ThenBy(item => item.Stage.StageOrder)
            .ToList();

        // Из статистики известен только турнир. Берём самый свежий этап внутри него,
        // сохраняя остальные участия для переключателя на странице команды.
        var selected = participations.Select(item => item.Stage).FirstOrDefault(stage =>
            (stageId is null || stage.StageId == stageId) &&
            (tournamentId is null || stage.TournamentId == tournamentId))
            ?? throw new NotFoundException("Команда не участвует в выбранном турнире или этапе.");

        var matches = matchesByStage.GetValueOrDefault(selected.StageId) ?? [];
        var teams = await GetTeamsAsync(CollectTeamIds(matches), cancellationToken);
        var standings = await standingsService.GetStageStandingsAsync(selected.StageId, cancellationToken);
        if (fromStandings && !standings.Rows.Any(row => row.TeamId == teamId))
            throw new NotFoundException("Команда не участвует в выбранном этапе.");

        // Состав и статистика — за весь дивизион: игрок один на круг и плей-офф.
        var players = await GetTeamPlayersAsync(
            teamId,
            selected,
            entriesByDivision.GetValueOrDefault(selected.DivisionId),
            teamMatches.Where(match => match.DivisionId == selected.DivisionId).ToList(),
            cancellationToken);

        return new PublicTeamPageDto(
            new PublicTeamDto(team.Id, team.Name, team.City, team.LogoUrl),
            participations
                .Select(item => new PublicTeamParticipationDto(
                    item.Stage.StageId,
                    item.Stage.StageName,
                    item.Stage.TournamentId,
                    item.Stage.TournamentName,
                    item.Stage.LeagueName,
                    item.Stage.LeagueSlug,
                    item.Stage.LeagueLogoUrl,
                    entriesByDivision.GetValueOrDefault(item.Stage.DivisionId)?.Status.ToString(),
                    item.Stage.DivisionId,
                    DivisionLabel(item.Stage)))
                .ToList(),
            ToPublicStage(selected),
            matches.Select(match => ToPublicMatch(match, selected, teams)).ToList(),
            standings.Rows,
            players,
            standings.Groups);
    }

    /// <summary>
    /// Состав команды в дивизионе со статистикой за её матчи во всех этапах дивизиона.
    /// Игроки с событиями, но без заявки (заявку удалили как ошибочную), в состав не попадают.
    /// </summary>
    private async Task<IReadOnlyList<PublicTeamPlayerDto>> GetTeamPlayersAsync(
        Guid teamId,
        StagePublicInfoDto stage,
        TournamentTeamDetailsDto? entry,
        IReadOnlyCollection<MatchDto> divisionMatches,
        CancellationToken cancellationToken)
    {
        if (entry is null || entry.Registrations.Count == 0)
            return [];

        // У игрока может быть несколько заявок в одной команде (отзаявили и вернули) —
        // показываем последнюю: она отражает текущий статус.
        var registrations = entry.Registrations
            .GroupBy(registration => registration.PlayerId)
            .Select(group => group.OrderBy(registration => registration.JoinedOn).Last())
            .ToList();

        var players = (await GetPlayersAsync(
                registrations.Select(registration => registration.PlayerId).ToList(),
                cancellationToken))
            .ToDictionary(player => player.Id);

        var statistics = (await playerStatisticsService.GetTeamStatisticsAsync(
                stage.DivisionId,
                teamId,
                divisionMatches.Select(match => match.Id).ToList(),
                cancellationToken))
            .ToDictionary(row => row.PlayerId);

        return registrations
            .Select(registration =>
            {
                var player = players.GetValueOrDefault(registration.PlayerId);
                var row = statistics.GetValueOrDefault(registration.PlayerId);

                return new PublicTeamPlayerDto(
                    registration.PlayerId,
                    PlayerDisplayName.ToDisplay(player?.FullName),
                    player?.PhotoUrl,
                    player?.BirthDate,
                    registration.Status.ToString(),
                    registration.JoinedOn,
                    registration.LeftOn,
                    row?.Matches ?? 0,
                    row?.Goals ?? 0,
                    row?.Assists ?? 0,
                    row?.OwnGoals ?? 0,
                    row?.YellowCards ?? 0,
                    row?.RedCards ?? 0,
                    row?.PenaltyGoals ?? 0,
                    row?.PenaltiesMissed ?? 0);
            })
            .OrderBy(player => player.Status == nameof(PlayerRegistrationStatus.Active) ? 0 : 1)
            .ThenBy(player => player.FullName, StringComparer.CurrentCulture)
            .ToList();
    }

    public async Task<List<PublicTransferDto>> ListTransfersAsync(CancellationToken cancellationToken)
    {
        var rows = await rosterService.ListTransfersAsync(cancellationToken);
        var tournaments = new Dictionary<Guid, (string Name, string League, string Slug, string? Logo)>();
        foreach (var id in rows.Select(row => row.TournamentId).Distinct())
        {
            var info = await tournamentReader.GetPublicInfoAsync(id, cancellationToken);
            if (info?.IsPublished == true)
                tournaments[id] = (info.Name, info.LeagueName, info.LeagueSlug, info.LeagueLogoUrl);
        }

        var latest = rows.Where(row => tournaments.ContainsKey(row.TournamentId))
            .OrderByDescending(row => row.Date).ThenBy(row => row.Id).Take(100).ToList();
        if (latest.Count == 0) return [];
        var players = (await GetPlayersAsync(latest.Select(row => row.PlayerId).Distinct().ToList(), cancellationToken))
            .ToDictionary(player => player.Id);
        var teams = await GetTeamsAsync(latest.SelectMany(row => new[] { row.FromTeamId, row.ToTeamId })
            .OfType<Guid>().Distinct().ToList(), cancellationToken);
        return latest.Select(row =>
        {
            var tournament = tournaments[row.TournamentId];
            var player = players.GetValueOrDefault(row.PlayerId);
            var source = teams.GetValueOrDefault(row.FromTeamId);
            var destination = row.ToTeamId is Guid id ? teams.GetValueOrDefault(id) : null;
            return new PublicTransferDto(row.Id, row.Date, row.PlayerId,
                PlayerDisplayName.ToDisplay(player?.FullName),
                row.TournamentId, tournament.Name, tournament.League, tournament.Slug,
                row.FromTeamId, source?.Name ?? "Команда", row.ToTeamId, destination?.Name,
                player?.PhotoUrl, tournament.Logo, source?.LogoUrl, destination?.LogoUrl);
        }).ToList();
    }

    /// <summary>
    /// Профиль игрока. Игрок общий для всех организаторов, поэтому, как и команда, виден только
    /// через заявки в опубликованных лигах: без них — 404, даже если игрок есть в справочнике.
    /// </summary>
    public async Task<PublicPlayerPageDto> GetPlayerPageAsync(Guid playerId, CancellationToken cancellationToken)
    {
        var notFound = new NotFoundException($"Игрок '{playerId}' не найден.");

        var player = (await playerService.GetByIdsAsync([playerId], cancellationToken)).FirstOrDefault()
            ?? throw notFound;
        var entries = await rosterService.ListByPlayerAsync(playerId, cancellationToken);

        var published = new Dictionary<Guid, bool>();
        var teamMatches = new Dictionary<Guid, IReadOnlyList<MatchDto>>();
        var rows = new List<(PublicPlayerCareerRowDto Row, DateTime LastActivityUtc)>(entries.Count);

        foreach (var entry in entries)
        {
            if (!await IsPublishedAsync(entry.TournamentId, published, cancellationToken)) continue;

            // Отзаявили и вернули — несколько заявок за команду; актуальна последняя.
            var registration = entry.Registrations
                .Where(item => item.PlayerId == playerId)
                .OrderBy(item => item.JoinedOn)
                .Last();

            if (!teamMatches.TryGetValue(entry.TeamId, out var allMatches))
            {
                allMatches = await matchService.ListByTeamAsync(entry.TeamId, cancellationToken);
                teamMatches[entry.TeamId] = allMatches;
            }

            var divisionMatches = allMatches.Where(match => match.DivisionId == entry.DivisionId).ToList();
            var played = divisionMatches
                .Where(match => match.Status is not (MatchStatus.Scheduled or MatchStatus.Cancelled))
                .ToList();

            // Ссылка на команду ведёт на этап, где она играла последней (как страница команды
            // выбирает этап по умолчанию), а без матчей — на первый этап дивизиона.
            var stageId = played.Count > 0
                ? played.MaxBy(match => match.ScheduledTimeUtc)!.StageId
                : divisionMatches.FirstOrDefault()?.StageId
                  ?? (await divisionReader.GetAsync(entry.DivisionId, cancellationToken))?.StageIds.FirstOrDefault();
            if (stageId is not { } resolvedStageId || resolvedStageId == Guid.Empty) continue;

            var stage = await stagePublicReader.GetAsync(resolvedStageId, cancellationToken);
            if (stage is null) continue;

            var statistics = (await playerStatisticsService.GetTeamStatisticsAsync(
                    entry.DivisionId,
                    entry.TeamId,
                    divisionMatches.Select(match => match.Id).ToList(),
                    cancellationToken))
                .FirstOrDefault(row => row.PlayerId == playerId);

            var lastActivityUtc = played.Count > 0
                ? played.Max(match => match.ScheduledTimeUtc)
                : entry.CreatedAtUtc;

            rows.Add((new PublicPlayerCareerRowDto(
                stage.TournamentId,
                stage.TournamentName,
                stage.LeagueName,
                stage.LeagueSlug,
                stage.LeagueLogoUrl,
                entry.DivisionId,
                DivisionLabel(stage),
                stage.StageId,
                entry.TeamId,
                string.Empty,
                null,
                registration.Status.ToString(),
                registration.JoinedOn,
                registration.LeftOn,
                statistics?.Matches ?? 0,
                statistics?.Goals ?? 0,
                statistics?.Assists ?? 0,
                statistics?.OwnGoals ?? 0,
                statistics?.YellowCards ?? 0,
                statistics?.RedCards ?? 0,
                statistics?.PenaltyGoals ?? 0,
                statistics?.PenaltiesMissed ?? 0), lastActivityUtc));
        }

        if (rows.Count == 0)
            throw notFound;

        var teams = await GetTeamsAsync(rows.Select(item => item.Row.TeamId).Distinct().ToList(), cancellationToken);

        return new PublicPlayerPageDto(
            new PublicPlayerDto(player.Id, PlayerDisplayName.ToDisplay(player.FullName), player.PhotoUrl, player.BirthDate),
            rows
                // Свежие выступления первыми; при равенстве — более поздняя заявка.
                .OrderByDescending(item => item.LastActivityUtc)
                .ThenByDescending(item => item.Row.JoinedOn)
                .Select(item =>
                {
                    var team = teams.GetValueOrDefault(item.Row.TeamId);
                    return item.Row with { TeamName = team?.Name ?? "Команда", TeamLogoUrl = team?.LogoUrl };
                })
                .ToList());
    }

    /// <summary>Лента «сейчас играют» для главного экрана витрины (doc §2.1).</summary>
    public async Task<IReadOnlyList<PublicMatchDto>> ListLiveAsync(CancellationToken cancellationToken)
    {
        var matches = await matchService.ListLiveAsync(cancellationToken);
        if (matches.Count == 0) return [];

        var stages = await LoadStagesAsync(matches, cancellationToken);
        var published = new Dictionary<Guid, bool>();
        var visible = new List<MatchDto>(matches.Count);

        foreach (var match in matches)
        {
            var stage = stages.GetValueOrDefault(match.StageId);
            if (stage is null) continue;
            if (!await IsPublishedAsync(stage.TournamentId, published, cancellationToken)) continue;

            visible.Add(match);
        }

        if (visible.Count == 0) return [];

        var teams = await GetTeamsAsync(CollectTeamIds(visible), cancellationToken);

        return visible
            .Select(match => ToPublicMatch(match, stages.GetValueOrDefault(match.StageId), teams))
            .ToList();
    }

    /// <summary>Расписание на интервал — основа полосы дат и списка соревнований.</summary>
    public async Task<IReadOnlyList<PublicMatchDto>> ListMatchesAsync(
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken)
    {
        var matches = await matchService.ListByPeriodAsync(fromUtc, toUtc, cancellationToken);
        if (matches.Count == 0) return [];

        var stages = await LoadStagesAsync(matches, cancellationToken);
        var published = new Dictionary<Guid, bool>();
        var visible = new List<MatchDto>(matches.Count);

        foreach (var match in matches)
        {
            var stage = stages.GetValueOrDefault(match.StageId);

            // Матч без этапа (старые тестовые данные) и матч неопубликованной лиги
            // в публичное расписание не попадают — иначе полоса дат считает одно,
            // а список показывает другое.
            if (stage is null) continue;
            if (!await IsPublishedAsync(stage.TournamentId, published, cancellationToken)) continue;

            visible.Add(match);
        }

        if (visible.Count == 0) return [];

        var teams = await GetTeamsAsync(CollectTeamIds(visible), cancellationToken);

        return visible
            .Select(match => ToPublicMatch(match, stages.GetValueOrDefault(match.StageId), teams))
            .ToList();
    }

    /// <summary>
    /// Дни, в которые есть матчи опубликованных лиг, с числом матчей. Граница дня — по
    /// часовому поясу зрителя (IANA, например «Europe/Moscow»), иначе вечерний матч
    /// попадёт не в тот день. Фильтр публикации тот же, что у <see cref="ListMatchesAsync"/>,
    /// чтобы счётчик на вкладке совпадал со списком матчей дня.
    /// </summary>
    public async Task<IReadOnlyList<PublicMatchDayDto>> ListMatchDaysAsync(
        string? timeZone,
        CancellationToken cancellationToken)
    {
        var zone = ResolveTimeZone(timeZone);
        var slots = await matchService.ListSlotsAsync(cancellationToken);
        if (slots.Count == 0) return [];

        var published = new Dictionary<Guid, bool>();
        var visibleStages = new HashSet<Guid>();

        foreach (var stageId in slots.Select(slot => slot.StageId).Distinct())
        {
            var stage = await stagePublicReader.GetAsync(stageId, cancellationToken);
            if (stage is null) continue;
            if (!await IsPublishedAsync(stage.TournamentId, published, cancellationToken)) continue;

            visibleStages.Add(stageId);
        }

        return slots
            .Where(slot => visibleStages.Contains(slot.StageId))
            .GroupBy(slot => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(slot.ScheduledTimeUtc, DateTimeKind.Utc),
                zone)))
            .OrderBy(group => group.Key)
            .Select(group => new PublicMatchDayDto(group.Key, group.Count()))
            .ToList();
    }

    private static TimeZoneInfo ResolveTimeZone(string? timeZone)
    {
        if (string.IsNullOrWhiteSpace(timeZone))
            return TimeZoneInfo.Utc;

        if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone))
            return zone;

        // В invariant-режиме .NET не преобразует IANA-идентификаторы браузера в имена Windows.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            var windowsId = new StringBuilder(128);
            var error = 0;
            var length = GetWindowsTimeZoneId(timeZone, timeZone.Length, windowsId, windowsId.Capacity, ref error);
            if (error <= 0 && length > 0 && length < windowsId.Capacity &&
                TimeZoneInfo.TryFindSystemTimeZoneById(windowsId.ToString(), out zone))
                return zone;
        }

        throw new DomainException($"Неизвестный часовой пояс '{timeZone}'.");
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icuin.dll", EntryPoint = "ucal_getWindowsTimeZoneID", CharSet = CharSet.Unicode,
        ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetWindowsTimeZoneId(
        string id, int length, StringBuilder windowsId, int capacity, ref int error);

    /// <summary>Опубликована ли лига турнира; результат кэшируется на время одного запроса.</summary>
    private async Task<bool> IsPublishedAsync(
        Guid tournamentId,
        Dictionary<Guid, bool> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(tournamentId, out var known))
            return known;

        var info = await tournamentReader.GetPublicInfoAsync(tournamentId, cancellationToken);
        var published = info?.IsPublished == true;
        cache[tournamentId] = published;

        return published;
    }

    private async Task EnsurePublishedAsync(
        Guid tournamentId,
        Dictionary<Guid, bool> cache,
        CancellationToken cancellationToken)
    {
        if (!await IsPublishedAsync(tournamentId, cache, cancellationToken))
            throw new NotFoundException("Турнир не опубликован.");
    }

    /// <summary>
    /// Статистика игроков — вкладка «Статистика» на витрине. Считается по одному дивизиону турнира:
    /// указанному или, по умолчанию, первому.
    /// </summary>
    public async Task<PublicTournamentStatisticsDto> GetTournamentStatisticsAsync(
        Guid tournamentId,
        Guid? divisionId,
        string? round,
        string? timeZone,
        CancellationToken cancellationToken,
        bool export = false)
    {
        var info = await tournamentReader.GetPublicInfoAsync(tournamentId, cancellationToken)
            ?? throw new NotFoundException($"Турнир '{tournamentId}' не найден.");

        // Черновики и архивные лиги не показываем: их турниры существуют, но публично скрыты.
        if (!info.IsPublished)
            throw new NotFoundException($"Турнир '{tournamentId}' не опубликован.");

        var canExport = (await GetSubscriptionAsync(info.LeagueId, cancellationToken)).CanExportStatistics;
        if (export && !canExport)
            throw new ForbiddenException("Экспорт в Excel доступен на тарифах Pro и Premium.");

        var divisions = await divisionReader.ListByTournamentAsync(tournamentId, cancellationToken);

        var selected = divisionId is { } requestedDivisionId
            ? divisions.FirstOrDefault(division => division.DivisionId == requestedDivisionId)
              ?? throw new NotFoundException($"Дивизион '{requestedDivisionId}' не найден в этом турнире.")
            : divisions.FirstOrDefault();

        var rounds = new List<PublicStatisticsRoundDto>();
        PublicStatisticsRoundDto? selectedRound = null;
        IReadOnlySet<Guid>? matchIds = null;
        if (selected is not null)
        {
            var zone = ResolveTimeZone(timeZone);
            foreach (var stageId in selected.StageIds)
            {
                var matches = await matchService.ListByStageAsync(stageId, cancellationToken);
                if (matches.Count == 0) continue;

                var stage = await stagePublicReader.GetAsync(stageId, cancellationToken);
                if (stage is null) continue;

                foreach (var (option, ids) in GroupStatisticsRounds(stage, matches, zone))
                {
                    rounds.Add(option);
                    if (option.Key == round)
                    {
                        selectedRound = option;
                        matchIds = ids.ToHashSet();
                    }
                }
            }
        }

        if (round is not null && selectedRound is null)
            throw new NotFoundException($"Тур '{round}' не найден в этом дивизионе.");

        var rows = selected is null
            ? []
            : await playerStatisticsService.GetDivisionStatisticsAsync(selected.DivisionId, cancellationToken, matchIds);

        // Фото — из модуля Players: Statistics о них не знает.
        var photos = (await GetPlayersAsync(
                rows.Select(row => row.PlayerId).Distinct().ToList(),
                cancellationToken))
            .ToDictionary(player => player.Id, player => player.PhotoUrl);

        return new PublicTournamentStatisticsDto(
            new PublicTournamentHeaderDto(
                info.Id,
                info.Name,
                info.LeagueName,
                info.LeagueSlug,
                info.LeagueLogoUrl),
            rows
                .Select(row => PublicPlayerStatisticsRowDto.From(row, photos.GetValueOrDefault(row.PlayerId)))
                .ToList(),
            selected?.DivisionId,
            divisions
                .Select(division => new PublicDivisionRefDto(division.DivisionId, division.Name, division.Order))
                .ToList(),
            rounds,
            selectedRound,
            canExport);
    }

    private static IEnumerable<(PublicStatisticsRoundDto Round, List<Guid> MatchIds)> GroupStatisticsRounds(
        StagePublicInfoDto stage,
        IReadOnlyList<MatchDto> matches,
        TimeZoneInfo zone)
    {
        // Как в rounds.ts на странице этапа: разрыв в три дня начинает новый тур.
        const int roundGapDays = 3;
        var playoff = stage.FormatType == "Playoff";
        var number = 0;
        PublicStatisticsRoundDto? round = null;
        List<Guid> matchIds = [];
        foreach (var match in matches)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(match.ScheduledTimeUtc, DateTimeKind.Utc),
                zone));
            if (round is null || day.DayNumber - round.LastDay.DayNumber >= roundGapDays)
            {
                if (round is not null)
                    yield return (round, matchIds);

                number++;
                round = new PublicStatisticsRoundDto(
                    FormattableString.Invariant($"{stage.StageId:N}:{day:yyyy-MM-dd}"),
                    stage.StageName,
                    playoff ? null : number,
                    day,
                    day);
                matchIds = [];
            }
            else if (day != round.LastDay)
            {
                round = round with { LastDay = day };
            }

            matchIds.Add(match.Id);
        }

        if (round is not null)
            yield return (round, matchIds);
    }

    private async Task<Dictionary<Guid, StagePublicInfoDto?>> LoadStagesAsync(
        IReadOnlyCollection<MatchDto> matches,
        CancellationToken cancellationToken)
    {
        var stages = new Dictionary<Guid, StagePublicInfoDto?>();

        foreach (var stageId in matches.Select(match => match.StageId).Distinct())
            stages[stageId] = await stagePublicReader.GetAsync(stageId, cancellationToken);

        return stages;
    }

    /// <summary>
    /// Игроки по списку id пачками: у PlayerService лимит на запрос (он рассчитан на админку),
    /// а дивизион или протокол легко набирают больше — 12 команд по 15 человек это уже 180.
    /// </summary>
    private async Task<List<PlayerDto>> GetPlayersAsync(
        IReadOnlyList<Guid> playerIds,
        CancellationToken cancellationToken)
    {
        var players = new List<PlayerDto>(playerIds.Count);

        foreach (var batch in playerIds.Chunk(PlayerService.MaxListLimit))
            players.AddRange(await playerService.GetByIdsAsync(batch, cancellationToken));

        return players;
    }

    private static List<Guid> CollectTeamIds(IEnumerable<MatchDto> matches) =>
        matches
            .SelectMany(match => new[] { match.HomeTeamId, match.AwayTeamId })
            .Distinct()
            .ToList();

    private async Task<IReadOnlyDictionary<Guid, TeamDto>> GetTeamsAsync(
        IReadOnlyCollection<Guid> teamIds,
        CancellationToken cancellationToken)
    {
        if (teamIds.Count == 0)
            return new Dictionary<Guid, TeamDto>();

        var teams = await teamService.GetByIdsAsync(teamIds, cancellationToken);
        return teams.ToDictionary(team => team.Id);
    }

    private static PublicLeagueDto ToPublicLeague(LeagueDto league) => new(
        league.Id,
        league.Name,
        league.Slug,
        league.Sport.ToString(),
        league.City,
        league.Region,
        league.LogoUrl,
        league.DataSource.ToString());

    private static PublicStageDto ToPublicStage(StagePublicInfoDto stage) => new(
        stage.StageId,
        stage.StageName,
        stage.StageOrder,
        stage.FormatType,
        stage.TournamentName,
        stage.TournamentId,
        stage.LeagueName,
        stage.LeagueSlug,
        stage.LeagueLogoUrl,
        stage.WinPoints,
        stage.DrawPoints,
        stage.LossPoints,
        stage.DivisionId,
        stage.DivisionName,
        stage.DivisionsCount,
        stage.QualifiersCount,
        stage.EliminatedCount);

    private static PublicStageSummaryDto ToStageSummary(StageDto stage) => new(
        stage.Id,
        stage.Order,
        stage.Name,
        stage.FormatType.ToString(),
        stage.DivisionId);

    // Единственный дивизион турнира зрителю не показываем: это технический уровень.
    private static string? DivisionLabel(StagePublicInfoDto? stage) =>
        stage is { DivisionsCount: > 1 } ? stage.DivisionName : null;

    private static PublicMatchDto ToPublicMatch(
        MatchDto match,
        StagePublicInfoDto? stage,
        IReadOnlyDictionary<Guid, TeamDto> teams)
    {
        var home = teams.GetValueOrDefault(match.HomeTeamId);
        var away = teams.GetValueOrDefault(match.AwayTeamId);

        return new PublicMatchDto(
            match.Id,
            match.Number,
            match.StageId,
            stage?.StageName ?? string.Empty,
            stage?.TournamentName ?? string.Empty,
            stage?.LeagueName ?? string.Empty,
            stage?.LeagueSlug ?? string.Empty,
            stage?.LeagueLogoUrl,
            match.HomeTeamId,
            home?.Name ?? "Хозяева",
            home?.LogoUrl,
            match.AwayTeamId,
            away?.Name ?? "Гости",
            away?.LogoUrl,
            match.Status.ToString(),
            match.HomeScore,
            match.AwayScore,
            match.CurrentPeriod,
            match.PeriodsCount,
            match.ScheduledTimeUtc,
            match.StartedAtUtc,
            match.PeriodStartedAtUtc,
            match.PausedAtUtc,
            match.PeriodPausedMilliseconds,
            match.PeriodDurationMinutes,
            DivisionLabel(stage));
    }
}
