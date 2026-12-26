using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Stathub.Modules.Billing.Application;
using Stathub.Modules.Billing.Infrastructure.Persistence;

namespace Stathub.Modules.Billing.Infrastructure;

public static class BillingModule
{
    public static IServiceCollection AddBillingModule(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Строка подключения 'Postgres' не настроена.");

        services.AddDbContext<BillingDbContext>(options => options.UseNpgsql(
            connectionString, pg => pg.MigrationsHistoryTable("__EFMigrationsHistory_Billing", "public")));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IBillingRepository, BillingRepository>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionAccess>(sp => sp.GetRequiredService<SubscriptionService>());
        return services;
    }
}
