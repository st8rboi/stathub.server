using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Stathub.Modules.Media.Infrastructure.Persistence;
using Stathub.Modules.Media.Application;

namespace Stathub.Modules.Media.Infrastructure;

public static class MediaModule
{
    public static IServiceCollection AddMediaModule(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Строка подключения 'Postgres' не настроена");
        services.AddDbContext<MediaDbContext>(options => options.UseNpgsql(connectionString,
            pg => pg.MigrationsHistoryTable("__EFMigrationsHistory_Media", "public")));

        var dataProtection = services.AddDataProtection();
        if (configuration["DataProtection:KeysPath"] is { Length: > 0 } path)
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(path));

        services.AddScoped<IBackgroundRepository, BackgroundRepository>();
        services.AddScoped<MediaBackgroundService>();
        services.AddScoped<IBroadcastRepository, BroadcastRepository>();
        services.AddScoped<BroadcastService>();
        services.AddScoped<ISchedulePostSource, SchedulePostSource>();
        services.AddScoped<SchedulePostService>();
        return services;
    }
}
