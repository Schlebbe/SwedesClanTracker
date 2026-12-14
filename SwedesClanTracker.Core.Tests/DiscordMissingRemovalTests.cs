using System.Net;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("TEST-PLAYER", false)]
    [InlineData("test\u00a0player", false)]
    [InlineData("TEST-PLAYER", true)]
    public async Task Missing_WOM_alias_is_not_absence_on_either_removal_path(string alias, bool templeOrigin)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Test Player", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var required = new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = templeOrigin ? "TEMPLE_MISSING_ACTION_REQUIRED" : "WOM_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.Add(required);
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = null, [alias] = "member" });
        var http = new RecordingHttpClientFactory
        {
            StatusFor = req => req.Method == HttpMethod.Delete ? HttpStatusCode.BadRequest : HttpStatusCode.OK
        };
        var replies = new List<string>();
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { replies.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => Task.CompletedTask
        });
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(),
            [templeOrigin ? "missing" : "wommissing", "remove", player.Id.ToString(), await VersionAsync(db, player.Id)]);
        Assert.Equal(templeOrigin ? new[] { HttpMethod.Get, HttpMethod.Delete } : [], http.Methods);
        Assert.Contains("roster confirms membership", Assert.Single(replies));
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal("OPEN", required.Status);
    }

    [Theory]
    [InlineData(false, "sighting")]
    [InlineData(false, "returned")]
    [InlineData(false, "invalid")]
    [InlineData(false, "partial")]
    [InlineData(false, "replaced")]
    [InlineData(false, "ambiguous")]
    [InlineData(true, "returned")]
    [InlineData(true, "invalid")]
    [InlineData(true, "conflict")]
    [InlineData(true, "unavailable")]
    [InlineData(true, "replaced")]
    [InlineData(true, "ambiguous")]
    public async Task Discord_remove_requires_fresh_origin_absence_for_the_same_identity_and_episode(
        bool womOrigin, string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var player = new Player { Username = "Test Player", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var required = new LifecycleEvent
        {
            PlayerId = player.Id,
            EventType = womOrigin ? "WOM_MISSING_ACTION_REQUIRED" : "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        db.AddRange(required, new PromotionCandidate { PlayerId = player.Id });
        await db.SaveChangesAsync();
        var parts = new[] { womOrigin ? "wommissing" : "missing", "remove", player.Id.ToString(), await VersionAsync(db, player.Id) };

        async Task DuringOriginRead()
        {
            await using var other = new TrackerDbContext(options);
            if (scenario == "replaced")
            {
                (await other.LifecycleEvents.SingleAsync()).Status = "DONE";
                other.Add(new LifecycleEvent { PlayerId = player.Id, EventType = required.EventType, MetadataJson = required.MetadataJson });
            }
            if (scenario == "sighting") (await other.Players.SingleAsync()).LastSeen = DateTimeOffset.UtcNow;
            if (scenario == "ambiguous") other.Add(new Player { Username = "TEST-PLAYER", Status = PlayerStatus.ACTIVE });
            await other.SaveChangesAsync();
        }

        // A passive WOM read or a cached Temple result would both report absence.
        var freshReads = 0;
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = null })
        {
            FreshRolesRead = async () =>
            {
                freshReads++;
                await DuringOriginRead();
                return scenario switch
                {
                    "returned" => new Dictionary<string, string> { [player.Username] = "member" },
                    "invalid" => new Dictionary<string, string> { [player.Username] = " " },
                    "conflict" => new Dictionary<string, string> { ["Test-Player"] = "member", ["TEST_PLAYER"] = "Imp" },
                    "unavailable" => throw new HttpRequestException("private-response"),
                    _ => new Dictionary<string, string>()
                };
            }
        };
        var http = new RecordingHttpClientFactory();
        var responses = new List<string>();
        var updates = 0;
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => { updates++; return Task.CompletedTask; }
        });
        if (!womOrigin)
        {
            await InvokePrivateAsync(worker, "IsPlayerInTempleGroupAsync", player.Username, 449, CancellationToken.None, false);
            http.RosterJson = scenario switch
            {
                "returned" => """[" TEST_PLAYER "]""", "invalid" => "null", _ => "[]"
            };
            http.StatusFor = _ => scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            http.DuringRequest = DuringOriginRead;
        }

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), parts);

        Assert.Equal(womOrigin ? 1 : 0, freshReads);
        Assert.Equal(womOrigin ? 0 : 2, http.RequestCount);
        Assert.All(http.Methods, method => Assert.Equal(HttpMethod.Get, method));
        Assert.Equal(0, wom.Writes);
        Assert.Equal(0, updates);
        var conflict = Assert.Single(responses);
        Assert.DoesNotContain("private-response", conflict);
        if (scenario is "replaced" or "ambiguous" or "sighting") Assert.StartsWith(ReviewCases.ChangedDuringRequest, conflict);
        else Assert.Contains(scenario == "returned" ? "roster confirms membership" : "membership could not be verified", conflict);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await db.Players.SingleAsync(p => p.Id == player.Id)).Status);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
        var open = await db.LifecycleEvents.SingleAsync(e => e.Status == "OPEN");
        Assert.Equal(scenario == "replaced", open.Id != required.Id);
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType.EndsWith("_APPLIED")));
    }
}
