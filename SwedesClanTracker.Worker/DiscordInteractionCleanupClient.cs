namespace SwedesClanTracker.Worker;

public static class DiscordInteractionCleanupClient
{
    internal const string Name = "DiscordInteractionCleanup";

    public static IHttpClientBuilder AddDiscordInteractionCleanupClient(this IServiceCollection services) =>
        services.AddHttpClient(Name, client => client.Timeout = TimeSpan.FromSeconds(10))
            // The credential is a URI path segment. Header redaction isn't enough.
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });
}
