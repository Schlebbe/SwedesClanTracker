using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    private static Discord.Embed OriginalMissingAlert(bool wom) => new Discord.EmbedBuilder()
        .WithTitle(wom ? "WiseOldMan Membership Missing" : "Temple Membership Missing")
        .WithDescription("Unresolved alert")
        .AddField("Player", "Old alert name")
        .AddField("Current Rank", "Captain")
        .AddField("Status", "MISSING_PENDING_REVIEW")
        .AddField("Temple", wom ? "Added" : "Missing")
        .AddField("WiseOldMan", wom ? "Missing" : "Added")
        .WithFooter("Original alert")
        .Build();

    private static void AssertMissingResultCard(
        Discord.Embed card, string username, string action, string provenance, string temple, string wom)
    {
        Assert.Equal("Membership review handled", card.Title);
        Assert.Null(card.Description);
        Assert.Equal(["Player", "Tracker result", "Temple", "Wise Old Man"], card.Fields.Select(f => f.Name));
        Assert.Equal(username, card.Fields[0].Value);
        Assert.Equal(action == "remove" ? "Removal recorded" : "Reactivated", card.Fields[1].Value);
        Assert.Equal(temple, card.Fields[2].Value);
        Assert.Equal(wom, card.Fields[3].Value);
        Assert.Equal(provenance, card.Footer?.Text);
    }

    [Theory]
    [InlineData("add", "recorded", "request accepted; membership not checked", "skipped (not configured); membership not checked")]
    [InlineData("remove", "recorded", "not requested; membership not checked", "request failed (HTTP 503); roster confirms absence")]
    [InlineData("add", "legacy", "Evidence unavailable", "Evidence unavailable")]
    [InlineData("remove", "invalid", "Evidence unavailable", "Evidence unavailable")]
    [InlineData("add", "partial", "request accepted; membership not checked", "Evidence unavailable")]
    public async Task Delayed_missing_web_results_use_recorded_evidence_not_the_alert_or_a_later_episode(
        string action, string scenario, string templeText, string womText)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Later name", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var data = new Dictionary<string, object>
        {
            ["RequiredEventId"] = 100, ["ReviewVersion"] = "bound", ["Player"] = "Reviewed name",
            ["Action"] = action, ["HandledBy"] = "reviewer", ["Source"] = "web"
        };
        var accepted = new MissingProviderOutcome(MissingWrite.Accepted, 200);
        if (scenario == "recorded") data["Providers"] = action == "add"
            ? new MissingProviderOutcomes { Temple = accepted, Wom = new(MissingWrite.SkippedUnconfigured) }
            : new MissingProviderOutcomes { Wom = new(MissingWrite.Failed, 503, MissingMembership.Absent) };
        if (scenario == "invalid") data["Providers"] = new { Temple = new { }, Wom = "private-response" };
        if (scenario == "partial") data["Providers"] = new
        {
            Temple = accepted, Wom = new { Request = "private-response", Membership = "Present" }
        };

        var applied = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "TEMPLE_MISSING_ACTION_APPLIED", MetadataJson = JsonUtil.Serialize(data),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-20)
        };
        var post = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "TEMPLE_MISSING_DISCORD_POSTED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new { RequiredEventId = 100, ReviewVersion = "bound", ChannelId = 321UL, DiscordMessageId = 900UL })
        };
        db.AddRange(applied, post);
        await db.SaveChangesAsync();
        var card = new FakeMessageState { SourceEmbed = OriginalMissingAlert(wom: false) };
        var channel = CreateFakeMessageChannel(card, 321UL, 900UL);
        var http = new RecordingHttpClientFactory();
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "ProcessTempleMissingActionUpdates", CancellationToken.None);

        Assert.Equal(1, card.ModifyCalls);
        var rendered = Assert.IsType<Discord.Embed>(card.ModifiedEmbed);
        AssertMissingResultCard(rendered, "Reviewed name", action, $"Handled by reviewer ({action}) via web", templeText, womText);
        Assert.Equal(applied.CreatedAt, rendered.Timestamp);
        Assert.Equal(0, http.RequestCount);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal("DONE", applied.Status);
        Assert.Equal(JsonUtil.Serialize(data), applied.MetadataJson);
    }

    [Theory]
    [InlineData("add", "accepted", 3, 0, true, "request accepted; roster confirms membership", "request accepted; membership not checked")]
    [InlineData("add", "temple-failed", 2, 0, false, "request failed", "request accepted")]
    [InlineData("add", "temple-absent", 3, 0, false, "request accepted; roster confirms absence", "request accepted")]
    [InlineData("add", "temple-invalid", 3, 0, false, "request accepted; membership could not be verified", "request accepted")]
    [InlineData("add", "wom-unavailable", 2, 1, false, "request accepted", "request failed (HTTP 503); membership could not be verified")]
    [InlineData("add", "wom-present", 3, 1, true, "request accepted; roster confirms membership", "request failed (HTTP 503); roster confirms membership")]
    [InlineData("remove", "disabled", 1, 0, true, "not requested; roster confirms absence", "skipped (not configured); membership not checked")]
    [InlineData("remove", "temple-remove", 2, 1, true, "request accepted; roster confirms absence", "not requested; roster confirms absence")]
    [InlineData("remove", "wom-absent", 2, 1, true, "not requested; roster confirms absence", "request failed (HTTP 503); roster confirms absence")]
    [InlineData("reinstate", "disabled", 0, 1, true, "not requested; membership not checked", "skipped (not configured); roster confirms membership")]
    [InlineData("reinstate", "wom-absent", 1, 1, false, "not requested", "request failed (HTTP 503); roster confirms absence")]
    public async Task Missing_Discord_outcomes_report_each_request_and_only_observed_membership(
        string action, string scenario, int requests, int reads, bool applied, string templeText, string womText)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Missing", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var prefix = action == "reinstate" || scenario == "temple-remove" ? "WOM" : "TEMPLE";
        var required = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = prefix + "_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.Add(required);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [player.Username] = scenario is "wom-absent" or "temple-remove" ? null : "member"
        });
        var freshReads = 0;
        wom.FreshRolesRead = async () =>
        {
            freshReads++;
            if (scenario == "wom-unavailable") throw new HttpRequestException("private-response");
            if (scenario == "temple-remove")
            {
                // A Temple sighting does not supersede evidence of WOM absence.
                player.LastSeen = player.LastSeen.AddMinutes(1);
                await db.SaveChangesAsync();
            }
            return await wom.GetMemberRolesAsync(default);
        };
        var http = new RecordingHttpClientFactory([player.Username])
        {
            RosterJson = action == "remove" ? "[]" : scenario switch { "temple-absent" => "[]", "temple-invalid" => "private-response", _ => null },
            StatusFor = request => request.Method != HttpMethod.Get &&
                (request.RequestUri!.Host == "api.wiseoldman.net" ? scenario.StartsWith("wom-") : scenario == "temple-failed")
                    ? HttpStatusCode.ServiceUnavailable
                    : HttpStatusCode.OK
        };
        await using var provider = BuildProvider(db, wom);
        var replies = new List<string>();
        var updates = new List<Discord.Embed>();
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { replies.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, embed) =>
            {
                updates.Add(Assert.IsType<Discord.Embed>(embed));
                return Task.CompletedTask;
            }
        }, disableWomWrites: scenario == "disabled");

        var parts = new[] { prefix == "WOM" ? "wommissing" : "missing", action, player.Id.ToString(), await VersionAsync(db, player.Id) };
        var component = CreateComponent(sourceEmbed: OriginalMissingAlert(prefix == "WOM"));
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", component, parts);

        Assert.Equal(requests, http.RequestCount);
        Assert.Equal(reads, freshReads);
        if (applied)
        {
            Assert.Empty(replies);
            AssertMissingResultCard(Assert.Single(updates), player.Username, action,
                $"Handled by tester ({action}) via discord", templeText, womText);
        }
        else
        {
            Assert.Empty(updates);
            var text = Assert.Single(replies);
            Assert.Contains("Temple: " + templeText, text);
            Assert.Contains("Wise Old Man: " + womText, text);
            Assert.DoesNotContain("private-response", text);
        }
        db.ChangeTracker.Clear();
        var status = (await db.Players.SingleAsync()).Status;
        Assert.Equal(applied ? "DONE" : "OPEN", (await db.LifecycleEvents.SingleAsync(e => e.Id == required.Id)).Status);
        var result = await db.LifecycleEvents.SingleOrDefaultAsync(e => e.EventType == prefix + "_MISSING_ACTION_APPLIED");
        if (!applied)
        {
            Assert.Null(result);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, status);
            return;
        }

        Assert.Equal(action == "remove" ? PlayerStatus.REMOVED_CONFIRMED : PlayerStatus.ACTIVE, status);
        Assert.NotNull(result);
        Assert.DoesNotContain("private-response", result.MetadataJson);
        using var metadata = JsonDocument.Parse(result.MetadataJson);
        var providers = metadata.RootElement.GetProperty("Providers");
        Assert.Equal(action == "add" ? "Present" : action == "remove" ? "Absent" : "NotChecked",
            providers.GetProperty("Temple").GetProperty("Membership").GetString());
        Assert.Equal(scenario switch
            {
                "disabled" => "SkippedUnconfigured", "accepted" => "Accepted", "temple-remove" => "NotRequested", _ => "Failed"
            },
            providers.GetProperty("Wom").GetProperty("Request").GetString());
    }
}
