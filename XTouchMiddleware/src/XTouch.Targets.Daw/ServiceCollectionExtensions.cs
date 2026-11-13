using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XTouch.Abstractions.Targets;

namespace XTouch.Targets.Daw;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDawAdapter(this IServiceCollection services, IConfiguration section)
    {
        services.Configure<DawOptions>(section);
        services.AddSingleton(sp =>
        {
            var loggers = sp.GetRequiredService<ILoggerFactory>();
            return new DawAdapter(sp.GetRequiredService<IOptions<DawOptions>>(), sp.GetRequiredService<ILogger<DawAdapter>>(), loggers,
                platform: Platform.DawPlatform.Load(loggers));
        });
        services.AddSingleton<ITargetAdapter>(sp => sp.GetRequiredService<DawAdapter>());
        return services;
    }
}
