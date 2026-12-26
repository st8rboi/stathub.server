using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Billing.Domain;

/// <summary>Каждое назначение сохраняется отдельно. Действует только последняя версия.</summary>
public sealed class Subscription
{
    public long Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Plan Plan { get; private set; }
    public DateTime? ExpiresAtUtc { get; private set; }
    public Guid ChangedByUserId { get; private set; }
    public DateTime ChangedAtUtc { get; private set; }

    private Subscription() { }

    public static Subscription Assign(Guid tenantId, Plan plan, DateTime? expiresAtUtc, Guid actorId, DateTime nowUtc)
    {
        if (tenantId == Guid.Empty || actorId == Guid.Empty)
            throw new DomainException("Укажите организацию и администратора.");
        if (!Enum.IsDefined(plan))
            throw new DomainException("Неизвестный тариф.");
        if (plan == Plan.Start && expiresAtUtc is not null)
            throw new DomainException("Тариф Start бессрочный.");
        if (plan != Plan.Start && (expiresAtUtc is not { Kind: DateTimeKind.Utc } || expiresAtUtc <= nowUtc
                                   || expiresAtUtc > DateTime.MaxValue.AddDays(-7)))
            throw new DomainException("Для платного тарифа нужна будущая дата окончания в UTC.");

        return new Subscription
        {
            TenantId = tenantId, Plan = plan, ExpiresAtUtc = expiresAtUtc,
            ChangedByUserId = actorId, ChangedAtUtc = nowUtc
        };
    }

    public DateTime? GraceEndsAtUtc => ExpiresAtUtc?.AddDays(7);

    public Plan EffectivePlan(DateTime nowUtc) => nowUtc >= GraceEndsAtUtc ? Plan.Start : Plan;
}
