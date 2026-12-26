using Stathub.Modules.Billing.Domain;
using Stathub.Shared.Exceptions;
using Xunit;

namespace Stathub.WebApi.IntegrationTests;

public sealed class SubscriptionTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Subscription Assign(Plan plan, DateTime? end) =>
        Subscription.Assign(Guid.NewGuid(), plan, end, Guid.NewGuid(), Now);

    [Theory]
    [InlineData(Plan.Start, 2, false, false)]
    [InlineData(Plan.Pro, 10, true, false)]
    [InlineData(Plan.Premium, null, true, true)]
    public void Limits_MatchPlan(Plan plan, int? staff, bool paid, bool media)
    {
        var limits = PlanLimits.For(plan);
        Assert.Equal(staff, limits.StaffLimit);
        Assert.Equal(paid, limits.CanAppointAdmins);
        Assert.Equal(paid, limits.CanExportStatistics);
        Assert.Equal(media, limits.CanUseMedia);
        if (!paid) Assert.Empty(limits.Prices);
        else
        {
            Assert.Equal(new[] { 1, 6, 12 }, limits.Prices.Select(p => p.Months));
            Assert.Equal(plan == Plan.Pro ? new[] { 990, 4990, 9900 } : new[] { 2490, 12490, 24900 },
                limits.Prices.Select(p => p.Rubles));
        }
    }

    [Fact]
    public void Start_IsPerpetualAndReadOnlyForFinance()
    {
        var subscription = Assign(Plan.Start, null);
        Assert.Equal(Plan.Start, subscription.EffectivePlan(Now.AddYears(10)));
        Assert.Null(subscription.GraceEndsAtUtc);
        Assert.Equal(1, PlanLimits.For(Plan.Start).ActiveLeagueLimit);
        Assert.False(PlanLimits.For(Plan.Start).CanManageFinance);
        Assert.Throws<DomainException>(() => Assign(Plan.Start, Now.AddDays(1)));
        Assert.Throws<DomainException>(() => Assign((Plan)99, null));
    }

    [Theory]
    [InlineData(Plan.Pro, 3)]
    [InlineData(Plan.Premium, null)]
    public void Paid_RequiresFutureExpiryAndFallsBackAfterSevenDays(Plan plan, int? limit)
    {
        Assert.Throws<DomainException>(() => Assign(plan, null));
        Assert.Throws<DomainException>(() => Assign(plan, Now));
        Assert.Throws<DomainException>(() => Assign(plan, Now.AddDays(-1)));
        var end = Now.AddMonths(1);
        var subscription = Assign(plan, end);
        Assert.Equal(limit, PlanLimits.For(plan).ActiveLeagueLimit);
        Assert.True(PlanLimits.For(plan).CanManageFinance);
        Assert.Equal(plan, subscription.EffectivePlan(end));
        Assert.Equal(plan, subscription.EffectivePlan(end.AddDays(7).AddTicks(-1)));
        Assert.Equal(Plan.Start, subscription.EffectivePlan(end.AddDays(7)));
    }
}
