using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Services;

/// <summary>
/// WOM-only events require a player FK even for an untracked RSN. The owner
/// is a storage detail, not evidence that the event describes that player.
/// </summary>
internal static class WomOnlySubject
{
    // True with a null name means the subject is unknown, not the carrier.
    public static bool TryRead(string eventType, string metadataJson, out string? name)
    {
        name = null;
        var direct = eventType.StartsWith("WOM_ONLY_", StringComparison.OrdinalIgnoreCase);
        if (!direct && eventType is not ("DISCORD_POSTED_MESSAGE_MISSING" or
            "DISCORD_POST_LEASE" or "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED")) return false;

        if (string.IsNullOrWhiteSpace(metadataJson)) return direct;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return direct;
            if (direct)
            {
                name = Text(root, "Username") ?? Text(root, "Player") ?? Text(root, "NewPlayer") ?? Text(root, "NewUsername");
                return true;
            }

            // Delivery bookkeeping also uses the carrier FK. It identifies the
            // type of review, but does not contain a reliable subject name.
            return eventType switch
            {
                "DISCORD_POSTED_MESSAGE_MISSING" => string.Equals(Text(root, "CardType"), "wom-only", StringComparison.OrdinalIgnoreCase),
                "DISCORD_POST_LEASE" => Text(root, "Key")?.StartsWith("wom-only:", StringComparison.OrdinalIgnoreCase) == true,
                _ => root.TryGetProperty("Extra", out var extra) && extra.ValueKind == JsonValueKind.Object &&
                     Text(extra, "Reason")?.StartsWith("wom-only-", StringComparison.OrdinalIgnoreCase) == true
            };
        }
        catch (JsonException)
        {
            return direct;
        }
    }

    private static string? Text(JsonElement obj, string key)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String &&
                property.Value.GetString()?.Trim() is { Length: > 0 } text) return text;
        }
        return null;
    }

    public static async Task<LifecycleEvent[]> PlayerHistoryAsync(TrackerDbContext db, int playerId, int take, CancellationToken ct)
    {
        var recent = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.PlayerId == playerId && x.EventType != AppStatusConstants.EventType &&
                !x.EventType.StartsWith("WOM_ONLY_"))
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(take)
            .ToListAsync(ct);
        // Keep the existing read bound for mixed-purpose Discord rows.
        return recent.Where(x => !TryRead(x.EventType, x.MetadataJson, out _)).ToArray();
    }
}
