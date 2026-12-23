using Stathub.Modules.Matches.Application.Dtos;
using Stathub.Modules.Matches.Application.Interfaces;
using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.Services;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Matches.Application;

/// <summary>
/// Приём событий протокола матча.
///
/// <para>
/// Идемпотентность: Id события генерирует клиент, поэтому повторная отправка из офлайн-очереди
/// не создаёт дублей — такие события возвращаются в <see cref="AppendEventsResultDto.DuplicateEventIds"/>.
/// </para>
/// <para>
/// Счёт — проекция лога: после приёма батча протокол переигрывается целиком
/// (<see cref="Match.RebuildScoreProjection"/>), поэтому порядок доставки событий не важен,
/// важна только их уникальность. Порядок в ответе задаёт клиентский SequenceNumber.
/// </para>
/// </summary>
public sealed class MatchEventService(
    IMatchRepository matchRepository,
    IMatchEventRepository eventRepository,
    IPlayerEligibility playerEligibility)
{
    public async Task<MatchStateDto> GetStateAsync(
        Guid matchId,
        CancellationToken cancellationToken = default)
    {
        var match = await GetMatchOrThrowAsync(matchId, cancellationToken);
        var events = await eventRepository.GetByMatchIdAsync(matchId, cancellationToken);

        return BuildState(match, events);
    }

    /// <summary>Исправление организатора: отмена оригинала и новая версия записываются вместе.</summary>
    public async Task<MatchStateDto> EditEventAsync(
        Guid matchId, Guid eventId, NewMatchEvent replacement, CancellationToken cancellationToken = default)
    {
        await using var writeScope = await eventRepository.BeginMatchWriteAsync(matchId, cancellationToken);
        var match = await GetMatchOrThrowAsync(matchId, cancellationToken);
        var existing = await eventRepository.GetByMatchIdAsync(matchId, cancellationToken);
        var eventsById = existing.ToDictionary(item => item.Id);
        if (!eventsById.TryGetValue(eventId, out var original))
            throw new NotFoundException("Событие не найдено в протоколе матча.");

        // Повтор уже принятой правки по UUID новой версии не создаёт ещё одну отмену.
        if (eventsById.ContainsKey(replacement.Id) && replacement.Id != eventId &&
            existing.Any(item => item.Type == MatchEventType.EventVoided && item.TargetEventId == eventId))
            return BuildState(match, existing);

        if ((await eventRepository.FindExistingIdsAsync([replacement.Id], cancellationToken)).Count > 0)
            throw new ConflictException("Идентификатор события уже используется.");

        var now = DateTime.UtcNow;
        var cancellation = MatchEvent.Create(Guid.NewGuid(), matchId, MatchEventType.EventVoided,
            null, null, null, eventId, "Исправлено организатором", now, existing.Max(item => item.SequenceNumber) + 1);
        EnsureVoidTargetIsValid(cancellation, eventsById);
        match.EnsureCanAccept(cancellation, organizerCorrection: true);

        var corrected = CreateCorrection(matchId, original, replacement, existing, now);
        if (corrected.IsLifecycle || corrected.Type == MatchEventType.EventVoided || corrected.TargetEventId != null)
            throw new DomainException("При исправлении нельзя менять статус матча или отменять другое событие.");
        if (original.Type == MatchEventType.BonusBallStarted || corrected.Type == MatchEventType.BonusBallStarted)
            throw new DomainException("Запуск таймера бонусного мяча нельзя редактировать.");

        match.EnsureCanAccept(corrected, organizerCorrection: true);
        await MarkIneligiblePlayersAsync(match, corrected, cancellationToken);

        List<MatchEvent> allEvents = [.. existing, cancellation, corrected];
        match.RebuildScoreProjection(allEvents);
        await eventRepository.AddRangeAsync([cancellation, corrected], cancellationToken);
        await eventRepository.SaveChangesAsync(cancellationToken);
        await writeScope.CommitAsync(cancellationToken);
        return BuildState(match, allEvents);
    }

    private static MatchEvent CreateCorrection(
        Guid matchId, MatchEvent original, NewMatchEvent replacement, IReadOnlyList<MatchEvent> existing, DateTime now)
    {
        // Часы и бонусный мяч воспроизводятся по SequenceNumber, затем по времени устройства.
        // Без переноса сохраняем точную позицию, при переносе ставим правку после события
        // на выбранной минуте, переводя время в шкалу часов его устройства.
        var at = CorrectTime(replacement.ClientTimestampUtc, TimeSpan.Zero, now);
        var anchor = at == original.EffectiveTimeUtc
            ? original
            : existing.Where(item => item.Type != MatchEventType.EventVoided && item.EffectiveTimeUtc <= at)
                .OrderBy(item => item.EffectiveTimeUtc).ThenBy(item => item.SequenceNumber).LastOrDefault()
                ?? throw new DomainException("Время события раньше начала протокола.");

        return MatchEvent.Create(replacement.Id, matchId, replacement.Type, replacement.TeamId,
            replacement.PlayerId, replacement.RelatedPlayerId, replacement.TargetEventId, replacement.Reason,
            anchor.ClientTimestampUtc + (at - anchor.EffectiveTimeUtc), anchor.SequenceNumber, at,
            replacement.ExpectedGoals, replacement.GoalKind);
    }

    /// <summary>
    /// Принимает батч событий. Судья на поле не может отменить случившееся, поэтому батч не падает
    /// целиком: повторы отбрасываются, технически невозможные события возвращаются с причиной,
    /// а всё остальное записывается одним SaveChanges вместе с пересчитанным счётом.
    /// </summary>
    /// <param name="matchId">Матч</param>
    /// <param name="incoming">События из очереди устройства</param>
    /// <param name="clientSentAtUtc">
    /// Часы устройства в момент отправки: разница с часами сервера — поправка ко времени всех
    /// событий батча. Работает и при отправке через час после матча, если часы не переводили.
    /// </param>
    /// <param name="statisticsOnly">
    /// Автор — статистик: ему доступны только события статистики и их отмена, но не голы,
    /// карточки и жизненный цикл матча. Такие события отклоняются поштучно, как и прочие отказы.
    /// </param>
    /// <param name="organizerCorrection">
    /// Автор — организатор или админ: ему доступна правка протокола завершённого матча
    /// (см. <see cref="Match.EnsureCanAccept"/>). Судье и статистику протокол после свистка закрыт.
    /// </param>
    /// <param name="cancellationToken"></param>
    public async Task<AppendEventsResultDto> AppendEventsAsync(
        Guid matchId,
        IReadOnlyList<NewMatchEvent> incoming,
        DateTime? clientSentAtUtc = null,
        bool statisticsOnly = false,
        bool organizerCorrection = false,
        CancellationToken cancellationToken = default)
    {
        if (incoming.Count == 0)
            throw new DomainException("Список событий пуст.");

        // Батчи одного матча применяются по очереди: матч и протокол читаются уже под блокировкой.
        await using var writeScope = await eventRepository.BeginMatchWriteAsync(matchId, cancellationToken);

        var match = await GetMatchOrThrowAsync(matchId, cancellationToken);

        var existing = await eventRepository.GetByMatchIdAsync(matchId, cancellationToken);
        var eventsById = existing.ToDictionary(matchEvent => matchEvent.Id);

        // Id, занятые событиями других матчей: такое событие отклоняется само, а не роняет батч.
        var takenElsewhere = await eventRepository.FindExistingIdsAsync(
            incoming.Select(item => item.Id).Where(id => !eventsById.ContainsKey(id)).Distinct().ToList(),
            cancellationToken);

        var nowUtc = DateTime.UtcNow;
        var clockOffset = clientSentAtUtc is { } sentAtUtc ? nowUtc - sentAtUtc : TimeSpan.Zero;

        var accepted = new List<MatchEvent>();
        var duplicateIds = new List<Guid>();
        var rejected = new List<RejectedEventDto>();

        // Статус меняется переходами, поэтому батч применяется в порядке, назначенном устройством.
        foreach (var item in incoming.OrderBy(item => item.SequenceNumber).ThenBy(item => item.ClientTimestampUtc))
        {
            // Проверка до правил матча: повтор уже принятого финального свистка — не ошибка.
            if (eventsById.ContainsKey(item.Id))
            {
                duplicateIds.Add(item.Id);
                continue;
            }

            if (takenElsewhere.Contains(item.Id))
            {
                rejected.Add(new RejectedEventDto(item.Id, "Событие с таким Id уже есть в протоколе другого матча."));
                continue;
            }

            try
            {
                var matchEvent = MatchEvent.Create(
                    item.Id,
                    matchId,
                    item.Type,
                    item.TeamId,
                    item.PlayerId,
                    item.RelatedPlayerId,
                    item.TargetEventId,
                    item.Reason,
                    item.ClientTimestampUtc,
                    item.SequenceNumber,
                    CorrectTime(item.ClientTimestampUtc, clockOffset, nowUtc),
                    item.ExpectedGoals,
                    item.GoalKind);

                if (statisticsOnly)
                    EnsureStatisticianMayAdd(matchEvent, eventsById);

                match.EnsureCanAccept(matchEvent, organizerCorrection);
                EnsureVoidTargetIsValid(matchEvent, eventsById);

                if (matchEvent.Type == MatchEventType.BonusBallStarted &&
                    BonusBall.Compute(eventsById.Values).IsActiveAt(matchEvent.EffectiveTimeUtc))
                    throw new DomainException("Бонусный мяч уже действует.");

                if (matchEvent.IsLifecycle)
                    match.ApplyLifecycle(matchEvent);

                await MarkIneligiblePlayersAsync(match, matchEvent, cancellationToken);

                accepted.Add(matchEvent);
                eventsById.Add(matchEvent.Id, matchEvent);
            }
            catch (DomainException exception)
            {
                rejected.Add(new RejectedEventDto(item.Id, exception.Message));
            }
        }

        var allEvents = existing.Concat(accepted).ToList();

        if (accepted.Count > 0)
        {
            match.RebuildScoreProjection(allEvents);

            await eventRepository.AddRangeAsync(accepted, cancellationToken);
            // Матч и события живут в одном DbContext, поэтому одно сохранение на оба агрегата.
            await eventRepository.SaveChangesAsync(cancellationToken);
        }

        await writeScope.CommitAsync(cancellationToken);

        return new AppendEventsResultDto(
            accepted.Select(matchEvent => matchEvent.Id).ToList(),
            duplicateIds,
            rejected,
            BuildState(match, allEvents));
    }

    /// <summary>Будущего времени быть не может: это значит, что часы перевели во время матча.</summary>
    private static DateTime CorrectTime(DateTime clientTimeUtc, TimeSpan clockOffset, DateTime nowUtc)
    {
        var corrected = clientTimeUtc + clockOffset;
        return corrected > nowUtc ? nowUtc : corrected;
    }

    /// <summary>
    /// Дисквалифицированный или не заявленный за команду игрок на поле — факт, который судья
    /// не может отменить, а список дисквалификаций и состав у него могли устареть без связи.
    /// Событие принимается с пометкой, разбирается организатор. Проверка — по БД на каждый
    /// батч, снятие дисквалификации и дозаявка действуют сразу.
    /// </summary>
    private async Task MarkIneligiblePlayersAsync(
        Match match,
        MatchEvent matchEvent,
        CancellationToken cancellationToken)
    {
        if (matchEvent.TeamId is not { } teamId)
            return;

        var onDate = DateOnly.FromDateTime(matchEvent.EffectiveTimeUtc);
        var notes = new List<string>();

        foreach (var playerId in new[] { matchEvent.PlayerId, matchEvent.RelatedPlayerId })
        {
            if (playerId is not { } id)
                continue;

            var left = await playerEligibility.GetBanLeftAsync(match.TournamentId, id, cancellationToken);

            if (left is not null)
                notes.Add(left == int.MaxValue
                    ? "Участвовал игрок с бессрочной дисквалификацией."
                    : $"Участвовал дисквалифицированный игрок: осталось матчей — {left}.");

            if (!await playerEligibility.IsRegisteredAsync(match.TournamentId, teamId, id, onDate, cancellationToken))
                notes.Add("Игрок не заявлен за команду на дату матча.");
        }

        if (notes.Count > 0)
            matchEvent.MarkForReview(string.Join(" ", notes.Distinct()));
    }

    /// <summary>
    /// Статистик не управляет матчем: он отмечает удары, фолы и угловые и может отменить
    /// только такое же событие статистики (например, случайное нажатие).
    /// </summary>
    private static void EnsureStatisticianMayAdd(
        MatchEvent matchEvent,
        IReadOnlyDictionary<Guid, MatchEvent> eventsById)
    {
        if (matchEvent.IsStatistic)
            return;

        if (matchEvent.Type == MatchEventType.EventVoided
            && matchEvent.TargetEventId is { } targetId
            && eventsById.TryGetValue(targetId, out var target)
            && target.IsStatistic)
            return;

        throw new DomainException("Статистик может отмечать только удары, фолы и угловые и отменять их.");
    }

    private static void EnsureVoidTargetIsValid(
        MatchEvent matchEvent,
        IReadOnlyDictionary<Guid, MatchEvent> eventsById)
    {
        if (matchEvent.Type != MatchEventType.EventVoided)
            return;

        // Наличие TargetEventId уже проверено в MatchEvent.Create.
        if (!eventsById.TryGetValue(matchEvent.TargetEventId!.Value, out var target))
            throw new DomainException("Отменяемое событие не найдено в протоколе матча.");

        if (target.Type == MatchEventType.EventVoided)
            throw new DomainException("Нельзя отменить событие отмены: отмена — часть протокола, а не состояние.");

        if (target.IsLifecycle)
            throw new DomainException("Смену статуса матча отменить нельзя.");

        if (eventsById.Values.Any(other => other.Type == MatchEventType.EventVoided && other.TargetEventId == target.Id))
            throw new DomainException("Событие уже отменено.");
    }

    private static MatchStateDto BuildState(Match match, IReadOnlyCollection<MatchEvent> events)
    {
        var voidedEventIds = events
            .Where(matchEvent => matchEvent.Type == MatchEventType.EventVoided && matchEvent.TargetEventId is not null)
            .Select(matchEvent => matchEvent.TargetEventId!.Value)
            .ToHashSet();

        var bonus = BonusBall.Compute(events);
        var activeBonus = match.Status is MatchStatus.InProgress or MatchStatus.Pause
            && bonus.TeamId is { } teamId && bonus.IsActiveAt(match.PausedAtUtc ?? DateTime.UtcNow)
            ? new BonusBallDto(teamId, bonus.ExpiresAtUtc)
            : null;

        var eventDtos = events
            .OrderBy(matchEvent => matchEvent.SequenceNumber)
            .ThenBy(matchEvent => matchEvent.ClientTimestampUtc)
            .Select(item => MatchEventDto.From(item, voidedEventIds,
                item.Type is MatchEventType.Goal or MatchEventType.OwnGoal ? bonus.ValueFor(item) : null))
            .ToList();

        var statistics = MatchStatistics.Compute(match.HomeTeamId, match.AwayTeamId, events);

        return new MatchStateDto(
            MatchDto.From(match),
            eventDtos,
            MatchStatisticsDto.From(statistics),
            !statistics.IsEmpty,
            activeBonus);
    }

    private async Task<Match> GetMatchOrThrowAsync(Guid matchId, CancellationToken cancellationToken) =>
        await matchRepository.GetByIdAsync(matchId, cancellationToken)
        ?? throw new NotFoundException($"Матч '{matchId}' не найден.");
}
