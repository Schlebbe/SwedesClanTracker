using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public class DiscordCleanupActivityTests
{
    [Fact]
    public async Task Historical_channel_slash_copies_are_private_but_review_context_is_preserved()
    {
        const string sentinel = "synthetic-private-content";
        await using var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        LifecycleEvent ChannelRow(string reason, string summary) => new()
        {
            PlayerId = 1, EventType = "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", Status = "DONE",
            MetadataJson = JsonUtil.Serialize(new { Extra = new { Reason = reason, MessageDescription = summary } })
        };
        db.LifecycleEvents.AddRange(ChannelRow("slash-lookup-followup", sentinel),
            ChannelRow("wom-rank-mismatch-resolved", "WOM rank mismatch alert"));
        await db.SaveChangesAsync();

        var response = Assert.IsType<OkObjectResult>(await new ActivityController(db).Get(10, true, default));
        var rows = Assert.IsAssignableFrom<IEnumerable<ActivityEventDto>>(response.Value).ToArray();

        Assert.Equal(2, rows.Length);
        Assert.False(JsonSerializer.Serialize(rows).Contains(sentinel, StringComparison.Ordinal));
        Assert.Contains(rows, x => x.Description.Contains("WOM rank mismatch alert", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED")]
    [InlineData("DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED")]
    public async Task Interaction_cleanup_is_opt_in_and_only_projects_known_outcomes_and_http_status(string type)
    {
        const string sentinel = "synthetic-private-content";
        await using var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var now = DateTimeOffset.UtcNow;
        db.Players.Add(new Player { Id = 1, Username = "Fixture" });
        db.LifecycleEvents.AddRange(
            new LifecycleEvent { PlayerId = 1, EventType = "NEW_PLAYER", CreatedAt = now.AddMinutes(-1) },
            new LifecycleEvent
            {
                PlayerId = 1, EventType = type, CreatedAt = now, Status = "OPEN",
                MetadataJson = JsonUtil.Serialize(new
                {
                    InteractionToken = sentinel,
                    Extra = new { MessageDescription = sentinel, Details = new { Value = sentinel } },
                    DeletionOutcome = sentinel, HttpStatus = sentinel
                })
            },
            new LifecycleEvent
            {
                PlayerId = 1, EventType = type, CreatedAt = now, Status = "FAILED",
                MetadataJson = JsonUtil.Serialize(new
                {
                    DeletionOutcome = "REJECTED", HttpStatus = 403, InteractionToken = sentinel, MessageDescription = sentinel
                })
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var controller = new ActivityController(db);
        async Task<ActivityEventDto[]> ReadAsync(bool? includeCleanup, int take)
        {
            var response = Assert.IsType<OkObjectResult>(await controller.Get(take, includeCleanup, default));
            return Assert.IsAssignableFrom<IEnumerable<ActivityEventDto>>(response.Value).ToArray();
        }

        Assert.Equal("NEW_PLAYER", Assert.Single(await ReadAsync(null, 1)).EventType);
        Assert.Equal("NEW_PLAYER", Assert.Single(await ReadAsync(false, 10)).EventType);

        var results = await ReadAsync(true, 10);
        Assert.Equal(3, results.Length);
        Assert.False(JsonSerializer.Serialize(results).Contains(sentinel, StringComparison.Ordinal));
        var rejected = Assert.Single(results, x => x.EventType == type && x.Status == "FAILED");
        Assert.Contains(rejected.Details, x => x.Value == "REJECTED");
        Assert.Contains(rejected.Details, x => x.Value == "403");
        Assert.False(db.ChangeTracker.HasChanges());
    }
}
