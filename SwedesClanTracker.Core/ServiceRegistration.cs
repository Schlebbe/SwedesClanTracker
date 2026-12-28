using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SwedesClanTracker.Core;

public static class ServiceRegistration
{
    public static IServiceCollection AddTrackerCore(this IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<TrackerDbContext>(opt =>
            opt.UseNpgsql(config.GetConnectionString("DefaultConnection")));
        services.AddHttpClient<ITempleClient, TempleClient>((client, provider) =>
            new TempleClient(client, provider.GetRequiredService<ILogger<TempleClient>>(), config));
        services.AddHttpClient<IWiseOldManClient, WiseOldManClient>();
        services.AddHttpClient<IWomNameChangeClient, WiseOldManClient>();
        services.AddScoped<ITrackerSyncService, TrackerSyncService>();
        services.AddScoped<IMergeReviewService, MergeReviewService>();
        services.AddScoped<IPromotionApprovalService, PromotionApprovalService>();
        services.AddScoped<PromotionWomRecovery>();
        return services;
    }
}
