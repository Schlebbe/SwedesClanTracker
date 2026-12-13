using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace SwedesClanTracker.Core;

public sealed record ReviewIdentity(int Id, string Username, PlayerStatus Status);

public sealed record ReviewCase(
    ReviewIdentity Player,
    string Version,
    int? TempleRequiredId,
    int? WomRequiredId,
    int? MergeRequiredId,
    ReviewIdentity? SuggestedPrevious,
    string? SuggestionMetadata)
{
    public bool Matches(string? version) => string.Equals(Version, version, StringComparison.Ordinal);

    public bool IsMissing => Player.Status == PlayerStatus.MISSING_PENDING_REVIEW &&
        (TempleRequiredId.HasValue || WomRequiredId.HasValue);
}

/// <summary>
/// A short-lived snapshot, not an authorization credential. Neither an RSN, a player ID
/// nor a requirement ID is a version: names can be reused, cases reopened, and both
/// merge companion rows edited in place. Bind only decision evidence, not heartbeats,
/// LastSeen, post delivery or other incidental writes.
/// </summary>
public sealed class ReviewCases
{
    public const string Stale = "This review changed or is no longer actionable. Refresh the queue or use the latest Discord card after the next scan. If no current review appears, check for conflicting evidence.";
    private static readonly string[] DecisionTypes =
    [
        "NEW_PLAYER", "MISSING_IN_ROSTER", "TEMPLE_MISSING_ACTION_REQUIRED",
        "WOM_MISSING_ACTION_REQUIRED", "MERGE_SUGGESTED", "MERGE_ACTION_REQUIRED",
        TempleNameChangeReviewEventTypes.Required
    ];
    private readonly Dictionary<int, ReviewIdentity> players;
    private readonly ILookup<string, ReviewIdentity> byName;
    private readonly ILookup<int, LifecycleEvent> events;
    private readonly IReadOnlyList<OpenMergeReviewReference> references;
    private readonly HashSet<int> templeRenames;

    private ReviewCases(List<ReviewIdentity> players, List<LifecycleEvent> open,
        IReadOnlyList<OpenMergeReviewReference> references)
    {
        this.players = players.ToDictionary(x => x.Id);
        byName = players.ToLookup(x => Normalize(x.Username), StringComparer.OrdinalIgnoreCase);
        events = open.Where(x => x.EventType != TempleNameChangeReviewEventTypes.Required)
            .OrderBy(x => x.Id).ToLookup(x => x.PlayerId);
        templeRenames = open.Where(x => x.EventType == TempleNameChangeReviewEventTypes.Required)
            .Select(x => x.PlayerId).ToHashSet();
        // Keep the existing posted-metadata fallback, and also protect a suggestion
        // while a temporarily missing required companion is being repaired.
        this.references = references.Concat(open.Where(x => x.EventType == "MERGE_SUGGESTED")
            .Select(x =>
            {
                var metadata = Read(x);
                return new OpenMergeReviewReference(x.PlayerId,
                    metadata?.SuggestedPreviousPlayerId ?? metadata?.PreviousPlayerId,
                    Normalize(metadata?.SuggestedPrevious ?? metadata?.PreviousPlayer));
            })).ToArray();
    }

    public static async Task<ReviewCases> ReadAsync(TrackerDbContext db, CancellationToken ct)
    {
        var players = await db.Players.AsNoTracking()
            .Select(x => new ReviewIdentity(x.Id, x.Username, x.Status)).ToListAsync(ct);
        var open = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.Status == "OPEN" && DecisionTypes.Contains(x.EventType))
            .ToListAsync(ct);
        var references = open.Any(x => x.EventType == "MERGE_ACTION_REQUIRED")
            ? await MergeReviewPolicy.GetOpenReferencesAsync(db, ct)
            : [];
        return new ReviewCases(players, open, references);
    }

    public ReviewIdentity? Find(string? username)
    {
        var matches = byName[Normalize(username)].Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public bool IsControlled(ReviewIdentity player, int? exceptMergeId = null) =>
        templeRenames.Contains(player.Id) ||
        MergeReviewPolicy.ControlsPreviousIdentity(references, player.Id, player.Username, exceptMergeId);

    public ReviewCase? Get(int id)
    {
        if (!players.TryGetValue(id, out var player)) return null;
        var evidence = events[id].ToArray();
        // A legacy sync can insert byte-identical companion rows in one pass.
        // Include ALL their IDs in the version, but only offer one card. Never
        // choose between conflicting suggestions or different required payloads.
        var suggestions = evidence.Where(x => x.EventType == "MERGE_SUGGESTED").DistinctBy(x => x.MetadataJson).ToArray();
        var requirements = evidence.Where(x => x.EventType == "MERGE_ACTION_REQUIRED").DistinctBy(x => x.MetadataJson).ToArray();
        ReviewIdentity? previous = null;
        if (player.Status == PlayerStatus.MERGE_SUGGESTED || suggestions.Length + requirements.Length != 0)
        {
            if (player.Status != PlayerStatus.MERGE_SUGGESTED ||
                suggestions.Length != 1 || requirements.Length != 1 ||
                !TryResolve(player, suggestions[0], out previous) ||
                !TryResolve(player, requirements[0], out var requiredPrevious) ||
                previous != requiredPrevious)
                return null;
        }

        // If a row survived a rename, never mint a fresh token for stale evidence.
        var missing = evidence.Where(x => x.EventType is "TEMPLE_MISSING_ACTION_REQUIRED" or
            "WOM_MISSING_ACTION_REQUIRED" or "MISSING_IN_ROSTER").ToArray();
        if (missing.GroupBy(x => x.EventType).Any(g => g.Count() > 1) ||
            missing.Any(x => !MatchesName(player.Username, Read(x)?.Username)))
            return null;

        var version = Fingerprint(new
        {
            Player = player,
            Evidence = Evidence(id),
            Previous = previous,
            PreviousEvidence = previous is null ? null : Evidence(previous.Id)
        });
        return new ReviewCase(player, version,
            missing.SingleOrDefault(x => x.EventType == "TEMPLE_MISSING_ACTION_REQUIRED")?.Id,
            missing.SingleOrDefault(x => x.EventType == "WOM_MISSING_ACTION_REQUIRED")?.Id,
            requirements.SingleOrDefault()?.Id, previous, suggestions.SingleOrDefault()?.MetadataJson);
    }

    private object Evidence(int id) => events[id].Select(x => new { x.Id, x.EventType, x.MetadataJson });

    private bool TryResolve(ReviewIdentity player, LifecycleEvent ev, out ReviewIdentity? previous)
    {
        previous = null;
        var m = Read(ev);
        if (m is null || !MatchesName(player.Username, m.NewPlayer ?? m.Username) ||
            (m.NewPlayerId.HasValue && m.NewPlayerId != player.Id)) return false;
        var name = m.SuggestedPrevious ?? m.PreviousPlayer;
        if (string.IsNullOrWhiteSpace(name))
            return !m.SuggestedPreviousPlayerId.HasValue && !m.PreviousPlayerId.HasValue; // manual review
        previous = Find(name);
        return previous is not null && previous.Id != player.Id &&
            (!m.PreviousPlayerId.HasValue || previous.Id == m.PreviousPlayerId) &&
            (!m.SuggestedPreviousPlayerId.HasValue || previous.Id == m.SuggestedPreviousPlayerId) &&
            (m.PreviousPlayer is null || MatchesName(previous.Username, m.PreviousPlayer));
    }

    private static bool MatchesName(string actual, string? expected) =>
        !string.IsNullOrWhiteSpace(expected) &&
        string.Equals(Normalize(actual), Normalize(expected), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? name) => UsernameRules.NormalizeUsername(name ?? "");

    private sealed record Metadata(string? Username, string? NewPlayer, int? NewPlayerId,
        string? SuggestedPrevious, int? SuggestedPreviousPlayerId, string? PreviousPlayer, int? PreviousPlayerId);

    private static readonly JsonSerializerOptions MetadataOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static Metadata? Read(LifecycleEvent ev)
    {
        try { return JsonSerializer.Deserialize<Metadata>(ev.MetadataJson, MetadataOptions); }
        catch (JsonException) { return null; }
    }

    // 128 bits leaves room for action + IDs in Discord's 100-character custom IDs.
    public static string Fingerprint(object evidence) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)).AsSpan(0, 16));

    // Serialize competing API and Discord decisions on these players only. Callers
    // must read the authoritative case AFTER acquiring the locks, before any provider
    // write. Disposing an uncommitted transaction leaves the case retryable.
    public static async Task<IDbContextTransaction?> LockAsync(
        TrackerDbContext db, CancellationToken ct, params int[] playerIds)
    {
        if (!db.Database.IsNpgsql()) return null;
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "Players" WHERE "Id" = ANY ({playerIds}) ORDER BY "Id" FOR UPDATE""", ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "LifecycleEvents" WHERE "PlayerId" = ANY ({playerIds}) AND "Status" = 'OPEN' AND "EventType" = ANY ({DecisionTypes}) ORDER BY "Id" FOR UPDATE""", ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }
}
