using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("add", "accepted", 3, 0, true, "request accepted; roster confirms membership", "request accepted; membership not checked")]
    [InlineData("add", "temple-failed", 2, 0, false, "request failed", "request accepted")]
    [InlineData("add", "temple-absent", 3, 0, false, "request accepted; roster confirms absence", "request accepted")]
    [InlineData("add", "temple-invalid", 3, 0, false, "request accepted; membership could not be verified", "request accepted")]
    [InlineData("add", "wom-unavailable", 2, 1, false, "request accepted", "request failed (HTTP 503); membership could not be verified")]
    [InlineData("add", "wom-present", 3, 1, true, "request accepted; roster confirms membership", "request failed (HTTP 503); roster confirms membership")]
    [InlineData("remove", "disabled", 0, 0, true, "not requested", "skipped (not configured)")]
    [InlineData("remove", "wom-absent", 1, 1, true, "not requested", "request failed (HTTP 503); roster confirms absence")]
    [InlineData("reinstate", "disabled", 0, 1, true, "not requested", "skipped (not configured); roster confirms membership")]
    [InlineData("reinstate", "wom-absent", 1, 1, false, "not requested", "request failed (HTTP 503); roster confirms absence")]
    public async Task Missing_Discord_outcomes_report_each_request_and_only_observed_membership(
        string action, string scenario, int requests, int reads, bool applied, string templeText, string womText)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Missing", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var prefix = action == "reinstate" ? "WOM" : "TEMPLE";
        var required = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = prefix + "_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.Add(required);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?>
        {
            [player.Username] = scenario == "wom-absent" ? null : "member"
        });
        var freshReads = 0;
        wom.DuringRoleRead = _ =>
        {
            freshReads++;
            if (scenario == "wom-unavailable") throw new HttpRequestException("private-response");
            return Task.CompletedTask;
        };
        var http = new RecordingHttpClientFactory([player.Username])
        {
            RosterJson = scenario switch { "temple-absent" => "[]", "temple-invalid" => "private-response", _ => null },
            StatusFor = request => request.Method != HttpMethod.Get &&
                (request.RequestUri!.Host == "api.wiseoldman.net" ? scenario.StartsWith("wom-") : scenario == "temple-failed")
                    ? HttpStatusCode.ServiceUnavailable
                    : HttpStatusCode.OK
        };
        await using var provider = BuildProvider(db, wom);
        var replies = new List<string>();
        var updates = new List<string>();
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { replies.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, embed) =>
            {
                updates.Add(Assert.IsType<Discord.Embed>(embed).Footer?.Text ?? "");
                return Task.CompletedTask;
            }
        }, disableWomWrites: scenario == "disabled");

        var parts = new[] { prefix == "WOM" ? "wommissing" : "missing", action, player.Id.ToString(), await VersionAsync(db, player.Id) };
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), parts);

        Assert.Equal(requests, http.RequestCount);
        Assert.Equal(reads, freshReads);
        Assert.Empty(applied ? replies : updates);
        var text = Assert.Single(applied ? updates : replies);
        Assert.Contains("Temple: " + templeText, text);
        Assert.Contains("Wise Old Man: " + womText, text);
        Assert.DoesNotContain("private-response", text);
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
        Assert.Equal(action == "add" ? "Present" : "NotChecked", providers.GetProperty("Temple").GetProperty("Membership").GetString());
        Assert.Equal(scenario switch { "disabled" => "SkippedUnconfigured", "accepted" => "Accepted", _ => "Failed" },
            providers.GetProperty("Wom").GetProperty("Request").GetString());
    }
}
