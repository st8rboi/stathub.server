using Stathub.Modules.Matches.Domain.Enums;
using Stathub.Modules.Matches.Domain.Services;
using Stathub.Modules.Matches.Domain.ValueObjects;
using Stathub.Shared.Domain;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Matches.Domain.Entities;

public sealed class Match : AggregateRoot
{
    /// <summary>
    /// Короткий сквозной номер матча (1, 2, 3…) для людей — например, ссылки на трансляционный
    /// оверлей. Выдаёт база при вставке, до сохранения равен 0. Везде в API ключ — по-прежнему Id.
    /// </summary>
    public int Number { get; private set; }

    public Guid StageId { get; private set; } // Стадия (этап) турнира
    public Guid TournamentId { get; private set; } // Турнир (сезон) этапа — контекст заявок и составов
    public Guid DivisionId { get; private set; } // Дивизион этапа — граница заявок и статистики игроков
    public int? RoundNumber { get; private set; }
    public Guid? GroupId { get; private set; } // Группа кругового этапа; null — этап без групп
    public Guid HomeTeamId { get; private set; } // Первая команда
    public Guid AwayTeamId { get; private set; } // Вторая команда

    public DateTime CreatedAtUtc { get; private set; } // Создан в
    public DateTime ScheduledTimeUtc { get; private set; } // Запланирован на
    public DateTime? StartedAtUtc { get; private set; } // Реально начался в

    public MatchStatus Status { get; private set; } // Завершен, Запланирован, В процессе, Отменен

    public int HomeScore { get; private set; } // Счет первой команды
    public int AwayScore { get; private set; } // Счет второй команды

    // Снимок правил этапа на момент создания матча.
    // Читается из Stage.MatchFormatRule один раз, чтобы правка правил этапа
    // не меняла уже созданные и сыгранные матчи.
    public int PeriodsCount { get; private set; }
    public int PeriodDurationMinutes { get; private set; }
    public bool ExtraTimeEnabled { get; private set; }
    public bool PenaltyShootoutEnabled { get; private set; }
    public bool BonusGoalEnabled { get; private set; } // Разрешён ли бонусный мяч (гол за два)

    public int CurrentPeriod { get; private set; } // Текущий период; 0 — матч ещё не начат
    public DateTime? PeriodStartedAtUtc { get; private set; } // Когда начался текущий период
    public DateTime? PausedAtUtc { get; private set; } // Когда остановлена игра; null — часы идут
    public long PeriodPausedMilliseconds { get; private set; } // Сумма завершённых пауз текущего периода
    public DateTime? FinishedAtUtc { get; private set; } // Финальный свисток

    public int EventsForReview { get; private set; } // Неотменённые события с пометкой для организатора

    private Match()
    {
    }

    private Match(
        Guid id,
        Guid stageId,
        Guid tournamentId,
        Guid divisionId,
        Guid? groupId,
        Guid homeTeamId,
        Guid awayTeamId,
        DateTime scheduledTimeUtc,
        MatchFormat format)
    {
        Id = id;
        StageId = stageId;
        TournamentId = tournamentId;
        DivisionId = divisionId;
        GroupId = groupId;
        HomeTeamId = homeTeamId;
        AwayTeamId = awayTeamId;
        ScheduledTimeUtc = scheduledTimeUtc;
        CreatedAtUtc = DateTime.UtcNow;

        Status = MatchStatus.Scheduled;
        HomeScore = 0;
        AwayScore = 0;

        PeriodsCount = format.PeriodsCount;
        PeriodDurationMinutes = format.PeriodDurationMinutes;
        ExtraTimeEnabled = format.ExtraTimeEnabled;
        PenaltyShootoutEnabled = format.PenaltyShootoutEnabled;
        BonusGoalEnabled = format.BonusGoalEnabled;

        CurrentPeriod = 0;
        PeriodStartedAtUtc = null;
    }

    public static Match Create(
        Guid stageId,
        Guid tournamentId,
        Guid divisionId,
        Guid homeTeamId,
        Guid awayTeamId,
        DateTime scheduledTimeUtc,
        MatchFormat format,
        Guid? groupId = null,
        int? roundNumber = null)
    {
        if (stageId == Guid.Empty)
            throw new DomainException("StageId обязательное поле.");
        if (tournamentId == Guid.Empty)
            throw new DomainException("TournamentId обязательное поле.");
        if (divisionId == Guid.Empty)
            throw new DomainException("DivisionId обязательное поле.");
        if (groupId == Guid.Empty)
            throw new DomainException("GroupId указан некорректно.");
        if (homeTeamId == awayTeamId)
            throw new DomainException("Команда не может играть сама с собой.");
        if (homeTeamId == Guid.Empty)
            throw new DomainException("HomeTeamId обязательное поле.");
        if (awayTeamId == Guid.Empty)
            throw new DomainException("AwayTeamId обязательное поле.");
        if (scheduledTimeUtc == default)
            throw new DomainException("ScheduledTimeUtc обязательное поле.");
        if (format is null)
            throw new DomainException("Регламент матча обязателен.");

        if (roundNumber is <= 0)
            throw new DomainException("Номер круга должен быть положительным.");

        return new Match(
            Guid.NewGuid(),
            stageId,
            tournamentId,
            divisionId,
            groupId,
            homeTeamId,
            awayTeamId,
            scheduledTimeUtc,
            format) { RoundNumber = roundNumber };
    }

    /// <summary>
    /// Перенос матча и замена команд. Только пока матч не начат и по нему нет событий:
    /// протокол ссылается на команды, а судья мог уже начать вести матч офлайн.
    /// </summary>
    public void Update(
        DateTime scheduledTimeUtc,
        Guid homeTeamId,
        Guid awayTeamId,
        Guid? groupId,
        bool hasEvents)
    {
        EnsureNotStarted(hasEvents, "Изменить");

        if (scheduledTimeUtc == default)
            throw new DomainException("Время начала матча обязательно.");
        if (homeTeamId == Guid.Empty || awayTeamId == Guid.Empty)
            throw new DomainException("Обе команды обязательны.");
        if (homeTeamId == awayTeamId)
            throw new DomainException("Команда не может играть сама с собой.");

        ScheduledTimeUtc = scheduledTimeUtc;
        HomeTeamId = homeTeamId;
        AwayTeamId = awayTeamId;
        // Группа следует за командами: при замене команд матч может перейти в другую группу.
        GroupId = groupId;
    }

    /// <summary>
    /// Удалить можно только ошибочно созданный матч: не начатый и без событий.
    /// Сыгранный матч — часть таблицы и статистики.
    /// </summary>
    public void EnsureCanDelete(bool hasEvents) => EnsureNotStarted(hasEvents, "Удалить");

    /// <summary>
    /// Новый регламент этапа для ещё не начатого матча: правила этапа поменяли до первого
    /// свистка. Начатый матч доигрывается по тем правилам, с которыми его начали.
    /// </summary>
    public void ApplyFormat(MatchFormat format, bool hasEvents)
    {
        ArgumentNullException.ThrowIfNull(format);
        EnsureNotStarted(hasEvents, "Изменить регламент");

        PeriodsCount = format.PeriodsCount;
        PeriodDurationMinutes = format.PeriodDurationMinutes;
        ExtraTimeEnabled = format.ExtraTimeEnabled;
        PenaltyShootoutEnabled = format.PenaltyShootoutEnabled;
        BonusGoalEnabled = format.BonusGoalEnabled;
    }

    private void EnsureNotStarted(bool hasEvents, string action)
    {
        if (Status is not (MatchStatus.Scheduled or MatchStatus.Cancelled))
            throw new ConflictException($"{action} можно только не начатый матч.");

        if (hasEvents)
            throw new ConflictException($"{action} матч нельзя: по нему уже есть события в протоколе.");
    }

    /// <summary>Применяет событие жизненного цикла; недопустимый переход даёт DomainException.</summary>
    public void ApplyLifecycle(MatchEvent matchEvent)
    {
        var occurredAtUtc = matchEvent.EffectiveTimeUtc;

        switch (matchEvent.Type)
        {
            case MatchEventType.MatchStarted:
                Start(occurredAtUtc);
                break;
            case MatchEventType.MatchPaused:
                Stop(occurredAtUtc);
                break;
            case MatchEventType.MatchResumed:
                Resume(occurredAtUtc);
                break;
            case MatchEventType.PeriodEnded:
                EndPeriod(occurredAtUtc);
                break;
            case MatchEventType.PeriodStarted:
                StartNextPeriod(occurredAtUtc);
                break;
            case MatchEventType.MatchFinished:
                Finish(occurredAtUtc);
                break;
            default:
                throw new DomainException($"Событие '{matchEvent.Type}' не меняет статус матча.");
        }
    }

    public void Start(DateTime occurredAtUtc)
    {
        if (Status != MatchStatus.Scheduled)
            throw new DomainException(
                "Матч можно начать только из запланированного состояния.");

        Status = MatchStatus.InProgress;
        StartedAtUtc = occurredAtUtc;

        CurrentPeriod = 1;
        PeriodStartedAtUtc = occurredAtUtc;
    }

    public void Stop(DateTime occurredAtUtc)
    {
        if (Status != MatchStatus.InProgress)
            throw new DomainException(
                "Матч можно остановить только из состояния в процессе.");

        // Остановка не завершает период: судья может остановить игру внутри периода.
        Status = MatchStatus.Pause;
        PausedAtUtc = occurredAtUtc;
    }

    public void Resume(DateTime occurredAtUtc)
    {
        if (Status != MatchStatus.Pause)
            throw new DomainException(
                "Продолжить текущий период можно только после паузы.");

        Status = MatchStatus.InProgress;

        if (PausedAtUtc is { } pausedAtUtc)
            PeriodPausedMilliseconds += Math.Max(0, (long)(occurredAtUtc - pausedAtUtc).TotalMilliseconds);

        PausedAtUtc = null;
    }

    public void EndPeriod(DateTime occurredAtUtc)
    {
        if (Status is not (MatchStatus.InProgress or MatchStatus.Pause) || CurrentPeriod >= PeriodsCount)
            throw new DomainException("Перерыв можно начать только в идущем матче, если есть следующий период.");

        PausedAtUtc ??= occurredAtUtc;
        Status = MatchStatus.Halftime;
    }

    /// <summary>
    /// После перерыва часы нового периода идут с нуля. Для старых клиентов прямой переход
    /// к следующему периоду сохраняет состояние секундомера.
    /// </summary>
    public void StartNextPeriod(DateTime occurredAtUtc)
    {
        if (Status is not (MatchStatus.InProgress or MatchStatus.Pause or MatchStatus.Halftime))
            throw new DomainException(
                "Перейти к следующему периоду можно только в идущем матче.");

        if (CurrentPeriod >= PeriodsCount)
            throw new DomainException(
                $"В матче {PeriodsCount} период(ов), период {CurrentPeriod} — последний.");

        if (Status == MatchStatus.Halftime)
            Status = MatchStatus.InProgress;

        CurrentPeriod++;
        PeriodStartedAtUtc = occurredAtUtc;
        PeriodPausedMilliseconds = 0;
        PausedAtUtc = Status == MatchStatus.Pause ? occurredAtUtc : null;
    }

    /// <summary>
    /// Завершение матча. Судья завершает матч сам, поэтому неполнота периодов не блокирует
    /// завершение — правила матча намеренно минимальны (см. AGENTS.md, «Особенности домена»).
    /// Завершить можно и из паузы: судья часто сначала останавливает часы, потом свистит.
    /// </summary>
    public void Finish(DateTime occurredAtUtc)
    {
        if (Status is not (MatchStatus.InProgress or MatchStatus.Pause or MatchStatus.Halftime))
            throw new DomainException(
                "Матч можно закончить только в игре, на паузе или на перерыве.");

        if (StartedAtUtc is { } startedAtUtc && occurredAtUtc < startedAtUtc)
            throw new DomainException("Финальный свисток не может быть раньше стартового.");

        Status = MatchStatus.Finished;
        FinishedAtUtc = occurredAtUtc;
    }

    /// <summary>
    /// Отмена матча организатором: начат по ошибке (не тот матч) или не состоялся.
    /// Протокол сохраняется как есть, но отменённый матч выпадает из live, таблицы, статистики
    /// и отбытия дисквалификаций, а новые события в него не принимаются — в том числе
    /// запоздавшие из офлайн-очереди судьи. Настоящий матч создаётся заново.
    /// </summary>
    public void Cancel()
    {
        if (Status == MatchStatus.Cancelled)
            throw new ConflictException("Матч уже отменён.");

        Status = MatchStatus.Cancelled;
        PausedAtUtc = null;
    }

    /// <summary>
    /// Проверяет, что протокол открыт для судьи и статистика: после финального свистка
    /// (и у отменённого матча) он закрыт. Правку завершённого матча организатором
    /// разрешает <see cref="EnsureCanAccept"/>.
    /// </summary>
    public void EnsureEventsCanBeChanged()
    {
        if (Status == MatchStatus.Cancelled)
            throw new DomainException("Матч отменён: протокол закрыт.");

        if (Status == MatchStatus.Finished)
            throw new DomainException(
                "Матч завершён: протокол можно менять только до финального свистка.");
    }

    /// <summary>
    /// Пересчитывает проекцию счёта из протокола: источник истины — лог событий,
    /// а <see cref="HomeScore"/>/<see cref="AwayScore"/> хранят готовый результат, чтобы не
    /// суммировать события на каждый запрос (см. документацию, раздел 9).
    /// Отменённые события (на которые ссылается активный <c>EventVoided</c>) не учитываются,
    /// а автогол засчитывается сопернику команды, в чьи ворота он забит.
    /// Пока действует бонусный мяч, голы обеих команд идут за два.
    /// </summary>
    public void RebuildScoreProjection(IReadOnlyCollection<MatchEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        var voidedEventIds = new HashSet<Guid>();
        foreach (var matchEvent in events)
        {
            EnsureEventBelongsToMatch(matchEvent);

            if (matchEvent.Type == MatchEventType.EventVoided && matchEvent.TargetEventId is { } targetId)
                voidedEventIds.Add(targetId);
        }

        var bonus = BonusBall.Compute(events);
        var homeScore = 0;
        var awayScore = 0;
        var eventsForReview = 0;

        foreach (var matchEvent in events)
        {
            if (voidedEventIds.Contains(matchEvent.Id))
                continue;

            if (matchEvent.ReviewNote is not null)
                eventsForReview++;

            switch (matchEvent.Type)
            {
                case MatchEventType.Goal when matchEvent.TeamId == HomeTeamId:
                    homeScore += bonus.ValueFor(matchEvent);
                    break;
                case MatchEventType.Goal when matchEvent.TeamId == AwayTeamId:
                    awayScore += bonus.ValueFor(matchEvent);
                    break;
                case MatchEventType.OwnGoal when matchEvent.TeamId == HomeTeamId:
                    awayScore += bonus.ValueFor(matchEvent);
                    break;
                case MatchEventType.OwnGoal when matchEvent.TeamId == AwayTeamId:
                    homeScore += bonus.ValueFor(matchEvent);
                    break;
            }
        }

        HomeScore = homeScore;
        AwayScore = awayScore;
        EventsForReview = eventsForReview;
    }

    /// <summary>Может ли новое событие войти в протокол: матч открыт, команда играет в этом матче.</summary>
    /// <param name="matchEvent">Новое событие</param>
    /// <param name="organizerCorrection">
    /// Автор — организатор или админ: ему можно править протокол завершённого матча
    /// (отменить ошибочное событие, дописать забытое). Статус матча при этом не меняется:
    /// события жизненного цикла после свистка закрыты для всех.
    /// </param>
    public void EnsureCanAccept(MatchEvent matchEvent, bool organizerCorrection = false)
    {
        EnsureProtocolOpenFor(matchEvent, organizerCorrection);
        EnsureEventBelongsToMatch(matchEvent);

        if (matchEvent.Type == MatchEventType.BonusBallStarted && Status != MatchStatus.InProgress)
            throw new DomainException("Бонусный мяч можно взять только во время игры.");

        if ((matchEvent.Type == MatchEventType.BonusBallStarted || matchEvent.GoalKind == GoalKind.Bonus) && !BonusGoalEnabled)
            throw new DomainException("Бонусный мяч не предусмотрен регламентом этапа.");
    }

    private void EnsureProtocolOpenFor(MatchEvent matchEvent, bool organizerCorrection)
    {
        // Переходы статуса проверяет ApplyLifecycle; здесь — только закрытый протокол.
        if (matchEvent.IsLifecycle)
        {
            EnsureEventsCanBeChanged();
            return;
        }

        if (Status == MatchStatus.Scheduled)
        {
            EnsureAllowedBeforeKickOff(matchEvent);
            return;
        }

        if (Status == MatchStatus.Finished && (organizerCorrection || IsLateStatistic(matchEvent)))
            return;

        EnsureEventsCanBeChanged();
    }

    /// <summary>
    /// До стартового свистка голов, карточек и замен не бывает: такое событие означает, что судья
    /// забыл начать матч, а принятое оно оставило бы не начатый матч со счётом, который нельзя
    /// ни перенести, ни удалить. Статистику принимаем: статистик и судья отправляют события
    /// независимо, и удар может дойти раньше офлайн-старта судьи. Отмена до старта может
    /// касаться только такого удара (старт отменить нельзя).
    /// </summary>
    private static void EnsureAllowedBeforeKickOff(MatchEvent matchEvent)
    {
        if (matchEvent.IsStatistic || matchEvent.Type is MatchEventType.EventVoided or MatchEventType.GoalkeeperAssigned)
            return;

        throw new DomainException("Матч ещё не начат: сначала начните матч, затем отмечайте события.");
    }

    /// <summary>
    /// Статистик и судья отправляют события независимо: удар за минуту до свистка может дойти
    /// до сервера уже после финального свистка судьи. Такой удар — часть матча, его принимаем;
    /// всё, что отмечено после свистка, — нет.
    /// </summary>
    private bool IsLateStatistic(MatchEvent matchEvent) =>
        matchEvent.IsStatistic
        && Status == MatchStatus.Finished
        && FinishedAtUtc is { } finishedAtUtc
        && matchEvent.EffectiveTimeUtc <= finishedAtUtc;

    private void EnsureEventBelongsToMatch(MatchEvent matchEvent)
    {
        if (matchEvent.MatchId != Id)
            throw new DomainException("Событие относится к другому матчу.");

        if (matchEvent.TeamId is { } teamId && teamId != HomeTeamId && teamId != AwayTeamId)
            throw new DomainException("Событие относится к команде, которая не играет в этом матче.");
    }
}
