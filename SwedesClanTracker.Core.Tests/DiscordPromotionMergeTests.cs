using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData("dismiss", true)]
    [InlineData("dismiss", false)]
    [InlineData("approve", true)]
    [InlineData("approve", false)]
    [InlineData("dismiss", true, "MERGE_SUGGESTED")]
    [InlineData("dismiss", false, "MERGE_SUGGESTED")]
    [InlineData("approve", true, "MERGE_SUGGESTED")]
    [InlineData("approve", false, "MERGE_SUGGESTED")]
    public async Task Related_open_merge_pauses_both_Discord_promotion_buttons(
        string action, bool owner, string type = "MERGE_ACTION_REQUIRED")
    {
        await using var db = CreateDbContext();
        var player = new Player { Username = "Synthetic", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Member"
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        db.Add(new LifecycleEvent
        {
            PlayerId = owner ? player.Id : 90,
            EventType = type,
            MetadataJson = owner ? "{}" : JsonUtil.Serialize(new { SuggestedPreviousPlayerId = player.Id })
        });
        await db.SaveChangesAsync();

        var wom = new FakeWiseOldManClient { DuringRoleRead = _ => throw new InvalidOperationException("Unexpected role read") };
        await using var provider = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IPromotionApprovalService>(new PromotionApprovalService(db, wom))
            .BuildServiceProvider();
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; }
        });

        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), ["promo", action, candidate.Id.ToString()]);

        Assert.Contains("rename review", Assert.Single(responses), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, http.RequestCount);
        db.ChangeTracker.Clear();
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal(type, (await db.LifecycleEvents.SingleAsync()).EventType);
    }
}
