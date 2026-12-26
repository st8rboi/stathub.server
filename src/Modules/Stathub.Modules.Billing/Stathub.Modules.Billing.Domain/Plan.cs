using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Billing.Domain;

public enum Plan { Start, Pro, Premium }

/// <summary>Стоимость всего периода для организации в рублях.</summary>
public sealed record PlanPrice(int Months, int Rubles);

public sealed record PlanLimits(
    Plan Plan, int? ActiveLeagueLimit, int? StaffLimit, IReadOnlyList<PlanPrice> Prices)
{
    public bool CanManageFinance => Plan is Plan.Pro or Plan.Premium;
    public bool CanAppointAdmins => Plan is Plan.Pro or Plan.Premium;
    public bool CanExportStatistics => Plan is Plan.Pro or Plan.Premium;
    public bool CanUseMedia => Plan == Plan.Premium;

    public static PlanLimits For(Plan plan) => plan switch
    {
        Plan.Start => new(plan, 1, 2, []),
        Plan.Pro => new(plan, 3, 10, [new(1, 990), new(6, 4990), new(12, 9900)]),
        Plan.Premium => new(plan, null, null, [new(1, 2490), new(6, 12490), new(12, 24900)]),
        _ => throw new DomainException("Неизвестный тариф.")
    };
}
