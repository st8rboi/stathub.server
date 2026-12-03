using Microsoft.Extensions.DependencyInjection;
using Stathub.Modules.Media.Application;

namespace Stathub.Modules.Media.Infrastructure;

public static class MediaModule
{
    public static IServiceCollection AddMediaModule(this IServiceCollection services)
    {
        services.AddScoped<ISchedulePostSource, SchedulePostSource>();
        services.AddScoped<SchedulePostService>();
        return services;
    }
}
