using System.Reflection;
using Discord;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker.Tests;

public sealed class DiscordHistoryTests
{
    [Theory]
    [InlineData("PROMOTION_DISCORD_ACTION_APPLIED", """{"Action":"dismiss","NewRank":"General"}""", "dismissed")]
    [InlineData("PROMOTION_DISCORD_RANK_ACTION_APPLIED", """{"Action":"set","RequestedRank":"Captain","Success":false}""", "failed")]
    [InlineData("WOM_RANK_MISMATCH_ACTION_APPLIED", """{"Player":"Target","Action":"sync_db_to_wom","Stale":true,"WomRankAfter":"General"}""", "stale")]
    [InlineData("WOM_ROLE_UPDATE_APPLIED", """{"Player":"Target","RequestedRole":"Captain","UpdatedRole":"Captain","Success":false}""", "failed")]
    [InlineData("WOM_ROLE_UPDATE_APPLIED", """{"Player":"Target","RequestedRole":"Captain","UpdatedRole":"Captain","Skipped":true,"Success":true}""", "skipped")]
    public void History_embed_does_not_convert_a_request_into_a_success(string eventType, string json, string expected)
    {
        var field = Render(eventType, json);
        Assert.Contains(expected, field.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expected, field.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("accepted", field.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("resolved", field.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" -> ", field.Value);
        Assert.Contains("unavailable (historical event)", field.Value);
        if (eventType.StartsWith("WOM_", StringComparison.Ordinal))
        {
            Assert.Contains("Target", field.Value);
            Assert.DoesNotContain("Carrier", field.Value);
        }
    }

    [Fact]
    public void Hold_review_is_an_observation_not_a_role_write_or_candidate_approval()
    {
        var field = Render(PromotionWomRecovery.ReconciledEvent,
            """{"Player":"Original","RequestedRole":"Commander","ObservedRole":"Captain","HandledBy":"Verifier"}""");
        Assert.Contains("observation only", field.Name);
        Assert.Contains("Observed role: Captain", field.Value);
        Assert.Contains("Original", field.Value);
        Assert.Contains("Verifier", field.Value);
        Assert.DoesNotContain("Carrier", field.Value);
        Assert.DoesNotContain("General", field.Value);
        Assert.DoesNotContain("approved", field.Value);
    }

    [Fact]
    public void History_embed_keeps_the_original_target_of_a_rejected_role_request()
    {
        var field = Render("PROMOTION_WOM_WRITE_ATTEMPT",
            """{"Player":"Target","RequestedRole":"Captain","Outcome":"Rejected","HttpStatus":403,"HandledBy":"First"}""");
        Assert.Contains("rejected", field.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Target", field.Value);
        Assert.Contains("Requested role: Captain", field.Value);
        Assert.Contains("First", field.Value);
        Assert.DoesNotContain("Carrier", field.Value);
        Assert.DoesNotContain("General", field.Value);
    }

    [Fact]
    public void History_embed_separates_recorded_result_from_proposed_rank()
    {
        var field = Render("PROMOTION_DISCORD_RANK_ACTION_APPLIED",
            """{"Action":"set","RequestedRank":"General","AcceptedRank":"Captain","HandledBy":"Officer","Success":true}""");
        Assert.Contains("Requested rank: General", field.Value);
        Assert.Contains("Accepted rank: Captain", field.Value);
        Assert.Contains("Handled by Officer", field.Value);
        Assert.Contains("<t:1700000000:R>", field.Name);
    }

    [Theory]
    [InlineData("Captain")]
    [InlineData("General")]
    public void History_embed_reports_the_WOM_update_without_claiming_ranks_are_in_sync(string recorded)
    {
        var field = Render("WOM_RANK_MISMATCH_ACTION_APPLIED", JsonUtil.Serialize(new
        {
            Player = "Target", Action = "sync_db_to_wom", RequestedRole = "General", DbRankBefore = "General",
            UpdatedRole = recorded, WomRankAfter = recorded, Stale = false, HttpStatus = 200, HandledBy = "Officer"
        }));
        Assert.Equal("<t:1700000000:R> | Wise Old Man rank update recorded", field.Name);
        Assert.Equal($"`Target`: Wise Old Man rank update recorded: Requested role: General; Recorded role: {recorded}.\nHandled by Officer", field.Value);
    }

    // Exercise both the heading and body produced by /history without connecting a bot.
    private static EmbedField Render(string eventType, string json)
    {
        var type = typeof(DiscordPromotionBotWorker);
        var rowType = type.GetNestedType("HistoryEventRow", BindingFlags.NonPublic)!;
        var rows = Array.CreateInstance(rowType, 1);
        var metadata = type.GetMethod("ReadLifecycleMetadata", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [json]);
        var row = Activator.CreateInstance(rowType, 1, 1, "Carrier", eventType, metadata, "DONE",
            DateTimeOffset.FromUnixTimeSeconds(1700000000), "Commander", "General", LifecycleActionHistory.Read(eventType, json));
        rows.SetValue(row, 0);
        using var worker = new DiscordPromotionBotWorker(null!, null!, null!, null!, null!, null!, null!);
        var build = type.GetMethod("BuildHistoryEmbed", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var embed = Assert.IsType<Embed>(build.Invoke(worker, [rows, 1, false]));
        return Assert.Single(embed.Fields);
    }
}
