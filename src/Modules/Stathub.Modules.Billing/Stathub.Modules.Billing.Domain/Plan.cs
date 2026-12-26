using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Billing.Domain;

public enum Plan { Start, Pro, Premium }

public sealed record PlanLimits(Plan Plan, int? ActiveLeagueLimit, bool CanManageFinance)
{
    public static PlanLimits For(Plan plan) => plan switch
    {
        Plan.Start => new(plan, 1, false),
        Plan.Pro => new(plan, 3, true),
        Plan.Premium => new(plan, null, true),
        _ => throw new DomainException("Неизвестный тариф.")
    };
}
