using System.Globalization;
using System.Text.Json;
using Discord;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

// Decode by event type. A webhook response has no channel coordinates, and a
// missing follow-up ID must never fall back to deleting the original response.
internal abstract class DiscordScheduledDelete(DateTimeOffset dueAt, DateTimeOffset retryUntil)
{
    internal const string Original = "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED";
    internal const string Followup = "DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED";

    public DateTimeOffset DueAt { get; } = dueAt;
    public DateTimeOffset RetryUntil { get; } = retryUntil;

    // Not a record: the URL/token must not appear in generated ToString output.
    internal sealed class Interaction(
        DateTimeOffset dueAt, DateTimeOffset expiresAt, ulong applicationId, string token, ulong? followupId)
        : DiscordScheduledDelete(dueAt, expiresAt)
    {
        public HttpRequestMessage CreateRequest()
        {
            var target = followupId?.ToString(CultureInfo.InvariantCulture) ?? "@original";
            var url = $"https://discord.com/api/v10/webhooks/{applicationId}/{Uri.EscapeDataString(token)}/messages/{target}";
            return new HttpRequestMessage(HttpMethod.Delete, url);
        }
    }

    internal sealed class Channel(
        DateTimeOffset dueAt, DateTimeOffset retryUntil, ulong channelId, ulong messageId, bool requiresWomAction)
        : DiscordScheduledDelete(dueAt, retryUntil)
    {
        public ulong ChannelId { get; } = channelId;
        public ulong MessageId { get; } = messageId;
        public bool RequiresWomAction { get; } = requiresWomAction;
    }

    public static DiscordScheduledDelete? Read(LifecycleEvent row)
    {
        try
        {
            var data = JsonElement.Parse(row.MetadataJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (data.ValueKind != JsonValueKind.Object || !ReadDate(data, "DeleteAfterUtc", out var due))
                return null;

            // HardDeleteAfterUtc caps the initial delay. It is not the lifetime
            // of an interaction token or permission to ignore a rate limit.
            var hardCap = due;
            if (data.TryGetProperty("HardDeleteAfterUtc", out _) &&
                !ReadDate(data, "HardDeleteAfterUtc", out hardCap))
                return null;
            if (due > hardCap) due = hardCap;

            if (row.EventType is Original or Followup)
            {
                if (!ReadId(data, "ApplicationId", out var appId) ||
                    !data.TryGetProperty("InteractionToken", out var value) || value.ValueKind != JsonValueKind.String ||
                    value.GetString() is not { } token || string.IsNullOrWhiteSpace(token) || token is "." or "..")
                    return null;

                ulong? followupId = null;
                if (row.EventType == Followup)
                {
                    if (!ReadId(data, "FollowupMessageId", out var id)) return null;
                    followupId = id;
                }

                // Discord grants 15 minutes from the interaction, not enqueue
                // time. Older payloads without a snowflake fall back to CreatedAt.
                var issued = row.CreatedAt;
                if (data.TryGetProperty("InteractionId", out _))
                {
                    if (!ReadId(data, "InteractionId", out var interactionId)) return null;
                    var timestamp = SnowflakeUtils.FromSnowflake(interactionId);
                    if (timestamp < issued) issued = timestamp;
                }

                if (data.TryGetProperty("RetryAfterUtc", out _))
                {
                    if (!ReadDate(data, "RetryAfterUtc", out var retryAfter)) return null;
                    if (retryAfter > due) due = retryAfter;
                }
                return new Interaction(due, issued.AddMinutes(15), appId, token, followupId);
            }

            if (!ReadId(data, "ChannelId", out var channelId) || !ReadId(data, "DiscordMessageId", out var messageId) ||
                data.TryGetProperty("InteractionToken", out _))
                return null;

            var requiresWomAction = false;
            if (data.TryGetProperty("Extra", out var extra))
            {
                if (extra.ValueKind != JsonValueKind.Object) return null;
                if (extra.TryGetProperty("Reason", out var reason))
                {
                    if (reason.ValueKind != JsonValueKind.String) return null;
                    requiresWomAction = row.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" &&
                        string.Equals(reason.GetString(), "wom-only-action-handled", StringComparison.OrdinalIgnoreCase);
                }
            }

            return new Channel(due, hardCap, channelId, messageId, requiresWomAction);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            // A malformed row is not a batch failure. Don't log the JSON or
            // parse exception: either can contain an interaction credential.
            return null;
        }
    }

    private static bool ReadDate(JsonElement data, string key, out DateTimeOffset date)
    {
        date = default;
        return data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetDateTimeOffset(out date);
    }

    private static bool ReadId(JsonElement data, string key, out ulong id)
    {
        id = 0;
        return data.TryGetProperty(key, out var value) &&
            (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out id) ||
             value.ValueKind == JsonValueKind.String && ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id)) &&
            id > 0;
    }
}
