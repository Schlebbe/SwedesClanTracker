using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData(" mEmBeR ")]
    [InlineData("Imp")]
    [InlineData("Short_Green_Guy")]
    public async Task Manual_pets_can_raise_eligibility_but_not_propose_a_protected_promotion(string current)
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Example", Status = PlayerStatus.ACTIVE, ManualPetOverride = 10 };
        player.Snapshots.Add(new PlayerSnapshot { Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) });
        db.PromotionCandidates.Add(new PromotionCandidate { Player = player, OldRank = "Brassican", NewRank = "Captain" });
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = current });
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks());

        await InvokePrivateAsync(worker, "ReevaluatePlayerForManualPetsAsync", db, wom, player);
        await db.SaveChangesAsync();
        Assert.Equal("Captain", player.EligibleRank);
        Assert.Equal("Brassican", player.CurrentRank);
        Assert.False(await db.PromotionCandidates.AnyAsync(x => x.Status == PromotionStatus.PENDING));
        Assert.Equal(0, wom.Writes);
    }

    [Theory]
    [InlineData("valid", " bRaSsiCan ", true)]
    [InlineData("fresh", "Member")]
    [InlineData("fresh", "iMp")]
    [InlineData("fresh", "Short_Green_Guy")]
    [InlineData("fresh", "retired")]
    [InlineData("fresh", null)]
    [InlineData("fresh", "General")]
    [InlineData("offline")]
    [InlineData("legacy")]
    [InlineData("legacy-short")]
    [InlineData("wrong-version")]
    [InlineData("requeued")]
    [InlineData("different-message")]
    [InlineData("inactive")]
    [InlineData("changed-rank")]
    [InlineData("renamed")]
    [InlineData("duplicate")]
    [InlineData("dash-duplicate")]
    [InlineData("open-attempt")]
    [InlineData("merge-during-read")]
    [InlineData("rank-during-read")]
    [InlineData("requeue-during-read")]
    [InlineData("duplicate-during-read")]
    public async Task Set_WOM_requires_the_exact_post_current_player_and_a_fresh_matching_clan_role(
        string change, string? role = "Brassican", bool allowed = false)
    {
        await using var db = CreateDbContext();
        await CheckOutboundMismatchAsync(db, change, role, allowed);
    }

    [PostgresFact]
    public async Task Postgres_WOM_mismatch_card_blocks_Member_and_permits_a_current_regular_rank()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        await CheckOutboundMismatchAsync(db, "fresh", "Member", false);
        await CheckOutboundMismatchAsync(db, "valid", "Brassican", true, reuse: true);
    }

    private static async Task CheckOutboundMismatchAsync(
        TrackerDbContext db, string change, string? role, bool allowed, bool reuse = false)
    {
        var (player, required) = reuse
            ? (await db.Players.SingleAsync(), await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_REQUIRED"))
            : await SeedMismatchAsync(db, "Captain", "Brassican");
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321UL, 900UL);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        var wom = new FakeWiseOldManClient(new Dictionary<string, string?> { [player.Username] = role });
        var edits = 0;
        await using var provider = BuildProvider(db, wom);
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => { edits++; return Task.CompletedTask; }
        });
        SetWorkerDiscordState(worker, 321UL);
        await InvokePrivateAsync(worker, "PostWomRankMismatchMessages", CancellationToken.None);
        var button = Assert.Single(ReadMessageButtons(state.Message!), x => x.CustomId.StartsWith("womrank:sync_db_to_wom:"));
        Assert.InRange(button.CustomId.Length, 1, 100);
        var parts = button.CustomId.Split(':');
        var post = await db.LifecycleEvents.SingleAsync(x => x.EventType == "WOM_RANK_MISMATCH_DISCORD_POSTED");
        if (change == "legacy") parts = parts[..4];
        if (change == "legacy-short") parts = parts[..3];
        if (change == "wrong-version") parts[^1] = "stale";
        if (change == "requeued") post.MetadataJson = post.MetadataJson.Replace("{", """{"RequeuedAt":"earlier",""");
        if (change == "inactive") player.Status = PlayerStatus.MISSING_PENDING_REVIEW;
        if (change == "changed-rank") player.CurrentRank = "General";
        if (change == "renamed") player.Username = "Someone Else";
        if (change == "duplicate") db.Add(new Player { Username = "test_player" });
        if (change == "dash-duplicate") db.Add(new Player { Username = "test-player" });
        if (change == "open-attempt")
            db.Add(new LifecycleEvent
            {
                PlayerId = player.Id, EventType = "PROMOTION_WOM_WRITE_ATTEMPT",
                MetadataJson = JsonUtil.Serialize(new
                {
                    CandidateId = 987, PlayerId = player.Id, Player = player.Username,
                    OldRank = "Brassican", RequestedRole = "General", Outcome = "Unknown"
                })
            });
        await db.SaveChangesAsync();
        var standing = player.CurrentRank;
        db.ChangeTracker.Clear();
        wom.DuringRoleRead = async _ =>
        {
            if (change == "offline") throw new HttpRequestException();
            if (change == "merge-during-read") db.Add(new LifecycleEvent { PlayerId = player.Id, EventType = "MERGE_SUGGESTED" });
            if (change == "duplicate-during-read") db.Add(new Player { Username = "test_player" });
            if (change == "rank-during-read") (await db.Players.SingleAsync()).CurrentRank = "General";
            if (change == "requeue-during-read")
            {
                var current = await db.LifecycleEvents.SingleAsync(x => x.Id == post.Id);
                current.MetadataJson = current.MetadataJson.Replace("{", """{"RequeuedAt":"earlier",""");
            }
            await db.SaveChangesAsync();
        };

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(change == "different-message" ? 901UL : 900UL), parts);

        Assert.Equal(0, http.RequestCount); // No raw HTTP escape hatch.
        Assert.Equal(allowed ? 1 : 0, wom.Writes);
        Assert.Equal(allowed ? 1 : 0, edits);
        Assert.Equal(allowed ? 0 : 1, responses.Count);
        db.ChangeTracker.Clear();
        Assert.Equal(change == "rank-during-read" ? "General" : standing, (await db.Players.SingleAsync(x => x.Id == player.Id)).CurrentRank);
        Assert.Equal(allowed ? "DONE" : "OPEN", (await db.LifecycleEvents.SingleAsync(x => x.Id == required.Id)).Status);
        Assert.Equal(allowed ? 1 : 0, await db.LifecycleEvents.CountAsync(x => x.EventType == "WOM_RANK_MISMATCH_ACTION_APPLIED"));
        var description = (state.ModifiedEmbed ?? state.SentEmbed)!.Description;
        Assert.Contains("Set WOM to Captain", description);
        Assert.Contains("Set tracker to Brassican", description);
    }
}
