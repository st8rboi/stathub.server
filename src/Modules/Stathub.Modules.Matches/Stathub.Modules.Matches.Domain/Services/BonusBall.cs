using Stathub.Modules.Matches.Domain.Entities;
using Stathub.Modules.Matches.Domain.Enums;

namespace Stathub.Modules.Matches.Domain.Services;

/// <summary>Проекция протокола. Во время паузы срок сравнивается с моментом остановки часов.</summary>
public sealed class BonusBall
{
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(3);
    private readonly HashSet<Guid> doubled = [];
    public Guid? TeamId { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }

    public bool IsActiveAt(DateTime at) => TeamId.HasValue && at < ExpiresAtUtc;

    // Старые протоколы содержат GoalKind.Bonus. Один гол никогда не даёт больше двух очков.
    public int ValueFor(MatchEvent item) => doubled.Contains(item.Id) ? 2 : item.ScoreValue;

    public static BonusBall Compute(IReadOnlyCollection<MatchEvent> events)
    {
        var bonus = new BonusBall();
        if (!events.Any(item => item.Type == MatchEventType.BonusBallStarted))
            return bonus;

        var voided = events.Where(item => item.Type == MatchEventType.EventVoided)
            .Select(item => item.TargetEventId).ToHashSet();
        DateTime? pausedAt = null;
        foreach (var item in events.OrderBy(item => item.SequenceNumber).ThenBy(item => item.ClientTimestampUtc))
        {
            if (voided.Contains(item.Id))
                continue;

            var at = item.EffectiveTimeUtc;
            switch (item.Type)
            {
                case MatchEventType.PeriodEnded:
                case MatchEventType.PeriodStarted: // Старые клиенты переходят к следующему тайму напрямую.
                case MatchEventType.MatchFinished:
                    bonus.TeamId = null;
                    pausedAt = null;
                    break;
                case MatchEventType.MatchPaused:
                    pausedAt ??= at;
                    break;
                case MatchEventType.MatchResumed:
                    if (pausedAt is { } stopped && bonus.IsActiveAt(stopped) && at > stopped)
                        bonus.ExpiresAtUtc += at - stopped;
                    pausedAt = null;
                    break;
                case MatchEventType.BonusBallStarted:
                    if (!bonus.IsActiveAt(pausedAt ?? at))
                    {
                        bonus.TeamId = item.TeamId;
                        bonus.ExpiresAtUtc = at + Duration;
                    }
                    break;
                case MatchEventType.Goal:
                case MatchEventType.OwnGoal:
                    if (!bonus.IsActiveAt(pausedAt ?? at))
                        break;

                    bonus.doubled.Add(item.Id);
                    // У автогола TeamId указывает на команду, забившую в свои ворота.
                    var scoredForOwner = item.Type == MatchEventType.OwnGoal
                        ? item.TeamId != bonus.TeamId
                        : item.TeamId == bonus.TeamId;
                    if (scoredForOwner)
                        bonus.TeamId = null;
                    break;
            }
        }

        return bonus;
    }
}
