using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public sealed record OpenMergeReviewReference(
    int MergePlayerId,
    int? SuggestedPreviousPlayerId,
    string? SuggestedPreviousUsername);

/// <summary>
/// Shared, read-only interpretation of an open rename/merge review.
/// Missing-roster requirements for the suggested previous identity are
/// suppressed while the merge decision remains open, but the identity itself
/// remains available to rename matching and audit projections.
/// </summary>
public static class MergeReviewPolicy
{
    public static Task<IReadOnlyList<OpenMergeReviewReference>> GetOpenReferencesAsync(
        TrackerDbContext db,
        CancellationToken ct) => GetOpenReferencesAsync(db, ct, includeStaged: false);

    internal static async Task<IReadOnlyList<OpenMergeReviewReference>> GetOpenReferencesAsync(
        TrackerDbContext db,
        CancellationToken ct,
        bool includeStaged)
    {
        var openMerges = await db.LifecycleEvents
            .Where(x => x.EventType == "MERGE_ACTION_REQUIRED" && x.Status == "OPEN")
            .ToListAsync(ct);
        // Only a roster pass needs its own pending repairs. Decision/version reads
        // must continue to use persisted evidence, not work awaiting SaveChanges.
        if (includeStaged)
        {
            openMerges.AddRange(db.ChangeTracker.Entries<LifecycleEvent>()
                .Where(x => x.State == EntityState.Added && x.Entity.EventType == "MERGE_ACTION_REQUIRED" &&
                    x.Entity.Status == "OPEN")
                .Select(x => x.Entity));
        }
        var postedMerges = await db.LifecycleEvents
            .Where(x => x.EventType == "MERGE_DISCORD_POSTED")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        return ResolvePrevious(openMerges, merge => postedMerges.FirstOrDefault(x => x.PlayerId == merge.PlayerId));
    }

    // Existing Discord card guard: both sides of the active pair are reserved,
    // not every historical alternative in CandidatePreviousPlayers.
    public static bool RelatesToPromotion(LifecycleEvent merge, int playerId, string username)
    {
        if (merge.PlayerId == playerId) return true;
        var metadata = ReadMetadata(merge.MetadataJson);
        var normalized = Normalize(username);
        return ParseInt(Pick(metadata, "PreviousPlayerId")) == playerId ||
            ParseInt(Pick(metadata, "NewPlayerId")) == playerId ||
            (normalized.Length > 0 &&
             (string.Equals(Normalize(Pick(metadata, "SuggestedPrevious")), normalized, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(Normalize(Pick(metadata, "NewPlayer", "Username", "Player")), normalized, StringComparison.OrdinalIgnoreCase)));
    }

    public static async Task<bool> BlocksPromotionAsync(
        TrackerDbContext db, int playerId, string username, CancellationToken ct) =>
        (await GetPromotionReservationsAsync(db, [(playerId, username)], ct)).ContainsKey(playerId);

    // Reuse the decision guard for a whole read-only projection without querying
    // per candidate. A null requirement ID means a suggestion has no card yet.
    public static async Task<IReadOnlyDictionary<int, int?>> GetPromotionReservationsAsync(
        TrackerDbContext db, IEnumerable<(int PlayerId, string Username)> players, CancellationToken ct)
    {
        var reserved = new Dictionary<int, int?>();
        var subjects = players.Distinct().ToArray();
        if (subjects.Length == 0) return reserved;

        // A preflight or a prior bulk decision may have tracked a different pair.
        // Re-read under the decision lock, including the legacy posted fallback.
        var events = db.LifecycleEvents.AsNoTracking();
        var openMerges = await events.Where(x => x.Status == "OPEN" &&
            (x.EventType == "MERGE_ACTION_REQUIRED" || x.EventType == "MERGE_SUGGESTED"))
            .OrderBy(x => x.EventType == "MERGE_ACTION_REQUIRED" ? 0 : 1)
            .ThenByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(ct);
        if (openMerges.Count == 0) return reserved;
        // A suggestion still reserves its owner and named previous identity
        // while sync repairs the missing requirement. It has no card of its own.
        foreach (var (playerId, username) in subjects)
        {
            var direct = openMerges.FirstOrDefault(x => x.PlayerId == playerId ||
                (x.EventType == "MERGE_ACTION_REQUIRED" && RelatesToPromotion(x, playerId, username)));
            if (direct != null) reserved[playerId] = direct.EventType == "MERGE_ACTION_REQUIRED" ? direct.Id : null;
        }
        if (reserved.Count == subjects.Length) return reserved;

        var owners = openMerges.Where(x => x.EventType == "MERGE_ACTION_REQUIRED").Select(x => x.PlayerId).ToArray();
        var posts = owners.Length == 0 ? [] : await events
            .Where(x => x.EventType == "MERGE_DISCORD_POSTED" && owners.Contains(x.PlayerId))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(ct);
        foreach (var merge in openMerges)
        {
            var references = ResolvePrevious([merge], row => FindPromotionPost(row, posts));
            foreach (var (playerId, username) in subjects)
                if (!reserved.ContainsKey(playerId) && ControlsPreviousIdentity(references, playerId, username))
                    reserved[playerId] = merge.EventType == "MERGE_ACTION_REQUIRED" ? merge.Id : null;
        }
        return reserved;
    }

    // Use one persisted snapshot for the existing review projection and
    // the stricter requirement-bound names used for WOM mutations.
    internal static async Task<(IReadOnlyList<OpenMergeReviewReference> ByOwner,
        IReadOnlyList<OpenMergeReviewReference> ByRequirement)> GetCaseReferencesAsync(
        TrackerDbContext db, List<LifecycleEvent> merges, CancellationToken ct)
    {
        if (merges.Count == 0) return ([], []);
        var owners = merges.Select(x => x.PlayerId).Distinct().ToArray();
        var posts = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.EventType == "MERGE_DISCORD_POSTED" && owners.Contains(x.PlayerId))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(ct);
        return (ResolvePrevious(merges, merge => posts.FirstOrDefault(x => x.PlayerId == merge.PlayerId)),
            ResolvePrevious(merges, merge => FindPromotionPost(merge, posts)));
    }

    internal static (OpenMergeReviewReference? Reference, LifecycleEvent? Post) ResolveSyncReference(
        LifecycleEvent merge, IEnumerable<LifecycleEvent> posts)
    {
        LifecycleEvent? used = null;
        var reference = ResolvePrevious([merge], row => used = FindPromotionPost(row, posts)).SingleOrDefault();
        return (reference, used);
    }

    private static LifecycleEvent? FindPromotionPost(LifecycleEvent merge, IEnumerable<LifecycleEvent> posts)
    {
        if (merge.EventType != "MERGE_ACTION_REQUIRED") return null;
        LifecycleEvent? legacy = null;
        foreach (var post in posts)
        {
            if (post.PlayerId != merge.PlayerId) continue;
            var metadata = ReadMetadata(post.MetadataJson);
            if (metadata.TryGetValue("RequiredEventId", out var id))
            {
                if (ParseInt(id) == merge.Id) return post;
            }
            else
            {
                // Older cards can lack the key. An invalid or different ID
                // is not a legacy match, even on the latest post for this owner.
                legacy ??= post;
            }
        }
        return legacy;
    }

    private static IReadOnlyList<OpenMergeReviewReference> ResolvePrevious(
        List<LifecycleEvent> openMerges, Func<LifecycleEvent, LifecycleEvent?> findPost)
    {
        return openMerges
            .Select(merge =>
            {
                var metadata = ReadMetadata(merge.MetadataJson);
                var suggestedUsername = Normalize(Pick(metadata, "SuggestedPrevious", "PreviousPlayer"));
                var suggestedPlayerId = ParseInt(Pick(metadata, "SuggestedPreviousPlayerId", "PreviousPlayerId"));
                if (string.IsNullOrWhiteSpace(suggestedUsername) && !suggestedPlayerId.HasValue)
                {
                    var posted = findPost(merge);
                    if (posted is not null)
                    {
                        var postedMetadata = ReadMetadata(posted.MetadataJson);
                        suggestedUsername = Normalize(Pick(postedMetadata, "SuggestedPrevious", "PreviousPlayer"));
                        suggestedPlayerId = ParseInt(Pick(postedMetadata, "SuggestedPreviousPlayerId", "PreviousPlayerId"));
                    }
                }

                return new OpenMergeReviewReference(
                    merge.PlayerId,
                    suggestedPlayerId,
                    string.IsNullOrWhiteSpace(suggestedUsername) ? null : suggestedUsername);
            })
            .Where(x => x.SuggestedPreviousPlayerId.HasValue || !string.IsNullOrWhiteSpace(x.SuggestedPreviousUsername))
            .ToArray();
    }

    public static bool ControlsPreviousIdentity(
        IEnumerable<OpenMergeReviewReference> references,
        int playerId,
        string? username,
        int? excludingMergePlayerId = null)
    {
        var normalizedUsername = Normalize(username);
        return references.Any(reference =>
            (!excludingMergePlayerId.HasValue || reference.MergePlayerId != excludingMergePlayerId.Value) &&
            ((reference.SuggestedPreviousPlayerId.HasValue && reference.SuggestedPreviousPlayerId.Value == playerId) ||
             (!string.IsNullOrWhiteSpace(normalizedUsername) &&
              string.Equals(reference.SuggestedPreviousUsername, normalizedUsername, StringComparison.OrdinalIgnoreCase))));
    }

    public static string Normalize(string? username) => UsernameRules.NormalizeUsername(username ?? "");

    private static Dictionary<string, string> ReadMetadata(string? json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                result[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString() ?? "",
                    JsonValueKind.Number => property.Value.GetRawText(),
                    _ => property.Value.GetRawText()
                };
            }
        }
        catch
        {
            // Malformed merge metadata must not suppress an unrelated identity.
        }

        return result;
    }

    private static string? Pick(IReadOnlyDictionary<string, string> metadata, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static int? ParseInt(string? value) =>
        int.TryParse(value, out var result) ? result : null;
}
