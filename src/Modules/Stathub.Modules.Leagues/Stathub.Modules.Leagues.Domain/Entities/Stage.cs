using Stathub.Modules.Leagues.Domain.Enums;
using Stathub.Modules.Leagues.Domain.ValueObjects;
using Stathub.Shared.Domain;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Leagues.Domain.Entities;

/// <summary>
/// Этап дивизиона (круг, плей-офф): формат, правила подсчёта очков, регламент матча,
/// а у кругового этапа — ещё группы и число команд, выходящих дальше.
/// </summary>
public sealed class Stage : Entity
{
    private readonly List<StageTiebreakerRule> _tiebreakerRules = [];
    private readonly List<StageGroup> _groups = [];

    public Guid TournamentId { get; private set; }
    public Guid DivisionId { get; private set; }

    /// <summary>Порядок этапа внутри дивизиона.</summary>
    public int Order { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public StageFormatType FormatType { get; private set; }
    public PointsRule PointsRule { get; private set; } = null!;
    public MatchFormatRule MatchFormatRule { get; private set; } = null!;

    /// <summary>
    /// Сколько первых команд таблицы выходит в следующий этап; при группах — из каждой группы.
    /// <c>null</c> — этап никого дальше не выводит (обычный чемпионат).
    /// </summary>
    public int? QualifiersCount { get; private set; }

    /// <summary>
    /// Сколько последних команд таблицы вылетает; при группах — из каждой группы.
    /// <c>null</c> — зоны вылета нет.
    /// </summary>
    public int? EliminatedCount { get; private set; }
    public int? RoundsCount { get; private set; }

    public IReadOnlyCollection<StageTiebreakerRule> TiebreakerRules => _tiebreakerRules.AsReadOnly();
    public IReadOnlyCollection<StageGroup> Groups => _groups.AsReadOnly();

    private Stage()
    {
    }

    private Stage(
        Guid id,
        Guid tournamentId,
        Guid divisionId,
        int order,
        string name,
        StageFormatType formatType,
        PointsRule pointsRule,
        MatchFormatRule matchFormatRule,
        int? qualifiersCount,
        int? eliminatedCount,
        int? roundsCount = null)
    {
        Id = id;
        TournamentId = tournamentId;
        DivisionId = divisionId;
        Order = order;
        Name = name;
        RoundsCount = ResolveRounds(formatType, roundsCount);
        FormatType = formatType;
        PointsRule = pointsRule;
        MatchFormatRule = matchFormatRule;
        QualifiersCount = qualifiersCount;
        EliminatedCount = eliminatedCount;
    }

    internal static Stage Create(
        Guid tournamentId,
        Guid divisionId,
        int order,
        string name,
        StageFormatType formatType,
        PointsRule pointsRule,
        MatchFormatRule matchFormatRule,
        int? qualifiersCount = null,
        int? eliminatedCount = null,
        int? roundsCount = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Stage name обязательное поле.");

        if (!Enum.IsDefined(formatType))
            throw new DomainException($"Неизвестный формат этапа '{formatType}'.");

        ArgumentNullException.ThrowIfNull(pointsRule);
        ArgumentNullException.ThrowIfNull(matchFormatRule);
        EnsureZone(formatType, qualifiersCount, "выходящих дальше");
        EnsureZone(formatType, eliminatedCount, "вылетающих");

        return new Stage(
            Guid.NewGuid(),
            tournamentId,
            divisionId,
            order,
            name.Trim(),
            formatType,
            pointsRule,
            matchFormatRule,
            qualifiersCount,
            eliminatedCount,
            roundsCount);
    }

    internal bool HasDifferentRules(
        StageFormatType formatType,
        PointsRule pointsRule,
        MatchFormatRule matchFormatRule) =>
        FormatType != formatType || PointsRule != pointsRule || MatchFormatRule != matchFormatRule;

    /// <summary>Правка этапа; когда её можно делать, решает агрегат <see cref="Tournament"/>.</summary>
    internal void Update(
        string name,
        StageFormatType formatType,
        PointsRule pointsRule,
        MatchFormatRule matchFormatRule,
        int? qualifiersCount,
        int? eliminatedCount,
        int? roundsCount = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Название этапа обязательное поле.");

        if (!Enum.IsDefined(formatType))
            throw new DomainException($"Неизвестный формат этапа '{formatType}'.");

        ArgumentNullException.ThrowIfNull(pointsRule);
        ArgumentNullException.ThrowIfNull(matchFormatRule);
        EnsureZone(formatType, qualifiersCount, "выходящих дальше");
        EnsureZone(formatType, eliminatedCount, "вылетающих");

        if (formatType != StageFormatType.Round && _groups.Count > 0)
            throw new DomainException("У этапа есть группы: сначала удалите их, затем меняйте формат на плей-офф.");

        RoundsCount = ResolveRounds(formatType, roundsCount ?? RoundsCount);
        Name = name.Trim();
        FormatType = formatType;
        QualifiersCount = qualifiersCount;
        EliminatedCount = eliminatedCount;

        // Value object заменяем, только если он действительно изменился: EF отслеживает owned-типы
        // по ссылке, и без нужды подменять их не стоит.
        if (PointsRule != pointsRule)
            PointsRule = pointsRule;

        if (MatchFormatRule != matchFormatRule)
            MatchFormatRule = matchFormatRule;
    }

    internal void SetOrder(int order) => Order = order;

    public void SetTiebreakers(IReadOnlyList<TiebreakerCriterion> criteria)
    {
        if (FormatType != StageFormatType.Round)
            throw new DomainException("Приоритет показателей задаётся только для кругового этапа.");

        if (criteria.Count != 3 || !criteria.Contains(TiebreakerCriterion.GoalDifference)
            || !criteria.Contains(TiebreakerCriterion.HeadToHead) || !criteria.Contains(TiebreakerCriterion.GoalsScored))
            throw new DomainException("Укажите разницу мячей, личные встречи и забитые мячи по одному разу.");

        if (_tiebreakerRules.OrderBy(rule => rule.Priority).Select(rule => rule.Criterion).SequenceEqual(criteria))
            return;

        _tiebreakerRules.Clear();
        for (var i = 0; i < criteria.Count; i++)
            AddTiebreakerRule(i + 1, criteria[i]);
    }

    public StageTiebreakerRule AddTiebreakerRule(int priority, TiebreakerCriterion criterion)
    {
        if (_tiebreakerRules.Any(r => r.Priority == priority))
            throw new ConflictException($"Критерий приоритета {priority} уже существует для этого этапа.");

        var rule = StageTiebreakerRule.Create(Id, priority, criterion);
        _tiebreakerRules.Add(rule);
        return rule;
    }

    /// <summary>
    /// Новая группа. Первую группу нельзя добавить, когда матчи уже есть: они созданы без группы
    /// и не попали бы ни в одну таблицу.
    /// </summary>
    internal StageGroup AddGroup(string name, IReadOnlyCollection<Guid> teamIds, bool stageHasMatches)
    {
        if (FormatType != StageFormatType.Round)
            throw new DomainException("Группы бывают только у кругового этапа.");

        if (stageHasMatches && _groups.Count == 0)
            throw new ConflictException(
                "В этапе уже есть матчи без групп: разбить его на группы можно только до создания матчей.");

        EnsureTeamsAreFree(teamIds, exceptGroupId: null);

        var group = StageGroup.Create(Id, _groups.Count + 1, name, teamIds);
        _groups.Add(group);
        return group;
    }

    /// <summary>
    /// Правка группы. Когда матчи уже есть, команды можно только добавлять: матч помнит свою
    /// группу, и убранная команда оставила бы в таблице «чужие» результаты.
    /// </summary>
    internal StageGroup UpdateGroup(Guid groupId, string name, IReadOnlyCollection<Guid> teamIds, bool stageHasMatches)
    {
        var group = GetGroup(groupId);

        if (stageHasMatches && group.TeamIds.Except(teamIds).Any())
            throw new ConflictException(
                "В этапе уже есть матчи: убирать команды из группы нельзя, можно только добавлять.");

        EnsureTeamsAreFree(teamIds, exceptGroupId: groupId);

        group.Update(name, teamIds);
        return group;
    }

    internal void RemoveGroup(Guid groupId, bool stageHasMatches)
    {
        var group = GetGroup(groupId);

        if (stageHasMatches)
            throw new ConflictException("В этапе уже есть матчи: удалить группу нельзя.");

        _groups.Remove(group);

        var order = 1;
        foreach (var remaining in _groups.OrderBy(item => item.Order))
            remaining.SetOrder(order++);
    }

    private StageGroup GetGroup(Guid groupId) =>
        _groups.FirstOrDefault(group => group.Id == groupId)
        ?? throw new NotFoundException($"Группа '{groupId}' не найдена в этапе '{Id}'.");

    private void EnsureTeamsAreFree(IReadOnlyCollection<Guid> teamIds, Guid? exceptGroupId)
    {
        ArgumentNullException.ThrowIfNull(teamIds);

        var taken = _groups
            .Where(group => group.Id != exceptGroupId)
            .SelectMany(group => group.TeamIds)
            .ToHashSet();

        if (teamIds.Any(taken.Contains))
            throw new ConflictException("Команда уже состоит в другой группе этого этапа.");
    }

    private static int? ResolveRounds(StageFormatType formatType, int? count)
    {
        if (formatType != StageFormatType.Round)
            return null;
        if (count is <= 0)
            throw new DomainException("Количество кругов должно быть положительным.");
        return count ?? 1;
    }

    /// <summary>Зона таблицы (выход дальше или вылет): только у кругового этапа и только положительная.</summary>
    private static void EnsureZone(StageFormatType formatType, int? count, string what)
    {
        if (count is null)
            return;

        if (formatType != StageFormatType.Round)
            throw new DomainException($"Число {what} команд задаётся только у кругового этапа.");

        if (count <= 0)
            throw new DomainException($"Число {what} команд должно быть положительным.");
    }
}
