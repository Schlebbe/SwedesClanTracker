using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class WomOnlySubjectTests
{
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private readonly IConfiguration config = new ConfigurationBuilder().Build();

    private LifecycleEvent Row(int id, string type, string json, string status = "DONE") => new()
    {
        Id = id, PlayerId = 32, EventType = type, MetadataJson = json, Status = status, CreatedAt = now.AddMinutes(id - 10)
    };

    private TrackerDbContext Database(params LifecycleEvent[] events)
    {
        var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Players.Add(new Player { Id = 32, Username = "Carrier", Status = PlayerStatus.MISSING_PENDING_REVIEW, LastSeen = now });
        db.LifecycleEvents.AddRange(events);
        db.SaveChanges();
        return db;
    }

    [Fact]
    public async Task History_search_and_overview_distinguish_two_subjects_on_one_carrier()
    {
        await using var db = Database(
            Row(1, "NEW_PLAYER", "{}"),
            Row(2, "WOM_ONLY_ACTION_REQUIRED", """{"Username":"Iron Stone"}""", "OPEN"),
            Row(3, "WOM_ONLY_ACTION_APPLIED", """{"Username":"Other","Action":"ignore"}"""),
            Row(4, "WOM_ONLY_ACTION_REQUIRED", """{"Username":"Other"}""", "OPEN"));
        var service = new ReadOnlyConsoleQueryService(db, config);
        var all = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal(["Other", "Other", "Iron Stone", "Carrier"], all.Items.Select(x => x.PlayerName));
        Assert.All(all.Items.Take(3), item =>
        {
            Assert.Null(item.PlayerId);
            Assert.Contains(item.PlayerName!, item.Evidence.Single(x => x.Label == "Observation").Value);
        });
        var own = await service.GetActivityAsync(null, null, "32", null, null, null, null, 20, default);
        Assert.Equal("1", Assert.Single(own.Items).EventId);
        var byName = await service.GetActivityAsync(null, null, "Other", null, null, null, null, 20, default);
        Assert.Equal(["4", "3"], byName.Items.Select(x => x.EventId));
        var overview = await service.GetOverviewAsync(default);
        Assert.Equal(all.Items.Select(x => x.PlayerName), overview.RecentChanges.Select(x => x.PlayerName));
        Assert.All(overview.RecentChanges.Take(3), x => Assert.Null(x.PlayerId));
        Assert.Equal("32", overview.RecentChanges.Last().PlayerId);
        Assert.Equal(4, await db.LifecycleEvents.CountAsync());
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Malformed_subjects_never_fall_back_to_the_carrier_or_collapse_into_one_review()
    {
        await using var db = Database(
            Row(1, "WOM_ONLY_ACTION_REQUIRED", "{", "OPEN"),
            Row(2, "WOM_ONLY_ACTION_REQUIRED", """{"Username":false}""", "OPEN"),
            Row(3, "WOM_ONLY_ACTION_REQUIRED", """{"Username":"Old Name"}""", "OPEN"),
            Row(4, "WOM_ONLY_ACTION_REQUIRED", """{"Username":"old_name"}""", "OPEN"));
        var service = new ReadOnlyConsoleQueryService(db, config);
        var reviews = await service.GetReviewQueueAsync("wom-only", null, null, 1, 50, default);
        Assert.Equal(3, reviews.TotalCount);
        Assert.Equal(2, reviews.Items.Count(x => x.Subject == "Unknown subject"));
        Assert.All(reviews.Items, item => Assert.Null(item.PlayerId));
        var all = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal(["wom-only:4", null, "wom-only:2", "wom-only:1"], all.Items.Select(x => x.CaseId));
        Assert.All(all.Items.TakeLast(2), item => Assert.Null(item.PlayerName));
        var carrier = await service.GetProfileAsync(32, null, default);
        Assert.Empty(carrier!.LifecycleEvents);
        Assert.Empty(carrier.OpenCases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_unique_current_name_can_link_a_review_and_it_does_not_rewrite_history(bool ambiguous)
    {
        await using var db = Database(Row(1, "WOM_ONLY_ACTION_REQUIRED", """{"Username":"Iron Stone"}""", "OPEN"));
        db.Players.Add(new Player { Id = 41, Username = "iron_stone", Status = PlayerStatus.ACTIVE, LastSeen = now });
        if (ambiguous)
            db.Players.Add(new Player { Id = 42, Username = "IRON STONE", Status = PlayerStatus.ACTIVE, LastSeen = now });
        await db.SaveChangesAsync();

        var service = new ReadOnlyConsoleQueryService(db, config);
        var review = await service.GetReviewDetailAsync("wom-only:1", default);
        Assert.Equal(ambiguous ? (int?)null : 41, review!.Case.PlayerId);
        var activity = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Null(Assert.Single(activity.Items).PlayerId);
        Assert.Empty((await service.GetProfileAsync(41, null, default))!.LifecycleEvents);
    }

    [Fact]
    public async Task Legacy_activity_preserves_its_integer_owner_but_identifies_subjects_separately()
    {
        await using var db = Database(
            Row(1, "NEW_PLAYER", "{}"),
            Row(2, "WOM_ONLY_ACTION_REQUIRED", "{"),
            Row(3, "WOM_ONLY_IGNORED", """{"Username":"Stone"}"""));
        var result = await new ActivityController(db).Get(null, null, default);
        var rows = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, JsonSerializerOptions.Web);
        Assert.Equal(32, rows[0].GetProperty("playerId").GetInt32());
        Assert.Equal("Stone", rows[0].GetProperty("player").GetString());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("subjectPlayerId").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("player").ValueKind);
        Assert.DoesNotContain("Carrier", rows[1].GetProperty("description").GetString());
        Assert.Equal(32, rows[2].GetProperty("subjectPlayerId").GetInt32());

        var status = await new StatusController(db).Get(default);
        var live = Assert.IsType<LiveStatusResponse>(Assert.IsType<OkObjectResult>(status).Value);
        Assert.Equal("Stone", live.Components.Single(x => x.Component == "Recent Event").CurrentPlayer);
        var app = new AppController(db, config);
        var home = Assert.IsType<HomeResponseDto>(Assert.IsType<OkObjectResult>(await app.GetHome(default)).Value);
        Assert.Contains("Stone", home.MeaningfulChanges.Single(x => x.Id == 3).Title);
        var log = Assert.IsType<ClanLogResponseDto>(Assert.IsType<OkObjectResult>(await app.GetClanLog(default)).Value);
        Assert.Contains(log.Routine, detail => detail.Contains("Stone"));
        Assert.DoesNotContain(log.Routine, detail => detail.Contains("Carrier"));
    }

    [Fact]
    public async Task Role_history_uses_the_command_target_and_not_the_fallback_owner_on_every_surface()
    {
        await using var db = Database(
            Row(1, "WOM_ROLE_UPDATE_APPLIED", """{"Player":"cArRiEr","RequestedRole":"Captain","Success":true}"""),
            Row(2, "WOM_ROLE_UPDATE_APPLIED", """{"Player":false}"""),
            Row(3, "WOM_RANK_MISMATCH_ACTION_APPLIED", """{"Player":"Other","Stale":true}"""),
            Row(4, "WOM_ROLE_UPDATE_APPLIED", """{"Player":"Visitor","RequestedRole":"Captain","Source":"discord-slash-wom-role-update"}"""));
        var service = new ReadOnlyConsoleQueryService(db, config);
        var all = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal(["Visitor", "Other", null, "cArRiEr"], all.Items.Select(x => x.PlayerName));
        Assert.Equal([null, null, null, 32], all.Items.Select(x => x.PlayerId));
        Assert.Contains("Visitor", all.Items.First().Evidence.Single(x => x.Label == "Observation").Value);
        var overview = await service.GetOverviewAsync(default);
        Assert.Equal("Visitor", overview.RecentChanges.First().PlayerName);
        Assert.Null(overview.RecentChanges.First().PlayerId);
        Assert.Equal("1", Assert.Single((await service.GetProfileAsync(32, null, default))!.LifecycleEvents).EventId);

        var app = new AppController(db, config);
        var home = Assert.IsType<HomeResponseDto>(Assert.IsType<OkObjectResult>(await app.GetHome(default)).Value);
        Assert.Contains("Visitor", home.MeaningfulChanges.First().Title);
        var log = Assert.IsType<ClanLogResponseDto>(Assert.IsType<OkObjectResult>(await app.GetClanLog(default)).Value);
        Assert.Contains(log.Routine.Concat(log.Important.Select(x => x.Detail)), detail => detail.Contains("Visitor"));
        var profile = Assert.IsType<PlayerProfileResponseDto>(Assert.IsType<OkObjectResult>(await app.GetPlayerProfile(32, default)).Value);
        Assert.Equal(1, Assert.Single(profile.RecentEvents).Id);
        var status = Assert.IsType<OkObjectResult>(await new StatusController(db).Get(default));
        var live = Assert.IsType<LiveStatusResponse>(status.Value);
        Assert.Equal("Visitor", live.Components.Single(x => x.Component == "Recent Event").CurrentPlayer);
        var legacy = await LegacyAsync(db);
        Assert.All(legacy, item => Assert.Equal(32, item.PlayerId));
        Assert.Equal(all.Items.Select(x => x.PlayerName), legacy.Select(x => x.Player));
        Assert.Equal(all.Items.Select(x => x.PlayerId), legacy.Select(x => x.SubjectPlayerId));
    }

    [Fact]
    public async Task A_denied_ambiguous_role_command_does_not_link_the_carrier_even_if_the_name_matches()
    {
        await using var db = Database(
            Row(1, "WOM_ROLE_UPDATE_APPLIED", """{"Player":"Carrier","TrackerSubjectId":0,"Success":false}"""),
            Row(2, "WOM_ROLE_UPDATE_APPLIED", """{"Player":"Carrier","TrackerSubjectId":32,"Success":true}"""));
        var service = new ReadOnlyConsoleQueryService(db, config);
        var all = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal([32, null], all.Items.Select(x => x.PlayerId));
        Assert.Equal("2", Assert.Single((await service.GetProfileAsync(32, null, default))!.LifecycleEvents).EventId);
    }

    [Fact]
    public async Task Ambiguous_guard_cleanup_and_global_bookkeeping_do_not_link_the_first_player()
    {
        await using var db = Database(
            Row(1, "NEW_PLAYER", "{}"),
            Row(2, "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", """{"Extra":{"Reason":"rename-candidate-guarded-action"}}"""),
            Row(3, "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED", "{}"),
            Row(4, "DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED", "{}"),
            Row(5, "DISCORD_SLASH_COMMAND_USED", """{"Command":"history"}"""),
            Row(6, "PET_HISCORES_DISCORD_POSTED", """{"Page":1}"""),
            Row(7, "PET_HISCORES_BANNER_POSTED", "{}"));
        var service = new ReadOnlyConsoleQueryService(db, config);
        var history = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal(7, history.Items.Count);
        Assert.All(history.Items.Take(6), item => { Assert.Null(item.PlayerName); Assert.Null(item.PlayerId); });
        Assert.Equal("1", Assert.Single((await service.GetProfileAsync(32, null, default))!.LifecycleEvents).EventId);
        var legacy = await LegacyAsync(db);
        Assert.Equal(7, legacy.Count);
        Assert.All(legacy.Take(6), item => { Assert.Null(item.Player); Assert.Null(item.SubjectPlayerId); });
        Assert.Equal(32, legacy.Last().SubjectPlayerId);
    }

    [Fact]
    public async Task Historic_promotion_posts_link_the_candidate_owner_or_nobody_when_evidence_is_missing()
    {
        await using var db = Database(
            Row(1, "PROMOTION_DISCORD_POSTED", """{"CandidateId":7}"""),
            Row(2, "PROMOTION_DISCORD_POSTED", """{"CandidateId":777}"""),
            Row(3, "PROMOTION_DISCORD_POSTED", """{"Other":{"CandidateId":7}}"""),
            Row(4, "PROMOTION_DISCORD_POSTED", "{"),
            Row(5, "PROMOTION_DISCORD_POSTED", """{"CandidateId":"8"}"""));
        db.Players.Add(new Player { Id = 41, Username = "Actual", Status = PlayerStatus.ACTIVE, LastSeen = now });
        db.PromotionCandidates.AddRange(
            new PromotionCandidate { Id = 7, PlayerId = 32, CreatedAt = now, Status = PromotionStatus.APPROVED },
            new PromotionCandidate { Id = 8, PlayerId = 41, CreatedAt = now, Status = PromotionStatus.APPROVED });
        await db.SaveChangesAsync();

        var service = new ReadOnlyConsoleQueryService(db, config);
        var all = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal(["Actual", null, null, null, "Carrier"], all.Items.Select(x => x.PlayerName));
        Assert.Equal([41, null, null, null, 32], all.Items.Select(x => x.PlayerId));
        var overview = await service.GetOverviewAsync(default);
        Assert.Equal("41", overview.RecentChanges.First().PlayerId);
        Assert.Equal("Actual", overview.RecentChanges.First().PlayerName);
        Assert.Equal("1", Assert.Single((await service.GetProfileAsync(32, null, default))!.LifecycleEvents).EventId);
        var status = Assert.IsType<OkObjectResult>(await new StatusController(db).Get(default));
        var live = Assert.IsType<LiveStatusResponse>(status.Value);
        Assert.Equal("Actual", live.Components.Single(x => x.Component == "Recent Event").CurrentPlayer);
        var app = new AppController(db, config);
        var home = Assert.IsType<HomeResponseDto>(Assert.IsType<OkObjectResult>(await app.GetHome(default)).Value);
        Assert.Contains("Actual", home.MeaningfulChanges.First().Title);
        var profile = Assert.IsType<PlayerProfileResponseDto>(Assert.IsType<OkObjectResult>(await app.GetPlayerProfile(32, default)).Value);
        Assert.Equal(1, Assert.Single(profile.RecentEvents).Id);
        var legacy = await LegacyAsync(db);
        Assert.All(legacy, item => Assert.Equal(32, item.PlayerId));
        Assert.Equal(all.Items.Select(x => x.PlayerName), legacy.Select(x => x.Player));
        Assert.Equal(all.Items.Select(x => x.PlayerId), legacy.Select(x => x.SubjectPlayerId));
        Assert.Contains("Actual", legacy.First().Description);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Replaced_cards_use_the_recorded_subject_and_link_only_matching_tracked_reviews()
    {
        const string replaced = "DISCORD_REVIEW_CARD_REPLACED";
        await using var db = Database(
            Row(1, replaced, """{"Kind":"Temple missing","Player":"Carrier"}"""),
            Row(2, replaced, """{"Kind":"WOM missing","Player":"Carrier"}"""),
            Row(3, replaced, """{"Kind":"Rename","Player":"Carrier"}"""),
            Row(4, replaced, """{"Kind":"WOM rank","Player":"Carrier"}"""),
            Row(5, replaced, """{"Kind":"Rename","Player":"Former"}"""),
            Row(6, replaced, """{"Kind":"WOM only","Player":"Carrier"}"""),
            Row(7, replaced, JsonUtil.Serialize(new
            {
                RequiredEventId = 22, PreviousPostId = 30, OldChannel = 12, OldMessage = 81,
                Kind = "WOM only", Player = "Visitor", HandledByDiscordUserId = 13, ChannelId = 12,
                DiscordMessageId = 85, Reason = "Missing"
            })));

        var service = new ReadOnlyConsoleQueryService(db, config);
        var all = await service.GetActivityAsync(null, null, null, null, null, null, null, 20, default);
        Assert.Equal(["Visitor", "Carrier", "Former", "Carrier", "Carrier", "Carrier", "Carrier"], all.Items.Select(x => x.PlayerName));
        Assert.Equal([null, null, null, 32, 32, 32, 32], all.Items.Select(x => x.PlayerId));
        Assert.Null(all.Items.First().CaseId);
        var legacy = await LegacyAsync(db);
        Assert.Equal(all.Items.Select(x => x.PlayerName), legacy.Select(x => x.Player));
        Assert.Equal(all.Items.Select(x => x.PlayerId), legacy.Select(x => x.SubjectPlayerId));
        Assert.DoesNotContain("Carrier", legacy.First().Description);
        var profile = await service.GetProfileAsync(32, null, default);
        Assert.Equal(["4", "3", "2", "1"], profile!.LifecycleEvents.Select(x => x.EventId));
        var result = await new AppController(db, config).GetPlayerProfile(32, default);
        var member = Assert.IsType<PlayerProfileResponseDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal([4, 3, 2, 1], member.RecentEvents.Select(x => x.Id));
    }

    [Fact]
    public async Task Incomplete_or_ambiguous_replacement_markers_never_inherit_the_storage_owner()
    {
        const string replaced = "DISCORD_REVIEW_CARD_REPLACED";
        await using var db = Database(
            Row(1, replaced, "{"),
            Row(2, replaced, """{"Kind":"WOM only"}"""),
            Row(3, replaced, """{"Kind":"Unknown","Player":"Carrier"}"""),
            Row(4, replaced, """{"Kind":false,"Player":"Carrier"}"""),
            Row(5, replaced, """{"Kind":"WOM only","kind":"Rename","Player":"Carrier"}"""),
            Row(6, replaced, """{"Kind":"Rename","Player":false}"""),
            Row(7, replaced, """{"Player":"Visitor"}"""));

        var legacy = await LegacyAsync(db);
        Assert.Equal("Visitor", legacy.First().Player);
        Assert.Null(legacy.Last().Player);
        Assert.All(legacy, item => Assert.Null(item.SubjectPlayerId));
        var service = new ReadOnlyConsoleQueryService(db, config);
        Assert.Empty((await service.GetProfileAsync(32, null, default))!.LifecycleEvents);
    }

    private static async Task<IReadOnlyList<ActivityEventDto>> LegacyAsync(TrackerDbContext db)
    {
        var result = Assert.IsType<OkObjectResult>(await new ActivityController(db).Get(null, true, default));
        return Assert.IsAssignableFrom<IEnumerable<ActivityEventDto>>(result.Value).ToList();
    }

    [Fact]
    public async Task Wom_only_posts_and_related_discord_bookkeeping_do_not_describe_the_carrier_review()
    {
        await using var db = Database(
            Row(1, "TEMPLE_MISSING_ACTION_REQUIRED", """{"Username":"Carrier"}""", "OPEN"),
            Row(2, "WOM_ONLY_ACTION_REQUIRED", """{"Username":"Other"}""", "OPEN"),
            Row(3, "WOM_ONLY_DISCORD_POSTED", """{"Username":"Other","RequiredEventId":2}"""),
            Row(4, "DISCORD_POST_LEASE", """{"Key":"wom-only:2"}"""),
            Row(5, "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED", """{"Extra":{"Reason":"wom-only-action-handled"}}"""));
        var controller = new ReviewController(db, config, null!, null!);
        async Task<string> CardState()
        {
            var queue = Assert.IsType<OkObjectResult>(await controller.Queue(default));
            return Assert.Single(Assert.IsAssignableFrom<IEnumerable<ReviewQueueRowDto>>(queue.Value)).DiscordCardState;
        }
        Assert.Equal("Card missing (reposting)", await CardState());
        db.LifecycleEvents.AddRange(
            Row(6, "TEMPLE_MISSING_DISCORD_POSTED", """{"RequiredEventId":1}"""),
            Row(7, "DISCORD_POSTED_MESSAGE_MISSING", """{"CardType":"wom-only","RequiredEventId":2}"""));
        await db.SaveChangesAsync();
        Assert.Equal("Card live", await CardState());
        var profile = await new ReadOnlyConsoleQueryService(db, config).GetProfileAsync(32, null, default);
        Assert.Equal(["6", "1"], profile!.LifecycleEvents.Select(x => x.EventId));
        var legacy = await new AppController(db, config).GetPlayerProfile(32, default);
        var member = Assert.IsType<PlayerProfileResponseDto>(Assert.IsType<OkObjectResult>(legacy).Value);
        Assert.Equal([6, 1], member.RecentEvents.Select(x => x.Id));
    }
}
