using Stathub.Modules.Leagues.Domain.Enums;
using Stathub.Modules.Leagues.Domain.ValueObjects;
using Stathub.Shared.Domain;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Leagues.Domain.Entities;

/// <summary>
/// Представляет турнир в рамках лиги, содержащий информацию о его статусе, датах проведения,
/// дивизионах и их этапах.
/// <para>
/// Структура: турнир → дивизион (независимое соревнование) → этап (круг, плей-офф) → группа.
/// Уровней в данных всегда три, даже у простого чемпионата: дивизион по умолчанию создаётся
/// вместе с турниром, а интерфейс прячет уровень, в котором один элемент.
/// </para>
/// </summary>
public sealed class Tournament : AggregateRoot
{
    /// <summary>Название дивизиона, который создаётся вместе с турниром.</summary>
    public const string DefaultDivisionName = "Основной дивизион";

    private readonly List<Division> _divisions = [];
    private readonly List<Stage> _stages = [];

    public Guid LeagueId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public DateOnly StartDate { get; private set; }
    public DateOnly? EndDate { get; private set; }
    public TournamentStatus Status { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }

    public IReadOnlyCollection<Division> Divisions => _divisions.AsReadOnly();

    /// <summary>Этапы всех дивизионов турнира; дивизион этапа — <see cref="Stage.DivisionId"/>.</summary>
    public IReadOnlyCollection<Stage> Stages => _stages.AsReadOnly();

    private Tournament()
    {
    }

    private Tournament(Guid id, Guid leagueId, string name, DateOnly startDate, DateOnly? endDate)
    {
        Id = id;
        LeagueId = leagueId;
        Name = name;
        StartDate = startDate;
        EndDate = endDate;
        Status = TournamentStatus.Scheduled;
        CreatedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Создает новый турнир в рамках лиги с указанными параметрами.
    /// </summary>
    /// <param name="leagueId"></param>
    /// <param name="name"></param>
    /// <param name="startDate"></param>
    /// <param name="endDate"></param>
    /// <returns></returns>
    /// <exception cref="DomainException"></exception>
    public static Tournament Create(Guid leagueId, string name, DateOnly startDate, DateOnly? endDate = null)
    {
        if (leagueId == Guid.Empty)
            throw new DomainException("League id обязательное поле.");

        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Tournament name обязательное поле.");

        if (endDate is not null && endDate < startDate)
            throw new DomainException("Tournament end date не может быть раньше его даты начала.");

        var tournament = new Tournament(Guid.NewGuid(), leagueId, name.Trim(), startDate, endDate);
        tournament._divisions.Add(Division.Create(tournament.Id, 1, DefaultDivisionName));

        return tournament;
    }

    public Division AddDivision(string name)
    {
        if (Status != TournamentStatus.Scheduled)
            throw new ConflictException(
                $"Дивизион может быть добавлен только к турниру со статусом {TournamentStatus.Scheduled}.");

        var division = Division.Create(Id, _divisions.Count + 1, name);
        _divisions.Add(division);
        return division;
    }

    public Division RenameDivision(Guid divisionId, string name)
    {
        var division = GetDivision(divisionId);
        division.Rename(name);
        return division;
    }

    /// <summary>
    /// Удаление дивизиона вместе с его этапами. Проверка ссылок (заявки, матчи) — на вызывающем:
    /// они живут в других модулях. Последний дивизион удалить нельзя — этапам негде было бы жить.
    /// </summary>
    public void RemoveDivision(Guid divisionId)
    {
        var division = GetDivision(divisionId);

        if (_divisions.Count == 1)
            throw new ConflictException("В турнире должен остаться хотя бы один дивизион.");

        _stages.RemoveAll(stage => stage.DivisionId == divisionId);
        _divisions.Remove(division);

        var order = 1;
        foreach (var remaining in _divisions.OrderBy(d => d.Order))
            remaining.SetOrder(order++);
    }

    private Division GetDivision(Guid divisionId) =>
        _divisions.FirstOrDefault(d => d.Id == divisionId)
        ?? throw new NotFoundException($"Дивизион '{divisionId}' не найден в турнире '{Id}'.");

    /// <summary>Изменение названия и дат турнира.</summary>
    public void Update(string name, DateOnly startDate, DateOnly? endDate)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Название турнира обязательное поле.");

        if (endDate is not null && endDate < startDate)
            throw new DomainException("Дата окончания турнира не может быть раньше даты начала.");

        Name = name.Trim();
        StartDate = startDate;
        EndDate = endDate;
    }

    /// <summary>
    /// Изменение этапа. Название меняется всегда. Правила — пока в этапе не начат ни один матч:
    /// не начатые матчи получают новый регламент (это делает вызывающий после сохранения),
    /// а очки без сыгранных матчей таблицу не меняют. В завершённом или отменённом турнире
    /// правила не меняются.
    /// </summary>
    public Stage UpdateStage(
        Guid stageId,
        string name,
        StageFormatType formatType,
        PointsRule pointsRule,
        MatchFormatRule matchFormatRule,
        int? qualifiersCount,
        int? eliminatedCount,
        bool stageHasStartedMatches,
        int? roundsCount = null)
    {
        var stage = GetStage(stageId);

        if (stage.HasDifferentRules(formatType, pointsRule, matchFormatRule))
        {
            if (Status is TournamentStatus.Completed or TournamentStatus.Cancelled)
                throw new ConflictException(
                    "Правила этапа завершённого или отменённого турнира менять нельзя. Изменить можно только название.");

            if (stageHasStartedMatches)
                throw new ConflictException(
                    "Правила этапа нельзя менять: в нём уже начаты матчи. Изменить можно только название.");
        }

        // Зоны выхода и вылета — пометки в таблице, а не правила матча: их можно менять всегда.
        stage.Update(name, formatType, pointsRule, matchFormatRule, qualifiersCount, eliminatedCount, roundsCount);
        return stage;
    }

    /// <summary>
    /// Удаление этапа. Проверка ссылок (заявки, матчи) — на вызывающем: они живут в других модулях.
    /// Оставшиеся этапы дивизиона перенумеровываются, чтобы порядок шёл без пропусков.
    /// </summary>
    public void RemoveStage(Guid stageId)
    {
        var stage = GetStage(stageId);

        _stages.Remove(stage);

        var order = 1;
        foreach (var remaining in _stages.Where(s => s.DivisionId == stage.DivisionId).OrderBy(s => s.Order))
            remaining.SetOrder(order++);
    }

    public StageGroup AddStageGroup(
        Guid stageId,
        string name,
        IReadOnlyCollection<Guid> teamIds,
        bool stageHasMatches) =>
        GetStage(stageId).AddGroup(name, teamIds, stageHasMatches);

    public StageGroup UpdateStageGroup(
        Guid stageId,
        Guid groupId,
        string name,
        IReadOnlyCollection<Guid> teamIds,
        bool stageHasMatches) =>
        GetStage(stageId).UpdateGroup(groupId, name, teamIds, stageHasMatches);

    public void RemoveStageGroup(Guid stageId, Guid groupId, bool stageHasMatches) =>
        GetStage(stageId).RemoveGroup(groupId, stageHasMatches);

    private Stage GetStage(Guid stageId) =>
        _stages.FirstOrDefault(s => s.Id == stageId)
        ?? throw new NotFoundException($"Этап '{stageId}' не найден в турнире '{Id}'.");

    public void Start()
    {
        if (Status != TournamentStatus.Scheduled)
            throw new ConflictException($"Только турнир со статусом {TournamentStatus.Scheduled} может быть запущен.");

        Status = TournamentStatus.Active;
    }

    public void Complete()
    {
        if (Status != TournamentStatus.Active)
            throw new ConflictException($"Только турнир со статусом {TournamentStatus.Active} может быть завершен.");

        Status = TournamentStatus.Completed;
    }

    public void Cancel()
    {
        if (Status == TournamentStatus.Completed)
            throw new ConflictException($"Турнир со статусом {TournamentStatus.Completed} не может быть отменен.");

        Status = TournamentStatus.Cancelled;
    }

    public Stage AddStage(
        Guid divisionId,
        string name,
        StageFormatType formatType,
        PointsRule pointsRule,
        MatchFormatRule matchFormatRule,
        int? qualifiersCount = null,
        int? eliminatedCount = null,
        int? roundsCount = null)
    {
        if (Status != TournamentStatus.Scheduled)
            throw new ConflictException($"Стадия может быть добавлена только к турниру со статусом {TournamentStatus.Scheduled}.");

        var division = GetDivision(divisionId);

        var order = _stages.Count(s => s.DivisionId == division.Id) + 1;
        var stage = Stage.Create(
            Id, division.Id, order, name, formatType, pointsRule, matchFormatRule, qualifiersCount, eliminatedCount, roundsCount);
        _stages.Add(stage);
        return stage;
    }
}
