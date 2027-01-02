using Stathub.Modules.Matches.Application.Interfaces;
using Stathub.Modules.Matches.Application.Dtos;
using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.Services;
using Stathub.Modules.Matches.Domain.ValueObjects;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Matches.Application;

public sealed class MatchService(
    IMatchRepository repository,
    IMatchEventRepository eventRepository,
    IMatchFormatProvider matchFormatProvider)
{
    #region Базовые методы
    /// <summary>
    /// Создаёт матч и снимает в него правила этапа (регламент матча).
    /// Снимок делается один раз здесь: дальнейшая правка правил этапа
    /// уже не влияет на созданный матч.
    /// </summary>
    /// <param name="stageId">Стадия (этап) турнира, из которой берутся правила</param>
    /// <param name="homeTeamId"></param>
    /// <param name="awayTeamId"></param>
    /// <param name="roundNumber">Номер круга в шахматке.</param>
    /// <param name="scheduledTimeUtc"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<Guid> CreateMatchAsync(
        Guid stageId,
        Guid homeTeamId,
        Guid awayTeamId,
        DateTime scheduledTimeUtc,
        CancellationToken cancellationToken = default,
        int? roundNumber = null)
    {
        var stageFormat = await matchFormatProvider.GetByStageIdAsync(stageId, cancellationToken);

        var matchFormat = MatchFormat.Create(
            periodsCount: stageFormat.PeriodsCount,
            periodDurationMinutes: stageFormat.PeriodDurationMinutes,
            extraTimeEnabled: stageFormat.ExtraTimeEnabled,
            penaltyShootoutEnabled: stageFormat.PenaltyShootoutEnabled,
            bonusGoalEnabled: stageFormat.BonusGoalEnabled);

        var match = Match.Create(
            stageId,
            stageFormat.TournamentId,
            stageFormat.DivisionId,
            homeTeamId,
            awayTeamId,
            scheduledTimeUtc,
            matchFormat,
            ResolveGroup(stageFormat, homeTeamId, awayTeamId),
            roundNumber);

        await repository.AddAsync(match, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);

        return match.Id;
    }

    public async Task<MatchDto> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        MatchDto.From(await GetOrThrowAsync(id, cancellationToken));

    /// <summary>Id матча по короткому сквозному номеру (ссылка на оверлей трансляции).</summary>
    public async Task<Guid> GetIdByNumberAsync(int number, CancellationToken cancellationToken = default)
    {
        var match = await repository.GetByNumberAsync(number, cancellationToken)
            ?? throw new NotFoundException($"Матч №{number} не найден.");
        return match.Id;
    }

    /// <summary>
    /// Матчи этапа в порядке расписания. Ближайший матч — первый в списке.
    /// </summary>
    /// <param name="stageId">Этап турнира, матчи которого нужно вернуть</param>
    /// <param name="cancellationToken"></param>
    public async Task<IReadOnlyList<MatchDto>> ListByStageAsync(
        Guid stageId,
        CancellationToken cancellationToken = default)
    {
        if (stageId == Guid.Empty)
            throw new DomainException("StageId обязательное поле.");

        var matches = await repository.GetByStageIdAsync(stageId, cancellationToken);

        return matches
            .OrderBy(match => match.ScheduledTimeUtc)
            .Select(MatchDto.From)
            .ToList();
    }

    /// <summary>
    /// Матчи команды во всех этапах в порядке расписания — публичная страница команды.
    /// </summary>
    public async Task<IReadOnlyList<MatchDto>> ListByTeamAsync(
        Guid teamId,
        CancellationToken cancellationToken = default)
    {
        if (teamId == Guid.Empty)
            throw new DomainException("TeamId обязательное поле.");

        var matches = await repository.GetByTeamIdAsync(teamId, cancellationToken);

        return matches
            .OrderBy(match => match.ScheduledTimeUtc)
            .Select(MatchDto.From)
            .ToList();
    }

    /// <summary>
    /// Матчи, которые идут прямо сейчас (в процессе или на паузе) — публичная live-лента.
    /// </summary>
    public async Task<IReadOnlyList<MatchDto>> ListLiveAsync(CancellationToken cancellationToken = default)
    {
        var matches = await repository.GetByStatusAsync(
            [MatchStatus.InProgress, MatchStatus.Pause, MatchStatus.Halftime],
            cancellationToken);

        return matches
            .OrderBy(match => match.ScheduledTimeUtc)
            .Select(MatchDto.From)
            .ToList();
    }

    /// <summary>Матчи по идентификаторам: используется «моими матчами» судьи.</summary>
    public async Task<IReadOnlyList<MatchDto>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        var matches = await repository.GetByIdsAsync(ids, cancellationToken);
        return matches.Select(MatchDto.From).ToList();
    }

    /// <summary>Расписание на интервал: публичная витрина группирует матчи по дням на клиенте.</summary>
    public async Task<IReadOnlyList<MatchDto>> ListByPeriodAsync(
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default)
    {
        if (toUtc <= fromUtc)
            throw new DomainException("Конец периода должен быть позже начала.");

        var matches = await repository.GetByPeriodAsync(fromUtc, toUtc, cancellationToken);

        return matches.Select(MatchDto.From).ToList();
    }

    /// <summary>
    /// Матчи турнира на указанный период для публикации расписания.
    /// </summary>
    public async Task<IReadOnlyList<MatchDto>> ListTournamentScheduleAsync(
        Guid tournamentId,
        DateTime fromUtc,
        DateTime beforeUtc,
        CancellationToken cancellationToken = default)
    {
        var matches = await repository.GetByPeriodAsync(fromUtc, beforeUtc, cancellationToken);
        return matches
            .Where(match => match.TournamentId == tournamentId && match.Status != MatchStatus.Cancelled)
            .Select(MatchDto.From)
            .ToArray();
    }

    /// <summary>
    /// Сколько матчей команда доиграла в турнире после <paramref name="afterUtc"/> (и до
    /// <paramref name="beforeUtc"/>, если задано): отбытие дисквалификации. Считается по финальному
    /// свистку, а не по расписанию — матч, в котором игрок получил красную, сыгран до выдачи и
    /// в отбытие не идёт, а перенесённый матч, доигранный после выдачи, идёт.
    /// </summary>
    public Task<int> CountFinishedTeamMatchesAsync(
        Guid tournamentId,
        Guid teamId,
        DateTime afterUtc,
        DateTime? beforeUtc,
        CancellationToken cancellationToken = default) =>
        repository.CountFinishedAsync(tournamentId, teamId, afterUtc, beforeUtc, cancellationToken);

    /// <summary>Этап и время начала всех матчей: витрина строит из них полосу дней с матчами.</summary>
    public Task<IReadOnlyList<MatchSlotDto>> ListSlotsAsync(CancellationToken cancellationToken = default) =>
        repository.GetSlotsAsync(cancellationToken);

    /// <summary>Перенос и замена команд у не начатого матча без событий.</summary>
    public async Task<MatchDto> UpdateAsync(
        Guid id,
        DateTime scheduledTimeUtc,
        Guid homeTeamId,
        Guid awayTeamId,
        CancellationToken cancellationToken = default)
    {
        var match = await GetOrThrowAsync(id, cancellationToken);

        // Группа пересчитывается по новым командам: при замене матч может перейти в другую группу.
        var stageFormat = await matchFormatProvider.GetByStageIdAsync(match.StageId, cancellationToken);

        match.Update(
            scheduledTimeUtc,
            homeTeamId,
            awayTeamId,
            ResolveGroup(stageFormat, homeTeamId, awayTeamId),
            await HasEventsAsync(id, cancellationToken));
        await repository.SaveChangesAsync(cancellationToken);

        return MatchDto.From(match);
    }

    /// <summary>
    /// Отмена матча организатором (начат по ошибке или не состоялся): протокол остаётся,
    /// матч выпадает из live, таблицы, статистики и отбытия дисквалификаций.
    /// </summary>
    public async Task<MatchDto> CancelAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // Под той же блокировкой, что и приём событий: батч судьи не должен перезаписать отмену.
        await using var writeScope = await eventRepository.BeginMatchWriteAsync(id, cancellationToken);

        var match = await GetOrThrowAsync(id, cancellationToken);
        match.Cancel();

        await repository.SaveChangesAsync(cancellationToken);
        await writeScope.CommitAsync(cancellationToken);

        return MatchDto.From(match);
    }

    /// <summary>
    /// Проверка до удаления: вызывающий сначала убеждается, что матч можно удалить,
    /// и только потом трогает связанные данные других модулей (взносы).
    /// </summary>
    public async Task EnsureCanDeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var match = await GetOrThrowAsync(id, cancellationToken);
        match.EnsureCanDelete(await HasEventsAsync(id, cancellationToken));
    }

    /// <summary>Удаление ошибочно созданного матча: не начатого и без событий.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var match = await GetOrThrowAsync(id, cancellationToken);
        match.EnsureCanDelete(await HasEventsAsync(id, cancellationToken));

        repository.Remove(match);
        await repository.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Переносит текущие правила этапа в его не начатые матчи (снимок регламента делается при
    /// создании матча, а правила этапа разрешено менять до первого начатого матча).
    /// Начатые и сыгранные матчи не трогаются: они идут по правилам, с которыми начались.
    /// </summary>
    public async Task ApplyStageFormatAsync(Guid stageId, CancellationToken cancellationToken = default)
    {
        var matches = await repository.GetByStageIdAsync(stageId, cancellationToken);
        if (matches.Count == 0)
            return;

        var stageFormat = await matchFormatProvider.GetByStageIdAsync(stageId, cancellationToken);
        var format = MatchFormat.Create(
            periodsCount: stageFormat.PeriodsCount,
            periodDurationMinutes: stageFormat.PeriodDurationMinutes,
            extraTimeEnabled: stageFormat.ExtraTimeEnabled,
            penaltyShootoutEnabled: stageFormat.PenaltyShootoutEnabled,
            bonusGoalEnabled: stageFormat.BonusGoalEnabled);

        foreach (var match in matches.Where(match => match.Status == MatchStatus.Scheduled))
        {
            if (!await HasEventsAsync(match.Id, cancellationToken))
                match.ApplyFormat(format, hasEvents: false);
        }

        await repository.SaveChangesAsync(cancellationToken);
    }

    #endregion

    #region Вспомогательные методы
    // Любое событие в логе (включая отменённые) — признак того, что матч уже вели.
    private async Task<bool> HasEventsAsync(Guid matchId, CancellationToken cancellationToken) =>
        (await eventRepository.GetByMatchIdAsync(matchId, cancellationToken)).Count > 0;

    private async Task<Match> GetOrThrowAsync(Guid id, CancellationToken cancellationToken) =>
        await repository.GetByIdAsync(id, cancellationToken)
        ?? throw new NotFoundException($"Матч '{id}' не найден.");

    // Правила этапа читаются через интерфейс потребителя (IMatchFormatProvider), реализацию даёт
    // модуль Leagues. Тот же вызов отдаёт турнир, дивизион и группы этапа.
    private static Guid? ResolveGroup(MatchFormatDto stageFormat, Guid homeTeamId, Guid awayTeamId) =>
        MatchGroupResolver.Resolve(
            stageFormat.Groups
                .Select(group => (group.GroupId, (IReadOnlyCollection<Guid>)group.TeamIds))
                .ToList(),
            homeTeamId,
            awayTeamId);
    #endregion
}
