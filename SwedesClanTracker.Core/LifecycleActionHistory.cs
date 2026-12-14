using System.Globalization;
using System.Text.Json;

namespace SwedesClanTracker.Core;

/// <summary>
/// Read-only interpretation of an action's original audit entry. The lifecycle status
/// tracks message handling, and a linked promotion candidate can change later. Neither
/// is evidence that a rank, provider operation or rename succeeded.
/// </summary>
public sealed record LifecycleActionHistory(
    string Title,
    string? Action,
    string? Actor,
    string? Target,
    IReadOnlyList<(string Label, string Value)> Facts)
{
    public const string PromotionWriteAttempt = PromotionWomAttempt.EventType;
    private bool IsConfirmedMerge { get; init; }

    public string Summary => Title + (Facts.Count == 0 ? "" : ": " +
        (IsConfirmedMerge && Facts.Count == 2
            ? $"{Facts[0].Value} -> {Facts[1].Value}"
            : string.Join("; ", Facts.Select(x => $"{x.Label}: {x.Value}"))));

    public string Describe(string subject) => $"{subject}: {Summary}." +
        (Actor is null ? "" : $" Handled by {Actor}.");

    public static LifecycleActionHistory? Read(string eventType, string? json)
    {
        var category = eventType switch
        {
            PriorityUpdateRequest.EventType => "Priority update",
            PromotionWriteAttempt => "Wise Old Man role request",
            PromotionWomRecovery.ReconciledEvent => "Wise Old Man hold review",
            "PROMOTION_DISCORD_ACTION_APPLIED" => "Promotion",
            "PROMOTION_DISCORD_RANK_ACTION_APPLIED" => "Discord rank update",
            "WOM_ROLE_UPDATE_APPLIED" => "Wise Old Man role update",
            "WOM_RANK_MISMATCH_ACTION_APPLIED" => "Rank mismatch action",
            "MERGE_ACTION_APPLIED" => "Rename",
            "TEMPLE_NAME_CHANGE_ACTION_APPLIED" => "Temple name change",
            "TEMPLE_MISSING_ACTION_APPLIED" => "Temple review",
            "WOM_MISSING_ACTION_APPLIED" => "Wise Old Man review",
            "WOM_ONLY_ACTION_APPLIED" => "Wise Old Man only review",
            _ => null
        };
        if (category is null) return null;

        var fields = ReadFields(json);
        string? Text(string key) => fields.GetValueOrDefault(key);
        bool? Flag(string key) => bool.TryParse(Text(key), out var value) ? value : null;

        var action = Text("Action")?.ToLowerInvariant();
        var actor = Text("HandledBy") ?? Text("RequestedBy") ?? Text("User") ?? Text("IgnoredBy");
        var target = eventType == "WOM_ONLY_ACTION_APPLIED" ? Text("Username") ?? Text("Player") : Text("Player");
        var facts = new List<(string, string)>();
        void Fact(string label, string? value)
        {
            if (value is not null) facts.Add((label, value));
        }
        LifecycleActionHistory Result(string title) => new(title, action, actor, target, facts);
        LifecycleActionHistory Unknown() => Result($"{category} outcome unknown");

        if (eventType == PriorityUpdateRequest.EventType)
        {
            // A retry can still succeed. Only the terminal outcome is a failure.
            if (Text("Outcome") != "Failed") return null;
            Fact("Last attempt", Text("LastFailure") switch
            {
                "NoStats" => "Temple returned no stats",
                "Timeout" => "Provider timed out",
                "ProviderError" => "Provider lookup failed",
                _ => null
            });
            return Result($"{category} failed");
        }

        if (eventType == PromotionWomRecovery.ReconciledEvent)
        {
            if (Text("RequestedRole") is not { } requested || !RankRules.IsKnownClanRank(requested) ||
                Text("ObservedRole") is not { } observed || !RankRules.IsKnownClanRank(observed) ||
                RankRules.RankOrder(observed) < RankRules.RankOrder(requested)) return Unknown();
            Fact("Requested role", requested);
            Fact("Observed role", observed);
            return Result("Wise Old Man hold reconciled (observation only)");
        }

        if (eventType == PromotionWriteAttempt)
        {
            // The journal can close after a later reconciliation. Neither DONE nor
            // the candidate's eventual rank proves what happened to this request.
            if (Text("RequestedRole") is { } role && RankRules.IsKnownClanRank(role))
                Fact("Requested role", role);
            var code = int.TryParse(Text("HttpStatus"), CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null;
            if (code is >= 100 and <= 599) Fact("HTTP status", code.Value.ToString(CultureInfo.InvariantCulture));
            var outcome = Text("Outcome") switch
            {
                "NotSent" when code is null or 0 => "not sent",
                "Rejected" when code is null or (>= 400 and < 500 and not 408) => "rejected",
                "Acknowledged" when code is >= 200 and < 300 && Flag("Success") != false =>
                    "acknowledged (not a tracker approval)",
                _ => "outcome unknown"
            };
            return new($"{category} {outcome}", "Role write attempt", Text("HandledBy"), target, facts);
        }

        if (eventType is "PROMOTION_DISCORD_ACTION_APPLIED" or "PROMOTION_DISCORD_RANK_ACTION_APPLIED")
        {
            Fact("Candidate starting rank", Text("PreviousRank") ?? Text("OldRank"));
            if (Text("RequestedRank") is { } requested) Fact("Requested rank", requested);
            else Fact("Proposed rank", Text("NewRank"));
        }
        if (eventType == "WOM_ROLE_UPDATE_APPLIED" ||
            (eventType == "WOM_RANK_MISMATCH_ACTION_APPLIED" && action == "sync_db_to_wom"))
            Fact("Requested role", Text("RequestedRole"));

        var success = Flag("Success");
        var stale = Flag("Stale");
        var httpFailed = int.TryParse(Text("HttpStatus"), CultureInfo.InvariantCulture, out var status) &&
            status > 0 && status is not (>= 200 and < 300);
        if (success == false || httpFailed || Flag("WomUpdateSuccess") == false)
            return Result($"{category} failed");
        // The mismatch producer also sets Stale after a failed outbound WOM update.
        if (stale == true) return Result($"{category} stale or unsuccessful");
        if (Flag("Skipped") == true) return Result($"{category} skipped");
        if (Flag("AlreadyCorrect") == true) return Result($"{category} not needed (already correct)");
        if (action is "reject" or "rejected") return Result($"{category} rejected");
        if (action == "dismiss") return Result($"{category} dismissed");

        switch (eventType)
        {
            case "PROMOTION_DISCORD_ACTION_APPLIED":
                if (action == "rename") return Result("Promotion flagged for rename review");
                if (action != "approve") return Unknown();
                // Historical web decisions identify the candidate but no accepted rank.
                if (Text("AcceptedRank") is not { } rank) return Result("Promotion approval recorded (rank unknown)");
                Fact("Accepted rank", rank);
                return Result("Promotion approved");

            case "PROMOTION_DISCORD_RANK_ACTION_APPLIED":
                if (action != "set" || success != true) return Unknown();
                if (Text("AcceptedRank") is not { } discordRank) return Result("Discord rank update succeeded (rank unknown)");
                Fact("Accepted rank", discordRank);
                return Result("Discord rank updated");

            case "WOM_ROLE_UPDATE_APPLIED":
                // Failed slash commands have stored the requested role in UpdatedRole.
                if (success != true) return Unknown();
                // A successful HTTP response may not include a role; the client can
                // record the requested value instead. This is not a fresh roster read.
                if (Text("UpdatedRole") is not { } role) return Result("Wise Old Man role update recorded (role unknown)");
                Fact("Recorded role", role);
                return Result("Wise Old Man role update recorded");

            case "WOM_RANK_MISMATCH_ACTION_APPLIED":
                if (action == "ignore") return Result("Rank mismatch ignored");
                if (stale != false && success != true) return Unknown();
                if (action == "sync_wom_to_db" && Text("DbRankAfter") is { } databaseRank)
                {
                    Fact("Database rank after", databaseRank);
                    return Result("Tracker rank update recorded");
                }
                if (action == "sync_db_to_wom" && (Text("UpdatedRole") ?? Text("WomRankAfter")) is { } womRank)
                {
                    // A 2xx may still report a different role than the tracker requested.
                    Fact("Recorded role", womRank);
                    return Result("Wise Old Man rank update recorded");
                }
                return Unknown();

            case "MERGE_ACTION_APPLIED":
                if (action == "abort") return Result("Rename review aborted");
                if (action is not ("confirm" or "merge" or "reassign" or "manual-reassign")) return Unknown();
                Fact("Previous name", Text("PreviousPlayer"));
                Fact("New name", Text("CanonicalPlayer") ?? Text("NewPlayer"));
                return Result("Rename confirmed") with { IsConfirmedMerge = true };

            case "TEMPLE_NAME_CHANGE_ACTION_APPLIED":
                if (action == "decline") return Result("Temple name change declined");
                if (action != "confirm") return Unknown();
                Fact("Previous name", Text("PreviousUsername"));
                Fact("New name", Text("NewUsername"));
                return Result("Name confirmed for manual Temple follow-up");

            default:
                return (eventType, action) switch
                {
                    ("TEMPLE_MISSING_ACTION_APPLIED", "remove") or ("WOM_MISSING_ACTION_APPLIED", "remove")
                        => Result("Tracker removal recorded"),
                    ("TEMPLE_MISSING_ACTION_APPLIED", "add") => Result("Temple reinstatement recorded"),
                    ("WOM_MISSING_ACTION_APPLIED", "reinstate") => Result("Wise Old Man reinstatement recorded"),
                    ("WOM_ONLY_ACTION_APPLIED", "add") => Result("Temple addition recorded"),
                    ("WOM_ONLY_ACTION_APPLIED", "ignore") => Result("Wise Old Man only review ignored"),
                    ("WOM_ONLY_ACTION_APPLIED", "unignore") => Result("Ignore policy removed"),
                    _ => Unknown()
                };
        }
    }

    private static Dictionary<string, string> ReadFields(string? json)
    {
        // Only top-level scalar fields belong to the action. Nested response bodies
        // or numeric/boolean rank values are not confirmation.
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return fields;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return fields;
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                var key = field.Name.ToLowerInvariant();
                var isFlag = key is "success" or "skipped" or "alreadycorrect" or "stale" or "womupdatesuccess";
                var value = field.Value.ValueKind switch
                {
                    JsonValueKind.String => field.Value.GetString()?.Trim(),
                    JsonValueKind.True or JsonValueKind.False when isFlag => field.Value.ToString(),
                    JsonValueKind.Number when key == "httpstatus" => field.Value.GetRawText(),
                    _ => null
                };
                if (isFlag && field.Value.ValueKind != JsonValueKind.Null && !bool.TryParse(value, out _)) return [];
                if (value is { Length: > 0 and <= 512 } && !fields.TryAdd(field.Name, value)) return [];
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return fields;
    }
}
