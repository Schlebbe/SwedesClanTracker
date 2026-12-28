using System.Text.Json.Nodes;

namespace SwedesClanTracker.Core;

// Clan players who aren't in the in-game clan. WOM keeps them as Member, and only because the
// people who sync list them in the plugin. The mark is an ignored Member mismatch with Outside set.
public static class OutsidePlayers
{
    public const string IgnoredEventType = "WOM_RANK_MISMATCH_IGNORED";

    public static bool IsMarked(LifecycleEvent row) => row is { EventType: IgnoredEventType, Status: "OPEN" } &&
        LifecycleMetadataMatcher.HasStringProperty(row.MetadataJson, "Outside", "true");

    public static bool IgnoresMember(LifecycleEvent row) => RankRules.IsWomMember(IgnoredRole(row));

    // An in-game sync gives everybody in the clan their rank, so another rank than the one the
    // player was marked with means that they are in the clan again.
    public static bool Covers(LifecycleEvent row, string? womRole) => IsMarked(row) &&
        (RankRules.IsWomMember(womRole) || RankRules.IsExactKnownClanRankMatch(IgnoredRole(row), womRole ?? ""));

    public static void Mark(LifecycleEvent row, string? womRole)
    {
        var data = JsonNode.Parse(row.MetadataJson)!.AsObject();
        data["Outside"] = true;
        data["ActualWomRole"] = RankRules.IsKnownClanRank(womRole ?? "") ? womRole : "member";
        row.MetadataJson = data.ToJsonString();
    }

    // Follows the role that WOM shows. A rank left from before the mark counts until WOM says Member.
    public static void Follow(LifecycleEvent row, string womRole)
    {
        if (Covers(row, womRole))
        {
            if (RankRules.IsWomMember(womRole) && !IgnoresMember(row)) Mark(row, womRole);
        }
        else if (RankRules.IsKnownClanRank(womRole) && (IsMarked(row) || IgnoresMember(row))) row.Status = "DONE";
    }

    private static string IgnoredRole(LifecycleEvent row) =>
        LifecycleMetadataMatcher.TryGetStringProperty(row.MetadataJson, "ActualWomRole", out var role) ? role : "";
}
