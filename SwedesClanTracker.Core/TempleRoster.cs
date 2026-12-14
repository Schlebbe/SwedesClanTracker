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

    // One uncached, bounded observation for interactive membership decisions.
    public static async Task<IReadOnlySet<string>> FetchNormalizedAsync(HttpClient client, int groupId, CancellationToken ct)
    {
        if (groupId <= 0) throw new InvalidOperationException("Temple group ID is invalid.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync($"https://templeosrs.com/api/groupmembers.php?id={groupId}", timeout.Token);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException("Temple did not return a complete roster.", null, response.StatusCode);
        return ParseMembers(await response.Content.ReadAsStringAsync(timeout.Token))
            .Select(UsernameRules.NormalizeUsername).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static int GetGroupId(IConfiguration? configuration, bool requireExplicit = false)
    {
        var raw = configuration?["TempleOsrs:GroupId"];
        if (raw is null) return requireExplicit ? 0 : DefaultGroupId;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;
    }
}
