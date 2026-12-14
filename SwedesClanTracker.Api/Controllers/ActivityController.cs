using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/activity")]
public class ActivityController(TrackerDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int? take, [FromQuery] bool? includeCleanup, CancellationToken ct)
    {
        var limit = Math.Clamp(take ?? 300, 1, 1000);
        var query = db.LifecycleEvents
            .Where(x => x.EventType != AppStatusConstants.EventType);

        if (includeCleanup != true)
        {
            query = query.Where(x =>
                x.EventType != "PROMOTION_DISCORD_DELETE_SCHEDULED" &&
                x.EventType != "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" &&
                x.EventType != "WOM_MISSING_DISCORD_DELETE_SCHEDULED" &&
                x.EventType != "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" &&
                x.EventType != "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED" &&
                x.EventType != "DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED");
        }

        var rows = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(limit)
            .Select(x => new
            {
                x.Id,
                x.PlayerId,
                x.EventType,
                x.MetadataJson,
                x.Status,
                x.CreatedAt,
                Player = db.Players
                    .Where(p => p.Id == x.PlayerId)
                    .Select(p => p.Username)
                    .FirstOrDefault()
            })
            .ToListAsync(ct);

        var metadataByEventId = rows.ToDictionary(x => x.Id, x => ReadMetadata(x.EventType, x.MetadataJson));
        var subjects = await ActivitySubject.ResolveAsync(db, rows.Select(x =>
            new ActivitySource(x.Id, x.PlayerId, x.EventType, x.MetadataJson, x.Player)), ct);

        return Ok(rows.Select(x => ToActivityEvent(
            x.Id, x.PlayerId, subjects[x.Id], x.EventType, metadataByEventId[x.Id], x.Status, x.CreatedAt,
            LifecycleActionHistory.Read(x.EventType, x.MetadataJson))));
    }

    private static ActivityEventDto ToActivityEvent(
        int id,
        int playerId,
        ActivitySubject subject,
        string eventType,
        Dictionary<string, string> metadata,
        string status,
        DateTimeOffset createdAt,
        LifecycleActionHistory? history)
    {
        var candidate = subject.Candidate;
        var displayName = subject.Name;
        var playerName = displayName ?? "Player";
        var title = HumanizeEventType(eventType);
        var description = displayName is null
            ? "Lifecycle event recorded by the app."
            : $"Related to {playerName}.";

        var actor = Pick(metadata, "HandledBy", "RequestedBy", "User", "IgnoredBy");
        var candidateId = Pick(metadata, "CandidateId");
        var commandName = Pick(metadata, "Command", "CommandName");
        var page = Pick(metadata, "Page");
        var oldRank = candidate?.OldRank ?? Pick(metadata, "OldRank");
        var newRank = candidate?.NewRank ?? Pick(metadata, "NewRank");
        var rankChange = oldRank is null || newRank is null ? null : $"{oldRank} -> {newRank}";
        var expectedRank = Pick(metadata, "ExpectedRank");
        var actualWomRole = Pick(metadata, "ActualWomRole");
        var mismatchDirection = Pick(metadata, "Direction");
        if (string.IsNullOrWhiteSpace(mismatchDirection) && expectedRank is not null && actualWomRole is not null)
        {
            mismatchDirection = GetWomRankMismatchDirection(expectedRank, actualWomRole);
        }
        var womOnlyRole = Pick(metadata, "ActualWomRole");
        var mismatchDescription = expectedRank is null || actualWomRole is null
            ? $"{playerName} has a Wise Old Man rank mismatch."
            : mismatchDirection switch
            {
                "higher" => $"{playerName} has Wise Old Man rank {actualWomRole}, which appears ahead of the database rank {expectedRank}.",
                "lower" => $"{playerName} has Wise Old Man rank {actualWomRole}, which appears behind the database rank {expectedRank}.",
                _ => $"{playerName} has Wise Old Man rank {actualWomRole}, but the database current rank is {expectedRank}."
            };
        var candidateReference = candidate is null
            ? candidateId is null ? "the promotion candidate" : $"promotion candidate #{candidateId}"
            : $"{candidate.Player} promotion from {candidate.OldRank} to {candidate.NewRank}";

        switch (eventType)
        {
            case "NEW_PLAYER":
                title = $"{playerName} added to tracker";
                description = "Found in the roster and opened for review.";
                break;
            case "MISSING_IN_ROSTER":
                title = $"{playerName} missing from roster";
                description = "Marked for review because the player was not found in the roster.";
                break;
            case "STATUS_UPDATED":
                title = $"{playerName} status updated";
                description = $"Status set to {FormatPlayerStatus(Pick(metadata, "Status")) ?? status}.";
                break;
            case "MERGE_SUGGESTED":
                title = "Possible rename detected";
                description = $"{Pick(metadata, "NewPlayer") ?? playerName} may be {Pick(metadata, "SuggestedPrevious") ?? "a previous player"}.";
                break;
            case "MERGE_ACTION_REQUIRED":
                title = "Rename review required";
                description = $"{Pick(metadata, "NewPlayer") ?? playerName} needs a rename decision.";
                break;
            case "MERGE_DISCORD_POSTED":
                title = "Rename review posted to Discord";
                description = $"{Pick(metadata, "NewPlayer") ?? playerName} rename review card was posted.";
                break;
            case "MERGE_SUPERSEDED_TEMPLE_MISSING":
                title = "Temple missing review superseded";
                description = $"{Pick(metadata, "PreviousPlayer") ?? playerName} Temple-missing review was suppressed while rename review is pending.";
                break;
            case "PRIORITY_UPDATE_REQUEST":
                title = "Priority update requested";
                description = $"{playerName} was queued for an immediate sync.";
                break;
            case "DISCORD_SLASH_COMMAND_USED":
                playerName = string.IsNullOrWhiteSpace(actor) ? "Player" : actor!;
                title = string.IsNullOrWhiteSpace(commandName)
                    ? "Discord slash command used"
                    : $"Discord slash command /{commandName}";
                var adminText = string.Equals(Pick(metadata, "AdminLocked"), "True", StringComparison.OrdinalIgnoreCase)
                    ? " Admin-locked command."
                    : "";
                var allowedText = string.Equals(Pick(metadata, "Allowed"), "False", StringComparison.OrdinalIgnoreCase)
                    ? " Request was denied."
                    : "";
                description = $"Slash command was used{ByActor(actor)}.{adminText}{allowedText}";
                break;
            case "TEMPLE_MISSING_ACTION_REQUIRED":
                title = "Temple review required";
                description = $"{playerName} needs a Temple add/remove decision.";
                break;
            case "WOM_MISSING_ACTION_REQUIRED":
                title = "Wise Old Man review required";
                description = $"{playerName} needs a Wise Old Man add/remove decision.";
                break;
            case "WOM_ONLY_ACTION_REQUIRED":
                title = "Wise Old Man only player review required";
                description = string.IsNullOrWhiteSpace(womOnlyRole)
                    ? $"{playerName} exists in Wise Old Man but is missing from Temple and tracker."
                    : $"{playerName} exists in Wise Old Man with role {womOnlyRole} but is missing from Temple and tracker.";
                break;
            case "TEMPLE_MISSING_DISCORD_POSTED":
                title = "Temple review posted to Discord";
                description = $"{playerName} missing-player review card was posted.";
                break;
            case "WOM_ONLY_DISCORD_POSTED":
                title = "Wise Old Man only review posted to Discord";
                description = string.IsNullOrWhiteSpace(womOnlyRole)
                    ? $"{playerName} action-required review card was posted."
                    : $"{playerName} action-required review card was posted with Wise Old Man role {womOnlyRole}.";
                break;
            case "WOM_MISSING_DISCORD_POSTED":
                title = "Wise Old Man review posted to Discord";
                description = $"{playerName} missing-player review card was posted.";
                break;
            case "DISCORD_POSTED_MESSAGE_MISSING":
                title = "Discord review card missing";
                var cardType = Pick(metadata, "CardType") ?? "review";
                description = $"{playerName} {cardType} card could not be found and will be reconciled.";
                break;
            case "DISCORD_REVIEW_REQUEUE_REQUESTED":
                title = "Review card requeue requested";
                description = $"{playerName} review card requeue was requested{ByActor(actor)}.";
                break;
            case "WOM_RANK_MISMATCH_REQUIRED":
                title = "Wise Old Man rank mismatch";
                description = $"{mismatchDescription} Officers need to update the rank in game/WiseOldMan or explicitly allow it.";
                break;
            case "WOM_RANK_MISMATCH_DISCORD_POSTED":
                title = "Wise Old Man rank alert posted";
                description = $"{mismatchDescription} A Discord alert was posted for officers.";
                break;
            case "WOM_RANK_MISMATCH_IGNORED":
                title = "Wise Old Man rank mismatch allowed";
                description = $"{playerName} is ignored for Wise Old Man rank mismatch alerts{ByActor(actor)}.";
                break;
            case "WOM_ONLY_IGNORED":
                title = "Wise Old Man only player ignored";
                description = $"{playerName} is ignored for Wise Old Man only tracking alerts{ByActor(actor)}.";
                break;
            case "PROMOTION_CANDIDATE_CREATED":
                title = "Promotion candidate created";
                description = rankChange is null
                    ? $"{playerName} became eligible for promotion."
                    : $"{playerName} became eligible for promotion: {rankChange}.";
                break;
            case "PROMOTION_DISCORD_POSTED":
                title = "Promotion posted to Discord";
                description = $"{candidateReference} was posted to Discord for review.";
                break;
            case "PROMOTION_SUPERSEDED_BY_MERGE":
                title = "Promotion superseded by rename";
                description = $"{candidateReference} was superseded while handling a rename flow and queued for cleanup/re-evaluation.";
                break;
            case "PROMOTION_DISCORD_DELETE_SCHEDULED":
                title = "Promotion Discord cleanup scheduled";
                description = $"{candidateReference} Discord message was queued for deletion.";
                break;
            case "DISCORD_MARK_RENAME_SUSPECT":
                title = "Discord marked rename suspect";
                description = $"{candidateReference} was marked as a possible rename{ByActor(actor)}.";
                break;
            case "PET_HISCORES_DISCORD_POSTED":
                title = "Pet hiscores page posted";
                description = page is null
                    ? "A pet hiscores message was posted."
                    : $"Pet hiscores page {page} was posted.";
                break;
            case "PET_HISCORES_BANNER_POSTED":
                title = "Pet hiscores banner posted";
                description = "The pet hiscores banner image was posted.";
                break;
            case "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED":
            case "WOM_MISSING_DISCORD_DELETE_SCHEDULED":
                title = "Discord cleanup scheduled";
                description = "A Discord message was queued for deletion.";
                break;
            case "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED":
            case "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED":
                title = "Discord cleanup scheduled";
                var messageDescription = Pick(metadata, "MessageDescription", "Extra.MessageDescription");
                description = string.IsNullOrWhiteSpace(messageDescription)
                    ? "A Discord message was queued for deletion."
                    : $"Queued for deletion: {messageDescription}.";
                break;
        }

        if (history is not null)
        {
            title = history.Title;
            description = history.Describe(playerName);
            actor = history.Actor;
        }

        return new ActivityEventDto(
            id,
            playerId,
            displayName,
            eventType,
            title,
            description,
            BuildGroups(eventType),
            PrimaryCategoryLabel(eventType),
            status,
            createdAt,
            actor,
            BuildDetails(metadata, candidate, history))
        {
            SubjectPlayerId = subject.PlayerId
        };
    }

    private static string ByActor(string? actor) => string.IsNullOrWhiteSpace(actor) ? "" : $" by {actor}";

    private static IReadOnlyList<string> BuildGroups(string eventType)
    {
        if (IsDiscordCleanupEvent(eventType))
        {
            return ["discord"];
        }

        var groups = new List<string>();
        if (eventType is "NEW_PLAYER" or "MISSING_IN_ROSTER" or "STATUS_UPDATED" or "MERGE_SUGGESTED" ||
            eventType.Contains("MISSING", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("RANK_MISMATCH", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("RENAME", StringComparison.OrdinalIgnoreCase))
        {
            groups.Add("players");
        }
        if (eventType.Contains("PROMOTION", StringComparison.OrdinalIgnoreCase))
        {
            groups.Add("promotions");
        }
        if (eventType.StartsWith("WOM_", StringComparison.OrdinalIgnoreCase))
        {
            groups.Add("players");
            groups.Add("discord");
        }
        if (eventType.Contains("DISCORD", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("PET_HISCORES", StringComparison.OrdinalIgnoreCase))
        {
            groups.Add("discord");
        }
        if (eventType.Contains("COMMAND", StringComparison.OrdinalIgnoreCase))
        {
            groups.Add("commands");
        }
        if (eventType.Contains("ACTION", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("REVIEW", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("RANK_MISMATCH", StringComparison.OrdinalIgnoreCase) ||
            eventType is "STATUS_UPDATED" or "MERGE_SUGGESTED")
        {
            groups.Add("review");
        }
        if (eventType.Contains("DELETE_SCHEDULED", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("PRIORITY", StringComparison.OrdinalIgnoreCase) ||
            groups.Count == 0)
        {
            groups.Add("system");
        }
        return groups.Distinct().ToArray();
    }

    private static string PrimaryCategoryLabel(string eventType)
    {
        if (IsDiscordCleanupEvent(eventType)) return "Discord";
        if (eventType.Contains("COMMAND", StringComparison.OrdinalIgnoreCase)) return "Command";
        if (eventType.Contains("PROMOTION", StringComparison.OrdinalIgnoreCase)) return "Promotion";
        if (eventType.Contains("DISCORD", StringComparison.OrdinalIgnoreCase) ||
            eventType.Contains("PET_HISCORES", StringComparison.OrdinalIgnoreCase)) return "Discord";
        if (eventType.Contains("RANK_MISMATCH", StringComparison.OrdinalIgnoreCase)) return "Player";
        if (eventType.StartsWith("WOM_", StringComparison.OrdinalIgnoreCase)) return "Player";
        if (eventType.Contains("MISSING", StringComparison.OrdinalIgnoreCase) ||
            eventType is "NEW_PLAYER" or "STATUS_UPDATED" or "MERGE_SUGGESTED") return "Player";
        return "System";
    }

    private static bool IsDiscordCleanupEvent(string eventType)
    {
        return eventType is
                "PROMOTION_DISCORD_DELETE_SCHEDULED" or
                "TEMPLE_MISSING_DISCORD_DELETE_SCHEDULED" or
                "WOM_MISSING_DISCORD_DELETE_SCHEDULED" or
                "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" or
                "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED" ||
            (eventType.Contains("DISCORD", StringComparison.OrdinalIgnoreCase) &&
             eventType.Contains("DELETE", StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<ActivityDetailDto> BuildDetails(Dictionary<string, string> metadata, PromotionActivityInfo? candidate, LifecycleActionHistory? history)
    {
        // Result-shaped raw fields are not proof of success. Re-add only those
        // supported by the recorded outcome, never the linked candidate's rank.
        var details = metadata
            .Where(x => x.Key.ToLowerInvariant() is not ("acceptedrank" or "acceptedrole" or "updatedrole" or "dbrankafter" or "womrankafter"))
            .Where(x => history is null || x.Key.ToLowerInvariant() is not ("requestedrank" or "requestedrole" or "newrank" or "previousrank"))
            .Where(x => !IsSensitiveKey(x.Key) && !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => new ActivityDetailDto(HumanizeKey(x.Key), FormatDetailValue(x.Key, x.Value)))
            .ToList();

        if (candidate is not null)
        {
            AddDetailIfMissing(details, "Candidate Id", candidate.Id.ToString(CultureInfo.InvariantCulture));
            AddDetailIfMissing(details, "Old Rank", candidate.OldRank);
            AddDetailIfMissing(details, "Candidate Rank", candidate.NewRank);
            AddDetailIfMissing(details, "Promotion Status", candidate.Status);
            AddDetailIfMissing(details, "Reason", candidate.Reason);
        }

        var actor = Pick(metadata, "HandledBy", "RequestedBy", "User", "IgnoredBy");
        AddDetailIfMissing(details, "Handled By", history is null ? actor : history.Actor);
        if (history is not null)
        {
            foreach (var (label, value) in history.Facts)
                AddDetailIfMissing(details, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(label), value);
        }

        return details.ToArray();
    }

    private static Dictionary<string, string> ReadMetadata(string eventType, string metadataJson)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Only the allowlisted history facts belong to a write attempt. Never
        // flatten provider responses or merge in a candidate's later status.
        if (eventType is LifecycleActionHistory.PromotionWriteAttempt or PromotionWomRecovery.ReconciledEvent) return values;
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return values;

            // Historical jobs may include both a credential and a free-form
            // copy of a private reply. Don't flatten these into activity data.
            var slashReply = eventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED" &&
                doc.RootElement.TryGetProperty("Extra", out var extra) && extra.ValueKind == JsonValueKind.Object &&
                extra.TryGetProperty("Reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
                reason.GetString()!.StartsWith("slash-", StringComparison.OrdinalIgnoreCase);
            if (slashReply || eventType is "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED" or "DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED")
            {
                if (doc.RootElement.TryGetProperty("DeletionOutcome", out var outcome) &&
                    outcome.ValueKind == JsonValueKind.String &&
                    outcome.GetString() is "DELETED" or "NOT_FOUND" or "REJECTED" or "INVALID" or "EXPIRED")
                    values["DeletionOutcome"] = outcome.GetString()!;
                if (doc.RootElement.TryGetProperty("HttpStatus", out var status) && status.ValueKind == JsonValueKind.Number &&
                    status.TryGetInt32(out var code) && code is >= 100 and <= 599)
                    values["HttpStatus"] = code.ToString(CultureInfo.InvariantCulture);
                return values;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                AddMetadataValue(values, prop.Name, prop.Value);
            }
        }
        catch
        {
            values["Metadata"] = "Unreadable metadata";
        }
        return values;
    }

    private static void AddMetadataValue(Dictionary<string, string> values, string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in value.EnumerateObject())
            {
                if (!values.ContainsKey(prop.Name))
                {
                    values[prop.Name] = JsonValueToString(prop.Value);
                }
                else
                {
                    values[$"{name}.{prop.Name}"] = JsonValueToString(prop.Value);
                }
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

    private static void AddDetailIfMissing(List<ActivityDetailDto> details, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (details.Any(x => string.Equals(x.Label, label, StringComparison.OrdinalIgnoreCase))) return;
        details.Add(new ActivityDetailDto(label, value));
    }

    private static bool IsSensitiveKey(string key)
    {
        return key.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("VerificationCode", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatDetailValue(string key, string value)
    {
        if (key.Equals("Status", StringComparison.OrdinalIgnoreCase))
        {
            return FormatPlayerStatus(value) ?? value;
        }
        return value;
    }

    private static string? FormatPlayerStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (int.TryParse(value, out var numeric) && Enum.IsDefined(typeof(PlayerStatus), numeric))
        {
            return ((PlayerStatus)numeric).ToString();
        }
        return value;
    }



    private static string HumanizeEventType(string eventType) => HumanizeKey(eventType);

    private static string HumanizeKey(string key)
    {
        var text = key.Replace("_", " ");
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant());
    }

    private static string GetWomRankMismatchDirection(string expectedRank, string actualWomRole)
    {
        var expected = RankRules.RankOrder(expectedRank);
        var actual = RankRules.RankOrder(actualWomRole);
        if (actual > expected) return "higher";
        if (actual < expected) return "lower";
        return "different";
    }
}

public record ActivityEventDto(
    int Id,
    int PlayerId,
    string? Player,
    string EventType,
    string Title,
    string Description,
    IReadOnlyList<string> Groups,
    string CategoryLabel,
    string Status,
    DateTimeOffset CreatedAt,
    string? Actor,
    IReadOnlyList<ActivityDetailDto> Details)
{
    // PlayerId is the persisted owner FK retained for legacy wire compatibility.
    // Only SubjectPlayerId identifies a player profile for the displayed subject.
    public int? SubjectPlayerId { get; init; }
}

public record ActivityDetailDto(string Label, string Value);
