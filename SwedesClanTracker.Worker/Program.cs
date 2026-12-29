using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SwedesClanTracker-Worker";
});
builder.Services.AddSystemd();
builder.Services.AddTrackerCore(builder.Configuration);
builder.Services.AddHttpClient<ITempleProbeClient, TempleClient>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddDiscordInteractionCleanupClient();
builder.Services.AddHttpClient<IHiscoresClient, HiscoresClient>(client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IPlayerUpdateQueue, PlayerUpdateQueue>();
builder.Services.AddSingleton<AppStatusReporter>();
builder.Services.AddSingleton<TempleRosterCache>();
builder.Services.AddHostedService<TrackerWorker>();
builder.Services.AddHostedService<DiscordPromotionBotWorker>();

var host = builder.Build();
host.Run();
