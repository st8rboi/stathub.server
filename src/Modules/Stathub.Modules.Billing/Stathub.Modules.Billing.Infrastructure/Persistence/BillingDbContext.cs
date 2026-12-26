using Microsoft.EntityFrameworkCore;
using Stathub.Modules.Billing.Domain;

namespace Stathub.Modules.Billing.Infrastructure.Persistence;

public sealed class BillingDbContext(DbContextOptions<BillingDbContext> options) : DbContext(options)
{
    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("billing");
        var subscription = modelBuilder.Entity<Subscription>();
        subscription.ToTable("subscriptions");
        subscription.HasKey(s => s.Id);
        subscription.Property(s => s.Plan).HasConversion<string>().HasMaxLength(20);
        subscription.HasIndex(s => new { s.TenantId, s.Id });
    }
}
