using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XTouch.Abstractions.Targets;

namespace XTouch.Targets.Iot;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddIotAdapter(this IServiceCollection services, IConfiguration section)
    {
        services.Configure<IotOptions>(section);
        services.AddSingleton(sp => new IotAdapter(sp.GetRequiredService<IOptions<IotOptions>>(), sp.GetRequiredService<ILogger<IotAdapter>>()));
        services.AddSingleton<ITargetAdapter>(sp => sp.GetRequiredService<IotAdapter>());
        return services;
    }
}
