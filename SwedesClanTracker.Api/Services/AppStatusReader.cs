using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Services;

internal static class AppStatusReader
{
    public static async Task<List<LiveStatusDto>> ReadAsync(TrackerDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        // AppStatusReporter updates metadata in place. CreatedAt is not the heartbeat;
        // a top-N by insertion time can even exclude the current Tracker row entirely.
        var rows = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == AppStatusConstants.EventType && x.Status == "OPEN")
            .OrderByDescending(x => x.Id)
            .Select(x => new { x.Id, x.MetadataJson, x.CreatedAt })
            .ToListAsync(ct);

        return rows.Select(x => ToStatus(x.Id, x.MetadataJson, x.CreatedAt, now))
            .Where(x => !x.Component.Equals("API", StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.Component, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(x => x.HeartbeatAt).First())
            .OrderBy(x => x.Component)
            .ToList();
    }

    private static LiveStatusDto ToStatus(int id, string metadataJson, DateTimeOffset createdAt, DateTimeOffset now)
    {
        var metadata = ReadMetadata(metadataJson);
        var component = Pick(metadata, "Component") ?? $"Status #{id}";
        var state = Pick(metadata, "State") ?? "Unknown";
        // Tracker error messages can include provider exception text.
        var message = state.Equals("Error", StringComparison.OrdinalIgnoreCase)
            ? "Component reported an error."
            : Pick(metadata, "Message") ?? "No status message recorded.";
        // Only this exact, fixed worker notice may replace the redacted error.
        if (component == "Tracker" && state == "Error" && Pick(metadata, "Message") == AppStatusConstants.TempleStatsOnly)
            message = AppStatusConstants.TempleStatsOnly;
        var currentPlayer = Pick(metadata, "Details.Username", "Username", "Player");
        var heartbeatAt = TryParseDate(Pick(metadata, "HeartbeatAt"));
        if (heartbeatAt > now.AddMinutes(2)) heartbeatAt = null;
        int? age = heartbeatAt is { } at ? (int)Math.Clamp((now - at).TotalSeconds, 0, int.MaxValue) : null;
        // Disabled and misconfigured Discord exit immediately after one report.
        var terminal = component.Equals("Discord", StringComparison.OrdinalIgnoreCase) &&
            (state.Equals("Disabled", StringComparison.OrdinalIgnoreCase) || state.Equals("Misconfigured", StringComparison.OrdinalIgnoreCase));
        var isStale = !age.HasValue || (!terminal && age > 120);
        var isOffline = !terminal && age > 600;

        var details = metadata
            .Where(x => !IsReservedKey(x.Key) && !IsSensitiveKey(x.Key) && !string.IsNullOrWhiteSpace(x.Value))
            .GroupBy(x => HumanizeKey(x.Key)).ToDictionary(x => x.Key, x => x.Last().Value);

        return new LiveStatusDto(component, state, message, currentPlayer, heartbeatAt, createdAt, age, isStale, isOffline, details);
    }

    private static Dictionary<string, string> ReadMetadata(string metadataJson)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return values;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                AddMetadataValue(values, prop.Name, prop.Value);
            }
        }
        catch
        {
            values["Message"] = "Status metadata could not be read.";
        }
        return values;
    }

    private static void AddMetadataValue(Dictionary<string, string> values, string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in value.EnumerateObject())
            {
                values[$"{name}.{prop.Name}"] = JsonValueToString(prop.Value);
            }
            return;
        }

        values[name] = JsonValueToString(value);
    }

    private static string JsonValueToString(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "",
            _ => value.GetRawText()
        };
    }

    private static string? Pick(Dictionary<string, string> metadata, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }

    private static DateTimeOffset? TryParseDate(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    }

    private static bool IsReservedKey(string key)
    {
        return key.Equals("Component", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("State", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Message", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("HeartbeatAt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSensitiveKey(string key)
    {
        return key.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("VerificationCode", StringComparison.OrdinalIgnoreCase);
    }

    private static string HumanizeKey(string key)
    {
        var spaced = key.Replace(".", " ").Replace("_", " ");
        return string.Join(" ", spaced.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => char.ToUpperInvariant(x[0]) + x[1..]));
    }
}
