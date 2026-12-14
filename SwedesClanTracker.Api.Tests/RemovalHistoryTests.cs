using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class RemovalHistoryTests
{
    [Theory]
    [InlineData("TEMPLE_MISSING_ACTION_REQUIRED", "temple-missing", "remove-wom-delete", "WOM")]
    [InlineData("WOM_MISSING_ACTION_REQUIRED", "wom-missing", "remove-temple-delete", "Temple")]
    public async Task Removal_descriptors_keep_their_ids_and_warn_about_membership_not_erasure(
        string eventType, string family, string actionId, string provider)
    {
        await using var db = CreateDatabase();
        await SeedMissingAsync(db, eventType);
        var service = new ReadOnlyConsoleQueryService(db, new ConfigurationBuilder().Build());

        var queue = await service.GetReviewQueueAsync(family, null, null, 1, 50, default);
        var action = Assert.Single(Assert.Single(queue.Items).Actions, x => x.ActionId == actionId);

        Assert.Equal($"Remove from {provider} and mark removed in tracker (history kept)", action.Label);
        Assert.Equal("danger", action.Direction);
        Assert.True(action.RequiresExactRsn);
        Assert.True(action.RequiresPreflight);
        Assert.False(action.Interactive);
    }

    [Fact]
    public async Task Legacy_review_warns_about_external_membership_and_retained_records()
    {
        await using var db = CreateDatabase();
        var id = await SeedMissingAsync(db);
        var controller = new AppController(db, new ConfigurationBuilder().Build());

        var result = Assert.IsType<OkObjectResult>(await controller.GetAdminQueueCase($"review:{id}:missing", default));
        var detail = Assert.IsType<AdminQueueCaseDetailDto>(result.Value);

        Assert.Contains("Mark removed in tracker", detail.Alternatives);
        Assert.Equal("Removal can also change group membership. The tracker keeps snapshots and lifecycle history.", detail.Dangerous);
    }

    [Fact]
    public async Task Removal_retains_history_and_an_explicit_status_change_can_reactivate_the_same_player()
    {
        await using var db = CreateDatabase();
        var id = await SeedMissingAsync(db);
        var snapshot = new PlayerSnapshot { PlayerId = id, TotalLevel = 1842, Timestamp = DateTimeOffset.UtcNow.AddDays(-1) };
        var original = new LifecycleEvent { PlayerId = id, EventType = "NEW_PLAYER", Status = "DONE", MetadataJson = """{"Username":"Missing"}""" };
        db.AddRange(snapshot, original, new PromotionCandidate { PlayerId = id });
        await db.SaveChangesAsync();

        // A fresh empty Temple roster confirms the origin, but WOM writes are not configured.
        var http = new ReviewControllerTests.FakeHttp();
        var controller = new ReviewController(db, new ConfigurationBuilder().Build(), http, null!)
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext() }
        };
        var version = (await ReviewCases.ReadAsync(db, default)).Get(id)!.Version;
        Assert.IsType<OkObjectResult>(await controller.RemoveFromDb(id, default, version));
        Assert.Equal("?id=449", http.TempleReadQuery);
        Assert.Empty(http.WomMethods);
        await AssertHistoryAsync(PlayerStatus.REMOVED_CONFIRMED);

        var removedVersion = (await ReviewCases.ReadAsync(db, default)).Get(id)!.Version;
        Assert.NotEqual(version, removedVersion);
        Assert.IsType<ConflictObjectResult>(await controller.SetStatus(id, new(PlayerStatus.ACTIVE), default, version));
        Assert.IsType<OkResult>(await controller.SetStatus(id, new(PlayerStatus.ACTIVE), default, removedVersion));
        await AssertHistoryAsync(PlayerStatus.ACTIVE);

        async Task AssertHistoryAsync(PlayerStatus expected)
        {
            db.ChangeTracker.Clear();
            var player = await db.Players.SingleAsync();
            Assert.Equal(id, player.Id);
            Assert.Equal(expected, player.Status);
            var retained = await db.PlayerSnapshots.SingleAsync();
            Assert.Equal((snapshot.Id, id, 1842), (retained.Id, retained.PlayerId, retained.TotalLevel));
            var evidence = await db.LifecycleEvents.SingleAsync(x => x.Id == original.Id && x.PlayerId == id);
            Assert.Equal(("NEW_PLAYER", "DONE", original.MetadataJson), (evidence.EventType, evidence.Status, evidence.MetadataJson));
            Assert.Equal(PromotionStatus.DISMISSED, (await db.PromotionCandidates.SingleAsync()).Status);
        }
    }

    private static TrackerDbContext CreateDatabase() =>
        new(new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<int> SeedMissingAsync(TrackerDbContext db, string eventType = "TEMPLE_MISSING_ACTION_REQUIRED")
    {
        var player = new Player { Username = "Missing", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = player.Id, EventType = eventType, CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        });
        await db.SaveChangesAsync();
        return player.Id;
    }
}
