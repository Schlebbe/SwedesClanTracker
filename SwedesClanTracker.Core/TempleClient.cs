using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SwedesClanTracker.Core;

public record PlayerStatsDto(int TotalLevel, double Ehb, double Ehp, int Collections);

public interface ITempleClient
{
    Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct);
    Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct);
    Task<int?> GetPetsAsync(string username, CancellationToken ct);
}

// Best-effort identification reads must not spend the ordinary sync retry budget.
public interface ITempleProbeClient
{
    Task<PlayerStatsDto?> GetPlayerStatsOnceAsync(string username, CancellationToken ct);
    Task<int?> GetPetsOnceAsync(string username, CancellationToken ct);
}

public class TempleClient(HttpClient httpClient, ILogger<TempleClient> logger, IConfiguration? configuration = null)
    : ITempleClient, ITempleProbeClient
{
    private static readonly string[] ModeEhbKeys = ["Ehb", "Im_ehb", "Uim_ehb", "1def_ehb"];
    private static readonly string[] ModeEhpKeys = ["Ehp", "Im_ehp", "Uim_ehp", "1def_ehp"];

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3)
    ];

    public async Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct)
    {
        var groupId = TempleRoster.GetGroupId(configuration);
        if (groupId <= 0) throw new InvalidOperationException("TempleOsrs:GroupId must be a positive integer.");
        using var response = await SendWithRetryAsync($"https://templeosrs.com/api/groupmembers.php?id={groupId}", ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("Temple did not return a complete roster.");
        return TempleRoster.ParseMembers(await response.Content.ReadAsStringAsync(ct));
    }

    public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct) =>
        ReadPlayerStatsAsync(username, retry: true, ct);

    public Task<PlayerStatsDto?> GetPlayerStatsOnceAsync(string username, CancellationToken ct) =>
        ReadPlayerStatsAsync(username, retry: false, ct);

    private async Task<PlayerStatsDto?> ReadPlayerStatsAsync(string username, bool retry, CancellationToken ct)
    {
        var url = $"https://templeosrs.com/api/player_stats.php?player={Uri.EscapeDataString(username)}&bosses=1";
        var raw = retry ? await GetStringWithRetryAsync(url, ct) : await httpClient.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(raw);
        // A failed lookup can still carry parseable placeholder stats. Zeroes alone are valid.
        if (doc.RootElement.TryGetProperty("error", out var error) &&
            error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
            return null;
        if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
        int lvl = data.GetProperty("Overall_level").GetInt32();
        var ehb = ResolvePrimaryEhb(data);
        if (!ehb.HasValue) return null;
        var ehp = ResolvePrimaryEhp(data);
        if (!ehp.HasValue) return null;
        int collections = data.TryGetProperty("Collections", out var c) ? c.GetInt32() : 0;
        return new PlayerStatsDto(lvl, ehb.Value, ehp.Value, collections);
    }

    public Task<int?> GetPetsAsync(string username, CancellationToken ct) =>
        ReadPetsAsync(username, retry: true, ct);

    public Task<int?> GetPetsOnceAsync(string username, CancellationToken ct) =>
        ReadPetsAsync(username, retry: false, ct);

    private async Task<int?> ReadPetsAsync(string username, bool retry, CancellationToken ct)
    {
        var url = $"https://templeosrs.com/api/collection-log/player_collection_log.php?player={Uri.EscapeDataString(username)}&categories=all_pets";
        using var response = retry ? await SendWithRetryAsync(url, ct) : await httpClient.GetAsync(url, ct);
        if ((int)response.StatusCode == 402) return null;
        if (IsTransientStatusCode(response.StatusCode))
        {
            if (retry)
                logger.LogWarning(
                    "Temple pet lookup failed for {Username} with transient HTTP {StatusCode}; preserving stored pet count.",
                    username,
                    (int)response.StatusCode);
            return null;
        }

        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("error", out _)) return null;
        if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
        if (data.TryGetProperty("items", out var items) &&
            items.TryGetProperty("all_pets", out var pets))
        {
            return pets.ValueKind switch
            {
                JsonValueKind.Array => pets.GetArrayLength(),
                JsonValueKind.Object => pets.EnumerateObject().Count(),
                _ => null
            };
        }

        if (data.TryGetProperty("total_collections_in_response", out var total) &&
            total.ValueKind == JsonValueKind.Number &&
            total.TryGetInt32(out var count))
        {
            return count;
        }

        return null;
    }

    private async Task<string> GetStringWithRetryAsync(string url, CancellationToken ct)
    {
        Exception? lastException = null;

        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            try
            {
                return await httpClient.GetStringAsync(url, ct);
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < RetryDelays.Length && !ct.IsCancellationRequested)
            {
                lastException = ex;
                await Task.Delay(RetryDelays[attempt], ct);
            }
        }

        throw lastException ?? new HttpRequestException("Temple API request failed.");
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(string url, CancellationToken ct)
    {
        Exception? lastException = null;

        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            try
            {
                var response = await httpClient.GetAsync(url, ct);
                if (IsTransientStatusCode(response.StatusCode) &&
                    attempt < RetryDelays.Length &&
                    !ct.IsCancellationRequested)
                {
                    response.Dispose();
                    await Task.Delay(RetryDelays[attempt], ct);
                    continue;
                }

                return response;
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < RetryDelays.Length && !ct.IsCancellationRequested)
            {
                lastException = ex;
                await Task.Delay(RetryDelays[attempt], ct);
            }
        }

        throw lastException ?? new HttpRequestException("Temple API request failed.");
    }

    private static bool IsTransient(Exception ex)
    {
        if (ex is HttpRequestException) return true;
        if (ex is TimeoutException) return true;
        if (ex is TaskCanceledException) return true;
        if (ex is SocketException) return true;
        if (ex.InnerException is SocketException) return true;
        return false;
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is 408 or 429 || code >= 500;
    }

    private static double? ResolvePrimaryEhb(JsonElement data)
    {
        if (data.TryGetProperty("info", out var info) &&
            info.ValueKind == JsonValueKind.Object &&
            info.TryGetProperty("Primary_ehb", out var primaryEhbProperty) &&
            primaryEhbProperty.ValueKind == JsonValueKind.String)
        {
            var primaryEhbKey = primaryEhbProperty.GetString();
            if (!string.IsNullOrWhiteSpace(primaryEhbKey) &&
                TryReadNumericProperty(data, primaryEhbKey, out var primaryEhb))
            {
                if (primaryEhb == 0 &&
                    TryReadHighestModeEhb(data, out var nonZeroFallbackEhb) &&
                    nonZeroFallbackEhb > 0)
                {
                    return nonZeroFallbackEhb;
                }

                return primaryEhb;
            }
        }

        return TryReadHighestModeEhb(data, out var fallbackEhb) ? fallbackEhb : null;
    }

    private static double? ResolvePrimaryEhp(JsonElement data)
    {
        // Temple may report a confirmed GIM account's primary EHP as the main
        // profile ("Ehp") while also exposing the GIM-specific value.
        if (IsConfirmedGroupIronman(data) &&
            TryReadNumericProperty(data, "Gim_ehp", out var gimEhp))
        {
            return gimEhp;
        }

        if (data.TryGetProperty("info", out var info) &&
            info.ValueKind == JsonValueKind.Object)
        {
            if (info.TryGetProperty("Primary_ehp", out var primaryEhpProperty) &&
                primaryEhpProperty.ValueKind == JsonValueKind.String)
            {
                var primaryEhpKey = primaryEhpProperty.GetString();
                if (!string.IsNullOrWhiteSpace(primaryEhpKey) &&
                    TryReadNumericProperty(data, primaryEhpKey, out var primaryEhp))
                {
                    return primaryEhp;
                }
            }

            // Backward-compatible fallback if Temple only provides Primary_ehb:
            // derive the corresponding EHP key for the same build.
            if (info.TryGetProperty("Primary_ehb", out var primaryEhbProperty) &&
                primaryEhbProperty.ValueKind == JsonValueKind.String)
            {
                var primaryEhbKey = primaryEhbProperty.GetString();
                if (!string.IsNullOrWhiteSpace(primaryEhbKey))
                {
                    var derivedEhpKey = primaryEhbKey.EndsWith("_ehb", StringComparison.OrdinalIgnoreCase)
                        ? primaryEhbKey[..^4] + "_ehp"
                        : primaryEhbKey == "Ehb" ? "Ehp" : "";
                    if (!string.IsNullOrWhiteSpace(derivedEhpKey) &&
                        TryReadNumericProperty(data, derivedEhpKey, out var derivedEhp))
                    {
                        return derivedEhp;
                    }
                }
            }
        }

        if (TryReadHighestModeEhp(data, out var fallbackEhp)) return fallbackEhp;
        return TryReadNumericProperty(data, "Overall_ehp", out var overallEhp) ? overallEhp : null;
    }

    private static bool IsConfirmedGroupIronman(JsonElement data)
    {
        return data.TryGetProperty("info", out var info) &&
            info.ValueKind == JsonValueKind.Object &&
            TryReadNumericProperty(info, "GIM", out var gimMode) &&
            gimMode > 0;
    }

    private static bool TryReadHighestModeEhb(JsonElement data, out double ehb)
    {
        ehb = 0;
        var foundValue = false;

        foreach (var key in ModeEhbKeys)
        {
            if (!TryReadNumericProperty(data, key, out var value)) continue;
            if (!foundValue || value > ehb)
            {
                ehb = value;
                foundValue = true;
            }
        }

        return foundValue;
    }

    private static bool TryReadHighestModeEhp(JsonElement data, out double ehp)
    {
        ehp = 0;
        var foundValue = false;

        foreach (var key in ModeEhpKeys)
        {
            if (!TryReadNumericProperty(data, key, out var value)) continue;
            if (!foundValue || value > ehp)
            {
                ehp = value;
                foundValue = true;
            }
        }

        return foundValue;
    }

    private static bool TryReadNumericProperty(JsonElement parent, string propertyName, out double value)
    {
        value = 0;
        if (!parent.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind != JsonValueKind.Number) return false;
        return property.TryGetDouble(out value);
    }
}
