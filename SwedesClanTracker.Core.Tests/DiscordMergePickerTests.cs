using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Fact]
    public async Task Merge_picker_button_cannot_offer_a_recovered_suggestion_as_the_only_option()
    {
        await using var db = CreateDbContext();
        var (owner, suggested, alternate) = await SeedMergePickerAsync(db);
        suggested.Status = alternate.Status = PlayerStatus.ACTIVE;
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        await using var provider = BuildProvider(db, wom);
        var responses = new List<string>();
        var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new()
        {
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; }
        });
        await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(),
            ["merge", "choose", owner.Id.ToString(), await VersionAsync(db, owner.Id)]);
        Assert.Equal("No alternate candidates available.", Assert.Single(responses));
        Assert.Equal(0, wom.Invalidations);
        Assert.Equal(0, wom.Writes);
    }

    [Theory]
    [InlineData(PlayerStatus.ACTIVE)]
    [InlineData(PlayerStatus.NEW_PENDING_REVIEW)]
    [InlineData(PlayerStatus.MISSING_PENDING_REVIEW)]
    [InlineData(PlayerStatus.REMOVED_CONFIRMED)]
    public async Task Merge_picker_and_submission_require_a_missing_or_removed_previous_identity(PlayerStatus status)
    {
        await using var db = CreateDbContext();
        var (owner, suggested, alternate) = await SeedMergePickerAsync(db);
        // The officer has reopened the card after the suggested player recovered.
        // Both versions are current, so comparing versions alone is insufficient.
        suggested.Status = status;
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        await using var provider = BuildProvider(db, wom);
        var http = new RecordingHttpClientFactory();
        var worker = CreateWorker(provider, http, new() { });
        var version = await VersionAsync(db, owner.Id);
        var previousVersion = await VersionAsync(db, suggested.Id);
        var options = await (Task<List<ReviewCase>?>)RankWorkerMethod("GetMergeCandidateOptionsAsync")
            .Invoke(worker, [owner.Id, version])!;
        Assert.NotNull(options);
        Assert.Contains(options, x => x.Player.Id == alternate.Id);
        var allowed = status is PlayerStatus.MISSING_PENDING_REVIEW or PlayerStatus.REMOVED_CONFIRMED;
        Assert.Equal(allowed, options.Any(x => x.Player.Id == suggested.Id));
        var result = await new MergeReviewService(db, wom).ReassignAsync(
            owner.Id, suggested.Username, "tester", "discord", default, version, previousVersion);
        Assert.Equal(allowed, result.Success);
        Assert.Equal(!allowed, result.Stale);
        Assert.Equal(allowed ? 1 : 0, wom.Writes);
        Assert.Equal(0, http.RequestCount);
        db.ChangeTracker.Clear();
        if (allowed)
        {
            Assert.Equal(owner.Username, (await db.Players.SingleAsync(x => x.Id == suggested.Id)).Username);
            Assert.False(await db.Players.AnyAsync(x => x.Id == owner.Id));
        }
        else
        {
            Assert.Equal(0, wom.Invalidations);
            Assert.Equal(version, await VersionAsync(db, owner.Id));
            Assert.Equal(previousVersion, await VersionAsync(db, suggested.Id));
            Assert.Equal(3, await db.Players.CountAsync());
            Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "MERGE_ACTION_APPLIED"));
        }
    }

    [Theory]
    [InlineData("already-active")]
    [InlineData("reused-name")]
    [InlineData("recovered-during-read")]
    [InlineData("ambiguous-during-read")]
    public async Task Merge_picker_rechecks_exact_alternate_identity_before_WOM_removal(string change)
    {
        await using var db = CreateDbContext();
        var (owner, _, alternate) = await SeedMergePickerAsync(db);
        if (change == "already-active") alternate.Status = PlayerStatus.ACTIVE;
        await db.SaveChangesAsync();
        var version = await VersionAsync(db, owner.Id);
        var previousVersion = await VersionAsync(db, alternate.Id);
        var name = alternate.Username;
        if (change == "reused-name")
        {
            db.Remove(alternate);
            db.Add(new Player { Username = name, Status = PlayerStatus.MISSING_PENDING_REVIEW });
            await db.SaveChangesAsync();
        }
        var wom = new FakeWiseOldManClient
        {
            DuringRoleRead = async _ =>
            {
                if (change == "recovered-during-read") alternate.Status = PlayerStatus.ACTIVE;
                if (change == "ambiguous-during-read")
                    db.Add(new Player { Username = "Other_Old", Status = PlayerStatus.ACTIVE });
                await db.SaveChangesAsync();
            }
        };
        var result = await new MergeReviewService(db, wom).ReassignAsync(
            owner.Id, name, "tester", "web", default, version, previousVersion);
        Assert.True(result.Stale);
        Assert.False(result.Success);
        Assert.Equal(0, wom.Writes);
        Assert.Equal(change.EndsWith("-during-read", StringComparison.Ordinal) ? 1 : 0, wom.Invalidations);
        db.ChangeTracker.Clear();
        Assert.Equal(version, await VersionAsync(db, owner.Id));
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "MERGE_ACTION_APPLIED"));
    }

    [Theory]
    [InlineData("web-manual")]
    [InlineData("discord")]
    public async Task Typed_merge_override_can_still_choose_an_active_previous_identity(string source)
    {
        await using var db = CreateDbContext();
        var (owner, _, alternate) = await SeedMergePickerAsync(db);
        alternate.Status = PlayerStatus.ACTIVE;
        await db.SaveChangesAsync();
        var wom = new FakeWiseOldManClient();
        var service = new MergeReviewService(db, wom);
        var version = await VersionAsync(db, owner.Id);
        var result = source == "discord"
            ? await service.ReassignAsync(owner.Id, alternate.Username, "tester", source, default, version)
            : await service.ManualReassignAsync(owner.Id, alternate.Username, "tester", source, default, version);
        Assert.True(result.Success, result.Message);
        Assert.Equal(1, wom.Writes);
        db.ChangeTracker.Clear();
        Assert.Equal(owner.Username, (await db.Players.SingleAsync(x => x.Id == alternate.Id)).Username);
    }

    private static async Task<(Player Owner, Player Suggested, Player Alternate)> SeedMergePickerAsync(TrackerDbContext db)
    {
        var owner = new Player { Username = "Lindal", Status = PlayerStatus.MERGE_SUGGESTED };
        var suggested = new Player { Username = "Previous", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var alternate = new Player { Username = "Other Old", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.AddRange(owner, suggested, alternate);
        await db.SaveChangesAsync();
        db.AddRange(CreateMergeEvent(owner.Id, "MERGE_SUGGESTED", suggested.Username, suggested.Id),
            CreateMergeEvent(owner.Id, "MERGE_ACTION_REQUIRED", suggested.Username, suggested.Id));
        await db.SaveChangesAsync();
        return (owner, suggested, alternate);
    }
}
