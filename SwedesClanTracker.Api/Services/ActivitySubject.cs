using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Services;

internal readonly record struct ActivitySource(int Id, int PlayerId, string EventType, string MetadataJson, string? Owner);

internal sealed record PromotionActivityInfo(
    int Id,
    int PlayerId,
    string Player,
    string OldRank,
    string NewRank,
    string Reason,
    string Status);

/// <summary>
/// A lifecycle row's owner may just be a required storage FK. Keep the display
/// name and profile link together so that they always describe the same subject.
/// </summary>
internal readonly record struct ActivitySubject(int? PlayerId, string? Name, PromotionActivityInfo? Candidate = null)
{
    private static readonly string[] NoPlayerEvents =
    [
        "PET_HISCORES_DISCORD_POSTED", "PET_HISCORES_BANNER_POSTED", "DISCORD_SLASH_COMMAND_USED",
        "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED",
        "DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED"
    ];

    public static async Task<Dictionary<int, ActivitySubject>> ResolveAsync(
        TrackerDbContext db, IEnumerable<ActivitySource> rows, CancellationToken ct)
    {
        // At most one candidate query for the caller's already bounded history window.
        var events = rows.Select(row => (Row: row, CandidateId: CandidateId(row))).ToArray();
        var ids = events.Where(x => x.CandidateId > 0).Select(x => x.CandidateId).Distinct().ToArray();
        var candidates = ids.Length == 0
            ? new Dictionary<int, PromotionActivityInfo>()
            : await db.PromotionCandidates.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .Select(x => new PromotionActivityInfo(
                    x.Id, x.PlayerId, x.Player.Username, x.OldRank, x.NewRank, x.Reason, x.Status.ToString()))
                .ToDictionaryAsync(x => x.Id, ct);

        return events.ToDictionary(x => x.Row.Id, x => Resolve(x.Row, candidates.GetValueOrDefault(x.CandidateId)));
    }

    private static ActivitySubject Resolve(ActivitySource row, PromotionActivityInfo? candidate)
    {
        if (TryReadWomOnly(row.EventType, row.MetadataJson, out var name)) return new(null, name);
        if (row.EventType == "DISCORD_REVIEW_CARD_REPLACED") return ReplacedCard(row);

        // These are global records or delivery bookkeeping. The first player can
        // carry the FK, including a rename-guard cleanup of a WOM-only card.
        if (NoPlayerEvents.Contains(row.EventType)) return default;

        if (row.EventType is LifecycleActionHistory.PromotionWriteAttempt or PromotionWomRecovery.ReconciledEvent)
        {
            // Merges transfer the candidate and the event FK, not the original request.
            var target = LifecycleActionHistory.Read(row.EventType, row.MetadataJson)?.Target;
            var known = target != null && row.PlayerId > 0 &&
                        LifecycleMetadataMatcher.HasIntProperty(row.MetadataJson,
                            row.EventType == PromotionWomRecovery.ReconciledEvent ? "OwnerId" : "PlayerId", row.PlayerId) &&
                        string.Equals(target, row.Owner, StringComparison.OrdinalIgnoreCase);
            return new(known ? row.PlayerId : null, target);
        }

        if (row.EventType is "WOM_ROLE_UPDATE_APPLIED" or "WOM_RANK_MISMATCH_ACTION_APPLIED")
        {
            // The command can target an untracked RSN, and a mismatch action can
            // outlive its player row. A WOM player ID is not a tracker player ID.
            var target = RoleTarget(row.MetadataJson);
            var known = target != null && row.PlayerId > 0 &&
                        string.Equals(target, row.Owner, StringComparison.OrdinalIgnoreCase) &&
                        (!LifecycleMetadataMatcher.TryGetIntProperty(row.MetadataJson, "TrackerSubjectId", out var id) ||
                         id == row.PlayerId);
            return new(known ? row.PlayerId : null, target);
        }

        // Historic promotion posts can have the wrong FK. The candidate's own
        // player supplies both fields, never its name alongside another ID.
        if (candidate is not null) return new(candidate.PlayerId, candidate.Player, candidate);
        if (row.EventType is "PROMOTION_DISCORD_POSTED" or "PROMOTION_DISCORD_DELETE_SCHEDULED" or
            "PROMOTION_SUPERSEDED_BY_MERGE") return default;

        return new(row.PlayerId > 0 && !string.IsNullOrWhiteSpace(row.Owner) ? row.PlayerId : null, row.Owner);
    }

    private sealed record CardSubject(string? Kind, string? Player);
    private static readonly JsonSerializerOptions CardJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false
    };

    private static ActivitySubject ReplacedCard(ActivitySource row)
    {
        if (string.IsNullOrWhiteSpace(row.MetadataJson)) return default;
        try
        {
            var card = JsonSerializer.Deserialize<CardSubject>(row.MetadataJson, CardJson);
            if (card?.Player?.Trim() is not { Length: > 0 } name) return default;

            // WOM only shares an arbitrary storage owner, even if the names coincide.
            // Older markers have no kind. Only a known tracked case can prove a link.
            var tracked = card.Kind is "Temple missing" or "WOM missing" or "Rename" or "WOM rank";
            var matches = tracked && row.PlayerId > 0 && string.Equals(name, row.Owner, StringComparison.OrdinalIgnoreCase);
            return new(matches ? row.PlayerId : null, name);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static int CandidateId(ActivitySource row)
    {
        if (row.EventType is LifecycleActionHistory.PromotionWriteAttempt or PromotionWomRecovery.ReconciledEvent) return 0;
        if (!row.EventType.StartsWith("PROMOTION_", StringComparison.Ordinal) &&
            row.EventType != "DISCORD_MARK_RENAME_SUSPECT") return 0;
        var json = row.MetadataJson;
        if (row.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED" &&
            LifecycleMetadataMatcher.TryGetStringProperty(json, "Extra", out var extra))
            json = extra;
        return LifecycleMetadataMatcher.TryGetIntProperty(json, "CandidateId", out var id) ? id : 0;
    }

    private static string? RoleTarget(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? Text(document.RootElement, "Player") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // True with a null name means the subject is unknown, not the carrier.
    public static bool TryReadWomOnly(string eventType, string metadataJson, out string? name)
    {
        name = null;
        var direct = eventType.StartsWith("WOM_ONLY_", StringComparison.OrdinalIgnoreCase);
        if (!direct && eventType is not ("DISCORD_POSTED_MESSAGE_MISSING" or "DISCORD_POST_LEASE")) return false;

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

            return eventType == "DISCORD_POSTED_MESSAGE_MISSING"
                ? string.Equals(Text(root, "CardType"), "wom-only", StringComparison.OrdinalIgnoreCase)
                : Text(root, "Key")?.StartsWith("wom-only:", StringComparison.OrdinalIgnoreCase) == true;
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

    public static async Task<LifecycleEvent[]> PlayerHistoryAsync(
        TrackerDbContext db, int playerId, string username, int take, CancellationToken ct)
    {
        var recent = await db.LifecycleEvents.AsNoTracking()
            .Where(x => x.PlayerId == playerId && x.EventType != AppStatusConstants.EventType &&
                !x.EventType.StartsWith("WOM_ONLY_") && !NoPlayerEvents.Contains(x.EventType))
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(take)
            .ToListAsync(ct);
        // Keep the existing read bound. The global activity log retains records
        // whose historical storage owner does not match the identified subject.
        var subjects = await ResolveAsync(db, recent.Select(x =>
            new ActivitySource(x.Id, x.PlayerId, x.EventType, x.MetadataJson, username)), ct);
        return recent.Where(x => subjects[x.Id].PlayerId == playerId).ToArray();
    }
}
