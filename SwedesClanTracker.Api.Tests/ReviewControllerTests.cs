using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class ReviewControllerTests
{
    [Fact]
    public async Task Queue_does_not_expose_completed_merge_metadata_for_non_merge_player()
    {
        await using var db = CreateDbContext();
        var player = new Player
        {
            Username = "Ticsmongo",
            Status = PlayerStatus.MISSING_PENDING_REVIEW,
            LastSeen = DateTimeOffset.UtcNow
        };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.LifecycleEvents.AddRange(
            new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "MERGE_SUGGESTED",
                MetadataJson = JsonUtil.Serialize(new { NewPlayer = "Ticsmongo", SuggestedPrevious = "Djavulskt" }),
                Status = "DONE",
                CreatedAt = DateTimeOffset.UtcNow
            },
            new LifecycleEvent
            {
                PlayerId = player.Id,
                EventType = "MISSING_IN_ROSTER",
                MetadataJson = JsonUtil.Serialize(new { player.Username }),
                Status = "OPEN",
                CreatedAt = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();

        var controller = new ReviewController(
            db,
            new ConfigurationBuilder().Build(),
            null!,
            null!);

        var response = Assert.IsType<OkObjectResult>(await controller.Queue(CancellationToken.None));
        var row = Assert.Single(Assert.IsAssignableFrom<IEnumerable<ReviewQueueRowDto>>(response.Value));

        Assert.Null(row.MergeMetadataJson);
    }

    [Fact]
    public async Task ManualMerge_delegates_explicit_previous_username_to_manual_service()
    {
        await using var db = CreateDbContext();
        var service = new RecordingMergeReviewService();
        var controller = new ReviewController(
            db,
            new ConfigurationBuilder().Build(),
            null!,
            service);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity())
            }
        };

        var response = await controller.ManualMerge(
            636,
            new MergeReassignRequest("Ticsmongo"),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(response);
        Assert.Equal(636, service.NewPlayerId);
        Assert.Equal("Ticsmongo", service.PreviousUsername);
        Assert.Equal("web-manual", service.Source);
    }

    private static TrackerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TrackerDbContext(options);
    }

    private sealed class RecordingMergeReviewService : IMergeReviewService
    {
        public int NewPlayerId { get; private set; }
        public string? PreviousUsername { get; private set; }
        public string? Source { get; private set; }

        public Task<MergeActionResult> ConfirmSuggestedAsync(int newPlayerId, string handledBy, string source, CancellationToken ct) =>
            Task.FromResult(new MergeActionResult(true, "ok"));

        public Task<MergeActionResult> ReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct) =>
            Task.FromResult(new MergeActionResult(true, "ok"));

        public Task<MergeActionResult> ManualReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct)
        {
            NewPlayerId = newPlayerId;
            PreviousUsername = previousUsername;
            Source = source;
            return Task.FromResult(new MergeActionResult(true, "ok"));
        }

        public Task<MergeActionResult> AbortAsync(int newPlayerId, string handledBy, string source, CancellationToken ct) =>
            Task.FromResult(new MergeActionResult(true, "ok"));
    }
}
