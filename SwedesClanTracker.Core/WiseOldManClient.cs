using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualBasic.FileIO;

namespace SwedesClanTracker.Core;

/// <summary>What WOM has stored for a group member, and when it was last updated.</summary>
public sealed record WomMemberActivity(string Username, string Role, long Xp, DateTimeOffset? LastUpdated);

public interface IWiseOldManClient
{
    Task<string?> GetMemberRoleAsync(string username, CancellationToken ct);
    /// <summary>
    /// Reads a member role from a successful, current Wise Old Man roster fetch.
    /// Implementations must not use a stale or cached snapshot to answer this call.
    /// Implementations that do not support authoritative observations fail closed
    /// instead of forwarding a cached role lookup.
    /// </summary>
    Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct) =>
        throw new NotSupportedException("Fresh Wise Old Man role observations are not supported by this client.");
    // Missing-member decisions must examine every equivalent roster key, not
    // inherit an exact-key miss or a cached snapshot as proof of absence.
    Task<IReadOnlyDictionary<string, string>> GetMemberRolesFreshAsync(CancellationToken ct) =>
        throw new NotSupportedException("Fresh Wise Old Man roster observations are not supported by this client.");
    Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct);
    // From the same cached group export as the roles, so it costs no request of its own.
    Task<IReadOnlyList<WomMemberActivity>> GetMemberActivityAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WomMemberActivity>>([]);
    // Reconciliation may reuse a valid snapshot but not an expired snapshot on failure.
    // Implementations with stale fallback must override these defaults.
    Task<IReadOnlyDictionary<string, string>> GetMemberRolesForReconciliationAsync(CancellationToken ct) =>
        GetMemberRolesAsync(ct);
    Task<string?> GetMemberRoleForReconciliationAsync(string username, CancellationToken ct) =>
        GetMemberRoleAsync(username, ct);
    async Task<bool> IsMemberForReconciliationAsync(string username, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(await GetMemberRoleAsync(username, ct));
    Task<bool> IsImpAccountAsync(string username, CancellationToken ct);
    // Bind one possible update to a fresh observation, without reading the full
    // roster twice. Implementations without a fresh read fail closed by default.
    async Task<WomRoleCheck> CheckRoleForUpdateAsync(string username, CancellationToken ct) =>
        new(await GetMemberRoleFreshAsync(username, ct),
            (role, token) => UpdateMemberRoleAsync(username, role, token));

    Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true);
    Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct);
    Task InvalidateCacheAsync(CancellationToken ct);
}

public sealed record WomRoleUpdateResult(
    bool Success,
    int HttpStatus,
    string Details,
    string? UpdatedRole,
    int? WomPlayerId,
    string? DisplayName)
{
    internal bool NotSent { get; init; }

    public static WomRoleUpdateResult Blocked(string details) =>
        new(false, 0, details, null, null, null) { NotSent = true };
}

// A single-use observation for one username. Callers may impose stronger
// conditions (e.g. the operator's displayed role), never relax the base rule.
public sealed class WomRoleCheck
{
    private Func<string, CancellationToken, Task<WomRoleUpdateResult>>? send;
    public string? Role { get; }
    public bool CanWrite => RankRules.IsKnownClanRank(Role ?? "") || RankRules.IsWomMember(Role);

    // Imp is an explicit command target only from an existing clan rank.
    public bool CanWriteTo(string target) => CanWrite &&
        (RankRules.IsKnownClanRank(target) ||
         (!RankRules.IsWomMember(Role) && string.Equals(target, "imp", StringComparison.OrdinalIgnoreCase)));

    internal WomRoleCheck(string? role, Func<string, CancellationToken, Task<WomRoleUpdateResult>> send)
    {
        Role = string.IsNullOrWhiteSpace(role) ? null : RankRules.NormalizeRankName(role);
        this.send = send;
    }

    public async Task<WomRoleUpdateResult> UpdateAsync(string target, CancellationToken ct)
    {
        var dispatch = Interlocked.Exchange(ref send, null);
        if (!CanWrite)
            return WomRoleUpdateResult.Blocked("The current Wise Old Man role is missing or protected. No update was sent.");
        if (!CanWriteTo(target))
            return WomRoleUpdateResult.Blocked("Invalid Wise Old Man rank.");
        if (dispatch is null || ct.IsCancellationRequested)
            return WomRoleUpdateResult.Blocked("The Wise Old Man role check expired.");

        var result = await dispatch(target, ct);
        if (result.Success && result.UpdatedRole is { } updated &&
            !string.Equals(RankRules.NormalizeRankName(updated), RankRules.NormalizeRankName(target), StringComparison.OrdinalIgnoreCase))
            return new(false, result.HttpStatus, "Wise Old Man reported a different role. Verify the roster before retrying.", null, null, null);
        return result;
    }
}

public sealed class WiseOldManRateLimitException : Exception
{
    public WiseOldManRateLimitException(DateTimeOffset retryAfterUtc, string message)
        : base(message)
    {
        RetryAfterUtc = retryAfterUtc;
    }

    public DateTimeOffset RetryAfterUtc { get; }
}

public class WiseOldManClient(HttpClient httpClient, IConfiguration configuration) : IWiseOldManClient, IWomNameChangeClient
{
    private enum RosterRead { Passive, Reconciliation, Fresh }

    private sealed record RoleCacheSnapshot(
        int GroupId,
        DateTimeOffset ValidUntilUtc,
        IReadOnlyDictionary<string, string> Roles,
        long Generation)
    {
        public IReadOnlyList<WomMemberActivity> Activity { get; init; } = [];
    }

    private static readonly SemaphoreSlim CacheLock = new(1, 1);
    private static readonly IReadOnlyDictionary<string, string> EmptyRoles =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static RoleCacheSnapshot _cache = new(-1, DateTimeOffset.MinValue, EmptyRoles, 0);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumFetchBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumFetchBackoff = TimeSpan.FromMinutes(10);
    private static DateTimeOffset _retryNotBeforeUtc = DateTimeOffset.MinValue;
    private static int _consecutiveFetchFailures;
    private static int _retryGroupId = -1;

    public async Task<string?> GetMemberRoleAsync(string username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        var roles = await GetRolesAsync(ct);
        var normalized = NormalizeUsername(username);
        return roles.TryGetValue(normalized, out var role) ? role : null;
    }

    public async Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        var roles = await GetRolesAsync(ct, RosterRead.Fresh);
        var normalized = NormalizeUsername(username);
        return roles.TryGetValue(normalized, out var role) ? role : null;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetMemberRolesFreshAsync(CancellationToken ct) =>
        new Dictionary<string, string>(await GetRolesAsync(ct, RosterRead.Fresh), StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyDictionary<string, string>> GetMemberRolesForReconciliationAsync(CancellationToken ct)
    {
        var roles = await GetRolesAsync(ct, RosterRead.Reconciliation);
        return new Dictionary<string, string>(roles, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<string?> GetMemberRoleForReconciliationAsync(string username, CancellationToken ct)
    {
        var roles = await GetRolesAsync(ct, RosterRead.Reconciliation);
        return roles.GetValueOrDefault(NormalizeUsername(username));
    }

    public async Task<bool> IsMemberForReconciliationAsync(string username, CancellationToken ct)
    {
        var roles = await GetRolesAsync(ct, RosterRead.Reconciliation);
        return roles.ContainsKey(NormalizeUsername(username));
    }

    public async Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct)
    {
        var roles = await GetRolesAsync(ct);
        return new Dictionary<string, string>(roles, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<WomMemberActivity>> GetMemberActivityAsync(CancellationToken ct)
    {
        await GetRolesAsync(ct);
        return Volatile.Read(ref _cache).Activity;
    }

    public async Task<bool> IsImpAccountAsync(string username, CancellationToken ct)
    {
        var role = await GetMemberRoleAsync(username, ct);
        return string.Equals(role, "imp", StringComparison.OrdinalIgnoreCase);
    }

    public Task<WomRoleCheck> CheckRoleForUpdateAsync(string username, CancellationToken ct) =>
        CheckRoleForUpdateAsync(username, ct, invalidateCache: true);

    private async Task<WomRoleCheck> CheckRoleForUpdateAsync(string username, CancellationToken ct, bool invalidateCache)
    {
        var name = UsernameRules.WomRoleKey(username);
        var roles = await GetRolesAsync(ct, RosterRead.Fresh, name);
        var matches = roles.Where(x => UsernameRules.SameWomRoleSubject(x.Key, name)).Take(2).ToArray();
        if (matches.Length > 1) throw new InvalidOperationException("Multiple Wise Old Man roster entries match this player.");
        var current = matches.SingleOrDefault().Value;
        return new WomRoleCheck(current, (target, token) =>
            SendCheckedRoleAsync(name, target, roles, token, invalidateCache));
    }

    // Also protect direct callers (including historical migration tooling).
    public async Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true)
    {
        try
        {
            var check = await CheckRoleForUpdateAsync(username, ct, invalidateCache);
            // Legacy batch callers do not represent individual operator decisions.
            if (RankRules.IsWomMember(check.Role))
                return WomRoleUpdateResult.Blocked("Member requires an individual role action. No update was sent.");
            return await check.UpdateAsync(role, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or WiseOldManRateLimitException or
            InvalidOperationException or OperationCanceledException or NotSupportedException)
        {
            return WomRoleUpdateResult.Blocked("A fresh Wise Old Man role could not be verified.");
        }
    }

    private async Task<WomRoleUpdateResult> SendCheckedRoleAsync(
        string normalizedUsername, string role, IReadOnlyDictionary<string, string> observed,
        CancellationToken ct, bool invalidateCache)
    {
        var normalizedRole = RankRules.NormalizeRankName(role);
        var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var verificationCode = configuration["WiseOldMan:VerificationCode"] ?? "";
        if (groupId <= 0 || string.IsNullOrWhiteSpace(verificationCode))
            return WomRoleUpdateResult.Blocked("WiseOldMan settings missing.");

        // Superseded, invalidated and cross-group observations cannot authorize
        // a delayed send. WOM itself does not offer a conditional PUT.
        var cache = Volatile.Read(ref _cache);
        if (cache.GroupId != groupId || !ReferenceEquals(observed, cache.Roles) || cache.ValidUntilUtc < DateTimeOffset.UtcNow)
            return WomRoleUpdateResult.Blocked("The Wise Old Man roster changed. Check the current role.");

        var updateBody = System.Text.Json.JsonSerializer.Serialize(new
        {
            verificationCode,
            username = normalizedUsername,
            role = normalizedRole.ToLowerInvariant()
        });
        using var request = new HttpRequestMessage(HttpMethod.Put, $"https://api.wiseoldman.net/v2/groups/{groupId}/role")
        {
            Content = new StringContent(updateBody, System.Text.Encoding.UTF8, "application/json")
        };

        try
        {
            using var response = await httpClient.SendAsync(request, ct);
            var responseText = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                var failedResult = new WomRoleUpdateResult(
                    false,
                    (int)response.StatusCode,
                    $"WOM role update failed (HTTP {(int)response.StatusCode}).",
                    null,
                    null,
                    null);

                if (invalidateCache)
                {
                    await TryInvalidateCacheAsync(CancellationToken.None);
                }

                return failedResult;
            }

            var updatedRole = normalizedRole;
            int? womPlayerId = null;
            string? displayName = null;
            if (TryReadWomRoleUpdateResponse(responseText, out var parsedUpdatedRole, out womPlayerId, out displayName))
            {
                updatedRole = parsedUpdatedRole;
            }

            var successfulResult = new WomRoleUpdateResult(
                true,
                (int)response.StatusCode,
                "Role update accepted by WiseOldMan.",
                updatedRole,
                womPlayerId,
                displayName);

            if (invalidateCache)
            {
                // The caller still checks for a contradictory role in the response.
                // Cache maintenance must not change the dispatch outcome.
                await TryInvalidateCacheAsync(CancellationToken.None);
            }

            return successfulResult;
        }
        catch (Exception ex)
        {
            return new WomRoleUpdateResult(false, 0, $"WOM role update exception: {ex.GetType().Name}", null, null, null);
        }
    }

    private async Task TryInvalidateCacheAsync(CancellationToken ct)
    {
        try
        {
            await InvalidateCacheAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The role PUT already completed. Cache invalidation can be retried by the
            // next sync or an explicit cache refresh.
        }
        catch
        {
            // Cache maintenance must not change the result of the WOM mutation.
        }
    }

    public async Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct)
    {
        var normalizedUsername = NormalizeUsername(username);
        if (string.IsNullOrWhiteSpace(normalizedUsername)) return (false, "Username is empty.");

        var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        var verificationCode = configuration["WiseOldMan:VerificationCode"] ?? "";
        if (groupId <= 0 || string.IsNullOrWhiteSpace(verificationCode))
        {
            return (false, "WiseOldMan settings missing.");
        }

        var removeBody = System.Text.Json.JsonSerializer.Serialize(new
        {
            verificationCode,
            members = new[] { normalizedUsername }
        });
        var request = new HttpRequestMessage(HttpMethod.Delete, $"https://api.wiseoldman.net/v2/groups/{groupId}/members")
        {
            Content = new StringContent(removeBody, System.Text.Encoding.UTF8, "application/json")
        };

        try
        {
            var response = await httpClient.SendAsync(request, ct);
            var responseText = await response.Content.ReadAsStringAsync(ct);
            await InvalidateCacheAsync(ct);

            if (response.IsSuccessStatusCode)
            {
                return (true, "Removed from WOM.");
            }

            // A failed DELETE can only be treated as idempotent success after a
            // successful fresh roster observation. A cached/stale absence is not
            // enough because the snapshot may predate the failed mutation.
            var roster = await GetMemberRolesFreshAsync(ct);
            if (MissingReviewLifecycle.WomMembership(roster, normalizedUsername) is false)
            {
                return (true, $"WOM remove returned {(int)response.StatusCode}, but member is not present.");
            }
            return (false, $"WOM remove failed ({(int)response.StatusCode}): {Truncate(responseText, 180)}");
        }
        catch (Exception ex)
        {
            return (false, $"WOM remove exception: {ex.GetType().Name}");
        }
    }

    public Task InvalidateCacheAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequestCacheInvalidation();
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyDictionary<string, string>> GetRolesAsync(
        CancellationToken ct,
        RosterRead mode = RosterRead.Passive,
        string? uniqueMember = null)
    {
        var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        if (groupId <= 0)
        {
            throw new InvalidOperationException("Wise Old Man group settings are missing for a roster observation.");
        }

        var now = DateTimeOffset.UtcNow;
        var cache = Volatile.Read(ref _cache);
        if (mode != RosterRead.Fresh && cache.GroupId == groupId && now <= cache.ValidUntilUtc)
        {
            return cache.Roles;
        }

        await CacheLock.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow;
            cache = Volatile.Read(ref _cache);
            if (mode != RosterRead.Fresh && cache.GroupId == groupId && now <= cache.ValidUntilUtc)
            {
                return cache.Roles;
            }

            if (_retryGroupId == groupId && now < _retryNotBeforeUtc)
            {
                if (mode == RosterRead.Passive && HasUsableCache(cache, groupId))
                {
                    return cache.Roles;
                }

                throw new WiseOldManRateLimitException(
                    _retryNotBeforeUtc,
                    $"Wise Old Man fetch is cooling down until {_retryNotBeforeUtc:O}.");
            }

            // A forced check supersedes the prior evidence, even when the fetch
            // later fails. Keep its values available for passive fallback only.
            if (mode == RosterRead.Fresh && cache.GroupId == groupId && now <= cache.ValidUntilUtc)
            {
                RequestCacheInvalidation();
                cache = Volatile.Read(ref _cache);
            }

            var fetchGeneration = cache.Generation;
            try
            {
                using var response = await httpClient.GetAsync(
                    $"https://api.wiseoldman.net/v2/groups/{groupId}/csv",
                    ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var responseReceivedAt = DateTimeOffset.UtcNow;
                    var retryAfter = GetRetryAfter(response, responseReceivedAt);
                    var retryAfterUtc = RegisterFetchFailure(groupId, responseReceivedAt, retryAfter);
                    if (mode == RosterRead.Passive && HasUsableCache(cache, groupId))
                    {
                        return cache.Roles;
                    }

                    throw new WiseOldManRateLimitException(
                        retryAfterUtc,
                        $"Wise Old Man rate limited the roster fetch until {retryAfterUtc:O}.");
                }

                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException("Wise Old Man did not return a complete roster.");
                var csv = await response.Content.ReadAsStringAsync(ct);
                var newCache = ParseRoles(csv, uniqueMember);
                ct.ThrowIfCancellationRequested();

                var fetchedCache = new RoleCacheSnapshot(
                    groupId,
                    DateTimeOffset.UtcNow.Add(CacheTtl),
                    newCache,
                    fetchGeneration) { Activity = ParseActivity(csv) };
                var previous = Interlocked.CompareExchange(ref _cache, fetchedCache, cache);
                if (mode != RosterRead.Passive && !ReferenceEquals(previous, cache))
                    throw new InvalidOperationException("Wise Old Man roster was invalidated during the fetch.");
                ResetFetchFailures(groupId);
                return newCache;
            }
            catch (WiseOldManRateLimitException)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                RegisterFetchFailure(groupId, DateTimeOffset.UtcNow, null);
                if (mode == RosterRead.Passive && HasUsableCache(cache, groupId))
                {
                    return cache.Roles;
                }

                throw;
            }
        }
        finally
        {
            CacheLock.Release();
        }
    }

    public async Task<IReadOnlyList<WomNameChange>> FindNameChangesAsync(string username, CancellationToken ct)
    {
        var name = UsernameRules.WomRoleKey(username);
        if (name.Length == 0) return [];
        // WOM also returns every name that starts the same way, newest first. One page
        // is enough unless a short name has so many of them that recent ones don't fit.
        var found = new List<WomNameChange>();
        var recent = DateTimeOffset.UtcNow - RecentNameChanges;
        for (var page = 0; page < MaxNameChangePages; page++)
        {
            var rows = await ReadNameChangesAsync(name, page * NameChangePageSize, ct);
            found.AddRange(rows);
            if (rows.Count < NameChangePageSize || rows.Min(x => x.CreatedAt) < recent) break;
        }
        // A change made between two pages moves a row to the next one.
        return found.DistinctBy(x => x.Id).ToList();
    }

    private const int NameChangePageSize = 50;
    private const int MaxNameChangePages = 4;
    private static readonly TimeSpan RecentNameChanges = TimeSpan.FromDays(21);

    private async Task<List<WomNameChange>> ReadNameChangesAsync(string name, int offset, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.wiseoldman.net/v2/names?username={Uri.EscapeDataString(name)}&limit={NameChangePageSize}" +
            (offset == 0 ? "" : $"&offset={offset}"));
        using var response = await SendNameRequestAsync(request, ct);
        response.EnsureSuccessStatusCode();
        try
        {
            var rows = System.Text.Json.JsonSerializer.Deserialize<List<WomNameChange?>>(
                await response.Content.ReadAsStringAsync(ct), NameChangeJson);
            // An unreadable answer must never pass for "WOM has no record".
            if (rows is null || rows.Any(x => x is null || x.Id <= 0 || string.IsNullOrWhiteSpace(x.OldName) ||
                    string.IsNullOrWhiteSpace(x.NewName) || string.IsNullOrWhiteSpace(x.Status)))
                throw new HttpRequestException("Wise Old Man returned an invalid name change list.");
            return rows!;
        }
        catch (System.Text.Json.JsonException)
        {
            throw new HttpRequestException("Wise Old Man returned an invalid name change list.");
        }
    }

    // WOM reviews the submission itself. Sending one twice is refused as a duplicate.
    public async Task<WomNameChangeSubmission> SubmitNameChangeAsync(string oldName, string newName, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.wiseoldman.net/v2/names")
        {
            Content = new StringContent(JsonUtil.Serialize(new { oldName, newName }), System.Text.Encoding.UTF8, "application/json")
        };
        using var response = await SendNameRequestAsync(request, ct);
        var details = $"HTTP {(int)response.StatusCode}: {Truncate(await response.Content.ReadAsStringAsync(ct), 300)}";
        return new(response.IsSuccessStatusCode,
            response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, details);
    }

    private static readonly System.Text.Json.JsonSerializerOptions NameChangeJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    // One attempt, and no request at all while WOM has asked us to wait. The limit
    // counts all our calls, so this shares its cooldown with the roster reads.
    private async Task<HttpResponseMessage> SendNameRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var groupId = configuration.GetValue<int?>("WiseOldMan:GroupId") ?? 0;
        await CacheLock.WaitAsync(ct);
        try
        {
            if (_retryGroupId == groupId && DateTimeOffset.UtcNow < _retryNotBeforeUtc)
                throw new WiseOldManRateLimitException(_retryNotBeforeUtc,
                    $"Wise Old Man fetch is cooling down until {_retryNotBeforeUtc:O}.");
        }
        finally
        {
            CacheLock.Release();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var response = await httpClient.SendAsync(request, timeout.Token);
        if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;

        using (response)
        {
            await CacheLock.WaitAsync(ct);
            try
            {
                var receivedAt = DateTimeOffset.UtcNow;
                var retryAt = RegisterFetchFailure(groupId, receivedAt, GetRetryAfter(response, receivedAt));
                throw new WiseOldManRateLimitException(retryAt, $"Wise Old Man rate limited a name lookup until {retryAt:O}.");
            }
            finally
            {
                CacheLock.Release();
            }
        }
    }

    public static IReadOnlyDictionary<string, string> ParseRoles(string csv) => ParseRoles(csv, null);

    private static IReadOnlyDictionary<string, string> ParseRoles(string csv, string? uniqueMember)
    {
        // A header-only export proves an empty group. An error document or a
        // partial row cannot safely establish that some other member is absent.
        using var parser = new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF')));
        parser.SetDelimiters(",");
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var header = parser.ReadFields();
            if (header is not [var nameColumn, var roleColumn, ..] ||
                !(nameColumn.Equals("Player", StringComparison.OrdinalIgnoreCase) ||
                  nameColumn.Equals("Username", StringComparison.OrdinalIgnoreCase)) ||
                !roleColumn.Equals("Role", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("Wise Old Man roster header is missing or invalid.");

            while (parser.ReadFields() is { } fields)
            {
                // Optional values may be blank, but the row must still contain
                // every declared cell before it can establish anyone's absence.
                if (fields.Length != header.Length || string.IsNullOrWhiteSpace(fields[1]))
                    throw new HttpRequestException("Wise Old Man roster has an invalid member record.");

                var username = NormalizeUsername(fields[0]);
                var role = fields[1].Trim();
                if (username.Length == 0 || username.IndexOfAny(['"', ',', '\r', '\n']) >= 0 ||
                    (roles.TryGetValue(username, out var previous) &&
                     ((uniqueMember is not null && UsernameRules.SameWomRoleSubject(username, uniqueMember)) ||
                      !role.Equals(previous, StringComparison.OrdinalIgnoreCase))))
                    throw new HttpRequestException("Wise Old Man roster has an invalid or conflicting member record.");
                roles[username] = role;
            }
        }
        catch (MalformedLineException)
        {
            throw new HttpRequestException("Wise Old Man roster has a malformed CSV record.");
        }

        return roles;
    }

    // Nothing but the plugin check needs these columns, so they never fail a roster read.
    public static IReadOnlyList<WomMemberActivity> ParseActivity(string csv)
    {
        using var parser = new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF')));
        parser.SetDelimiters(",");
        var members = new List<WomMemberActivity>();
        try
        {
            var header = parser.ReadFields() ?? [];
            var xpColumn = Array.FindIndex(header, x => x.Equals("Experience", StringComparison.OrdinalIgnoreCase));
            var updatedColumn = Array.FindIndex(header, x => x.Equals("Last updated", StringComparison.OrdinalIgnoreCase));
            if (xpColumn < 0 || updatedColumn < 0) return [];
            while (parser.ReadFields() is { } fields)
            {
                if (fields.Length != header.Length) return [];
                long xp = 0;
                DateTimeOffset? updated = null;
                var xpText = fields[xpColumn].Trim();
                if (xpText.Length > 0 &&
                    !long.TryParse(xpText, NumberStyles.None, CultureInfo.InvariantCulture, out xp)) continue;
                if (fields[updatedColumn].Trim() is { Length: > 0 } updatedText)
                {
                    if (!DateTimeOffset.TryParseExact(updatedText, "MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var parsed)) continue;
                    updated = parsed;
                }
                // Both are blank for a player WOM has never updated. After an update, no XP means unknown.
                if (xpText.Length == 0 && updated is not null) continue;
                members.Add(new(fields[0].Trim(), fields[1].Trim(), xp, updated));
            }
        }
        catch (MalformedLineException)
        {
            return [];
        }
        return members;
    }

    private static bool HasUsableCache(RoleCacheSnapshot cache, int groupId) =>
        cache.GroupId == groupId;

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response, DateTimeOffset responseReceivedAt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var untilDate = date - responseReceivedAt;
            if (untilDate > TimeSpan.Zero) return untilDate;
        }

        return null;
    }

    private static DateTimeOffset RegisterFetchFailure(int groupId, DateTimeOffset responseReceivedAt, TimeSpan? requestedDelay)
    {
        if (_retryGroupId != groupId)
        {
            _retryGroupId = groupId;
            _consecutiveFetchFailures = 0;
            _retryNotBeforeUtc = DateTimeOffset.MinValue;
        }

        _consecutiveFetchFailures = Math.Min(_consecutiveFetchFailures + 1, 6);
        var exponentialSeconds = MinimumFetchBackoff.TotalSeconds * Math.Pow(2, _consecutiveFetchFailures - 1);
        var delaySeconds = requestedDelay is { } serverDelay
            ? Math.Max(MinimumFetchBackoff.TotalSeconds, serverDelay.TotalSeconds)
            : Math.Min(MaximumFetchBackoff.TotalSeconds, Math.Max(MinimumFetchBackoff.TotalSeconds, exponentialSeconds));
        _retryNotBeforeUtc = responseReceivedAt.AddSeconds(delaySeconds);
        return _retryNotBeforeUtc;
    }

    private static void ResetFetchFailures(int groupId)
    {
        _retryGroupId = groupId;
        _consecutiveFetchFailures = 0;
        _retryNotBeforeUtc = DateTimeOffset.MinValue;
    }

    private static void RequestCacheInvalidation()
    {
        while (true)
        {
            var current = Volatile.Read(ref _cache);
            var invalidatedCache = current with
            {
                ValidUntilUtc = DateTimeOffset.MinValue,
                Generation = current.Generation + 1
            };
            if (ReferenceEquals(Interlocked.CompareExchange(ref _cache, invalidatedCache, current), current))
            {
                return;
            }
        }
    }

    private static string NormalizeUsername(string input) =>
        UsernameRules.NormalizeUsername(input);

    private static bool TryReadWomRoleUpdateResponse(string json, out string updatedRole, out int? womPlayerId, out string? displayName)
    {
        updatedRole = "";
        womPlayerId = null;
        displayName = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            var hasRole = false;
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                if (!field.Name.Equals("role", StringComparison.OrdinalIgnoreCase)) continue;
                // Conflicting or malformed explicit role evidence is not a bare acknowledgement.
                var value = field.Value.ValueKind == System.Text.Json.JsonValueKind.String ? field.Value.GetString() : null;
                if (string.IsNullOrWhiteSpace(value) || (hasRole && !value.Equals(updatedRole, StringComparison.OrdinalIgnoreCase)))
                {
                    updatedRole = "";
                    return true;
                }
                updatedRole = value;
                hasRole = true;
            }
            if (doc.RootElement.TryGetProperty("playerId", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.Number &&
                id.TryGetInt32(out var parsedId)) womPlayerId = parsedId;
            var player = doc.RootElement.TryGetProperty("player", out var nested) && nested.ValueKind == System.Text.Json.JsonValueKind.Object
                ? nested : doc.RootElement;
            if ((player.TryGetProperty("displayName", out var name) || player.TryGetProperty("username", out name)) &&
                name.ValueKind == System.Text.Json.JsonValueKind.String)
                displayName = name.GetString();
            return hasRole;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string Truncate(string value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return value.Length <= max ? value : value[..max];
    }
}
