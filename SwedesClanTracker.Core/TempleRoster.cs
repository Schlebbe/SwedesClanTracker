using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace SwedesClanTracker.Core;

public static class TempleRoster
{
    // Keep the historical default for discovery and existing review controls only.
    // Operator commands that already required explicit configuration must still do so.
    public const int DefaultGroupId = 449;

    // Only an actual empty array proves absence. Silently dropping a malformed
    // entry would also turn a partial roster into evidence of missing players.
    public static IReadOnlyList<string> ParseMembers(string json)
    {
        var members = JsonSerializer.Deserialize<List<string>>(json);
        if (members is null || members.Any(name => UsernameRules.NormalizeUsername(name).Length == 0))
            throw new JsonException("Temple returned an invalid group roster.");
        return members;
    }

    public static int GetGroupId(IConfiguration? configuration, bool requireExplicit = false)
    {
        var raw = configuration?["TempleOsrs:GroupId"];
        if (raw is null) return requireExplicit ? 0 : DefaultGroupId;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;
    }
}
