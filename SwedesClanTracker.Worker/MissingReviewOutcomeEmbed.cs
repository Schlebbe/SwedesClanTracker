using System.Text.Json;
using Discord;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// A completed review is a receipt, not a copy of the pre-decision roster alert.
internal static class MissingReviewOutcomeEmbed
{
    internal static Embed FromDiscord(string username, string action, string handledBy, MissingProviderOutcomes providers) =>
        Build(username, action, handledBy, "discord", DateTimeOffset.UtcNow, providers.Temple, providers.Wom);

    internal static Embed FromWeb(LifecycleEvent applied, JsonElement metadata, string action, string handledBy, string source)
    {
        // A later review may already exist. Use only this decision's identity,
        // timestamp and observations, never a new lookup or the old alert's fields.
        var name = metadata.TryGetProperty("Player", out var player) && player.ValueKind == JsonValueKind.String
            ? player.GetString() : null;
        return Build(string.IsNullOrWhiteSpace(name) ? $"Tracker player #{applied.PlayerId}" : name,
            action, handledBy, source, applied.CreatedAt, ReadProvider(metadata, "Temple"), ReadProvider(metadata, "Wom"));
    }

    private static MissingProviderOutcome? ReadProvider(JsonElement metadata, string name)
    {
        // Legacy rows lack Providers. Do not turn absent evidence into the
        // serializer defaults (NotRequested, NotChecked) or echo arbitrary JSON.
        if (!metadata.TryGetProperty("Providers", out var providers) || providers.ValueKind != JsonValueKind.Object ||
            !providers.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("Request", out var request) || request.ValueKind != JsonValueKind.String ||
            !item.TryGetProperty("Membership", out var membership) || membership.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            var result = item.Deserialize<MissingProviderOutcome>();
            if (result is null || !Enum.IsDefined(result.Request) || !Enum.IsDefined(result.Membership)) return null;
            return result.Request switch
            {
                MissingWrite.Accepted when result.HttpStatus is not (>= 200 and < 300) => null,
                MissingWrite.Failed when result.HttpStatus is not (>= 100 and < 200 or >= 300 and < 600) => null,
                _ => result
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Embed Build(string username, string action, string handledBy, string source, DateTimeOffset at,
        MissingProviderOutcome? temple, MissingProviderOutcome? wom)
    {
        var (result, color) = action switch
        {
            "add" or "reinstate" => ("Reactivated", new Color(34, 197, 94)),
            "remove" => ("Removal recorded", new Color(239, 68, 68)),
            _ => ("Not recorded", new Color(100, 116, 139))
        };
        var card = new EmbedBuilder()
            .WithTitle("Membership review handled")
            .WithColor(color)
            .AddField("Player", username, true)
            .AddField("Tracker result", result, true)
            .AddField("Temple", temple?.Describe() ?? "Evidence unavailable")
            .AddField("Wise Old Man", wom?.Describe() ?? "Evidence unavailable")
            .WithFooter($"Handled by {handledBy} ({action}) via {source}");
        if (at != default) card.WithTimestamp(at);
        return card.Build();
    }
}
