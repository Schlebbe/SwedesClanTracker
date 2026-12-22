using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Api.Contracts;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class ActionHistoryTests
{
    private const string Promotion = "PROMOTION_DISCORD_ACTION_APPLIED";
    private const string DiscordRank = "PROMOTION_DISCORD_RANK_ACTION_APPLIED";
    private const string Role = "WOM_ROLE_UPDATE_APPLIED";
    private const string Mismatch = "WOM_RANK_MISMATCH_ACTION_APPLIED";

    [Theory]
    [InlineData(Promotion, """{"Action":"dismiss","CandidateId":7,"NewRank":"General"}""", "dismissed")]
    [InlineData(Promotion, """{"Action":"rename","CandidateId":7}""", "rename")]
    [InlineData(Promotion, """{"Action":"approve","CandidateId":7,"Source":"web"}""", "rank unknown")]
    [InlineData(Promotion, """{"Action":"approve","AcceptedRank":"Captain","WomUpdateSuccess":false}""", "failed")]
    [InlineData(Promotion, """{"Action":"reject","AcceptedRank":"Captain"}""", "rejected")]
    [InlineData(Promotion, """{"Action":"approve","AcceptedRank":"Captain","success":false}""", "failed")]
    [InlineData(Promotion, """{"Action":"approve","AcceptedRank":"Captain","Success":42}""", "unknown")]
    [InlineData(Promotion, """{"Action":"approve","AcceptedRank":true}""", "rank unknown")]
    [InlineData(Promotion, """{"Action":"approve","AcceptedRank":"General","AcceptedRank":"Captain"}""", "unknown")]
    [InlineData("TEMPLE_MISSING_ACTION_APPLIED", """{"Action":"remove","Player":"Stone"}""", "removal recorded")]
    [InlineData("WOM_MISSING_ACTION_APPLIED", """{"Action":"reinstate","Player":"Stone"}""", "reinstatement recorded")]
    [InlineData(DiscordRank, """{"Action":"set","RequestedRank":"Captain","Success":false,"CandidateId":7}""", "failed")]
    [InlineData(DiscordRank, """{"Action":"set","RequestedRank":"General","Success":true,"AlreadyCorrect":true,"AcceptedRank":"General"}""", "already correct")]
    [InlineData(DiscordRank, """{"Action":"set","RequestedRank":"Captain","Details":{"Success":true,"AcceptedRank":"Captain"}}""", "unknown")]
    [InlineData(DiscordRank, """{"Action":"set","Success":true,"RequestedRank":"General"}""", "rank unknown")]
    [InlineData(DiscordRank, "{", "unknown")]
    [InlineData(Role, """{"Player":"Stone","RequestedRole":"Captain","UpdatedRole":"Captain","Success":false,"HttpStatus":403}""", "failed")]
    [InlineData(Role, """{"Player":"Stone","RequestedRole":"Captain","UpdatedRole":"Captain","Success":true,"Skipped":true,"HttpStatus":0}""", "skipped")]
    [InlineData(Role, """{"Player":"Stone","RequestedRole":"Captain","UpdatedRole":"Captain"}""", "unknown")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_db_to_wom","RequestedRole":"General","WomRankAfter":"Member","HttpStatus":400,"Stale":true}""", "failed")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_wom_to_db","DbRankAfter":"General","Stale":true}""", "stale")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_db_to_wom","RequestedRole":"Captain","ActualWomRole":"Member"}""", "unknown")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"dismiss","Stale":false,"DbRankAfter":"General"}""", "dismissed")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"ignore","Stale":false,"WomRankAfter":"Captain"}""", "ignored")]
    [InlineData("MERGE_ACTION_APPLIED", """{"Action":"abort","SuggestedPrevious":"Other","NewPlayer":"Stone"}""", "aborted")]
    [InlineData("TEMPLE_NAME_CHANGE_ACTION_APPLIED", """{"Action":"decline","PreviousUsername":"Other","NewUsername":"Stone"}""", "declined")]
    [InlineData("TEMPLE_NAME_CHANGE_ACTION_APPLIED", """{"Action":"confirm","PreviousUsername":"Other","NewUsername":"Stone"}""", "manual")]
    public async Task Negative_or_incomplete_action_never_invents_a_transition(string type, string json, string expected)
    {
        await using var db = await HistoryAsync(type, json);
        var console = new ReadOnlyConsoleController(new(db, Config));
        var item = Assert.Single((await console.GetActivity(null, null, null, null, null, null, null)).Items);
        Assert.Contains(expected, item.Label, StringComparison.OrdinalIgnoreCase);
        Assert.Null(item.Actor);
        Assert.Equal("DONE", item.Status);
        Assert.Equal(When, item.OccurredAt);
        Assert.DoesNotContain(item.Evidence, x => IsResult(x.Label) && x.Value != null);
        var text = item.Evidence.Single(x => x.Label == "Observation").Value!;
        Assert.DoesNotContain("accepted", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("resolved", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" -> ", text);
        Assert.DoesNotContain("An operator", text);
        var recent = Assert.Single((await console.GetOverview(default)).RecentChanges);
        Assert.Equal(item.Label, recent.Label);
        Assert.Equal(text, recent.Detail);

        var profile = await new ReadOnlyConsoleQueryService(db, Config).GetProfileAsync(1, null, default);
        var history = Assert.Single(profile!.LifecycleEvents);
        Assert.Equal(item.Label, history.Label);
        Assert.Equal(text, history.Evidence.Single(x => x.Label == "Observation").Value);

        var legacy = Assert.Single(Value<IEnumerable<ActivityEventDto>>(await new ActivityController(db).Get(null, null, default)));
        Assert.Equal(item.Label, legacy.Title);
        Assert.DoesNotContain(legacy.Details, x => IsResult(x.Label));
        Assert.DoesNotContain("accepted", legacy.Description, StringComparison.OrdinalIgnoreCase);
        var app = new AppController(db, Config);
        var changes = Value<HomeResponseDto>(await app.GetHome(default)).MeaningfulChanges;
        Assert.Contains(item.Label, Assert.Single(changes).Title);
        Assert.NotEqual("success", changes[0].Tone);
        var log = Value<ClanLogResponseDto>(await app.GetClanLog(default));
        Assert.Equal(item.Label, Assert.Single(log.Important).Title);
        Assert.DoesNotContain("accepted", log.Important[0].Detail, StringComparison.OrdinalIgnoreCase);
        var oldProfile = Value<PlayerProfileResponseDto>(await app.GetPlayerProfile(1, default));
        Assert.Equal(item.Label, Assert.Single(oldProfile.RecentEvents).Title);
        var status = Value<LiveStatusResponse>(await new StatusController(db).Get(default));
        Assert.Equal(item.Label, status.Components.Single(x => x.Component == "Recent Event").State);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData(Promotion, """{"Action":"approve","CandidateId":7,"NewRank":"General","AcceptedRank":"Captain","HandledBy":"Officer"}""", "Accepted rank")]
    [InlineData(DiscordRank, """{"Action":"set","CandidateId":7,"RequestedRank":"General","AcceptedRank":"Captain","Success":true,"HandledBy":"Officer"}""", "Accepted rank")]
    [InlineData(Role, """{"Player":"Stone","RequestedRole":"General","UpdatedRole":"Captain","Success":true,"HandledBy":"Officer"}""", "Recorded role")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_db_to_wom","RequestedRole":"General","UpdatedRole":"Captain","Stale":false,"HandledBy":"Officer"}""", "Recorded role")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_wom_to_db","ExpectedRank":"General","DbRankAfter":"Captain","Stale":false,"HandledBy":"Officer"}""", "Database rank after")]
    public async Task Only_explicit_results_become_rank_or_role_evidence(string type, string json, string resultLabel)
    {
        await using var db = await HistoryAsync(type, json);
        var service = new ReadOnlyConsoleQueryService(db, Config);
        var item = Assert.Single((await service.GetActivityAsync(null, null, null, null, null, null, null, 10, default)).Items);
        Assert.Equal("Officer", item.Actor);
        var accepted = Assert.Single(item.Evidence, x => IsResult(x.Label) && x.Value != null);
        Assert.Equal(resultLabel, accepted.Label);
        Assert.Equal("Captain", accepted.Value);
        if (type == DiscordRank)
            Assert.Equal("General", Assert.Single(item.Evidence, x => x.Label == "Requested rank").Value);
        if (type == Role)
            Assert.Equal("General", Assert.Single(item.Evidence, x => x.Label == "Requested role").Value);
        Assert.Equal(When, accepted.ObservedAt);
        Assert.Equal("Officer", item.Evidence.Single(x => x.Label == "Handled by").Value);
        Assert.Contains("Captain", Assert.Single((await service.GetOverviewAsync(default)).RecentChanges).Detail);
        var profile = await service.GetProfileAsync(1, null, default);
        Assert.Equal("Captain", Assert.Single(profile!.LifecycleEvents).Evidence.Single(x => x.Label == resultLabel).Value);
        var legacy = Assert.Single(Value<IEnumerable<ActivityEventDto>>(await new ActivityController(db).Get(null, null, default)));
        Assert.Equal("Captain", Assert.Single(legacy.Details, x => IsResult(x.Label)).Value);
    }

    [Theory]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_db_to_wom","DbRankBefore":"General","RequestedRole":"General","UpdatedRole":"Captain","WomRankAfter":"Captain","HttpStatus":200,"Stale":false}""", "Wise Old Man rank update recorded", "Captain")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_db_to_wom","RequestedRole":"General","WomRankAfter":"Captain","HttpStatus":200,"Stale":false}""", "Wise Old Man rank update recorded", "Captain")]
    [InlineData(Mismatch, """{"Player":"Stone","Action":"sync_db_to_wom","RequestedRole":"General","UpdatedRole":"General","HttpStatus":200,"Stale":false}""", "Wise Old Man rank update recorded", "General")]
    [InlineData(Role, """{"Player":"Stone","RequestedRole":"General","UpdatedRole":"General","HttpStatus":200,"Success":true}""", "Wise Old Man role update recorded", "General")]
    public async Task Outbound_role_history_does_not_claim_verified_provider_state(
        string type, string json, string expectedTitle, string recorded)
    {
        await using var db = await HistoryAsync(type, json);
        var console = new ReadOnlyConsoleController(new(db, Config));
        var item = Assert.Single((await console.GetActivity(null, null, null, null, null, null, null)).Items);
        var expected = $"Stone: {expectedTitle}: Requested role: General; Recorded role: {recorded}.";
        Assert.Equal(expectedTitle, item.Label);
        Assert.Equal(expected, item.Evidence.Single(x => x.Label == "Observation").Value);
        var recent = Assert.Single((await console.GetOverview(default)).RecentChanges);
        Assert.Equal(expectedTitle, recent.Label);
        Assert.Equal(expected, recent.Detail);

        var legacy = Assert.Single(Value<IEnumerable<ActivityEventDto>>(await new ActivityController(db).Get(null, null, default)));
        Assert.Equal(expectedTitle, legacy.Title);
        Assert.Equal(expected, legacy.Description);
    }

    private const string Attempt = "PROMOTION_WOM_WRITE_ATTEMPT";

    [Fact]
    public async Task Reconciliation_describes_an_observation_without_following_a_later_candidate()
    {
        await using var db = await HistoryAsync(PromotionWomRecovery.ReconciledEvent, JsonUtil.Serialize(new
        {
            CandidateId = 7, OwnerId = 1, Player = "Original", RequestedRole = "Commander",
            ObservedRole = "Captain", HandledBy = "Verifier", Details = "private response"
        }));
        var service = new ReadOnlyConsoleQueryService(db, Config);
        var entry = Assert.Single((await service.GetActivityAsync(null, null, null, null, null, null, null, 10, default)).Items);
        Assert.Equal("Original", entry.PlayerName);
        Assert.Null(entry.PlayerId);
        Assert.Equal("Verifier", entry.Actor);
        Assert.Contains("observation only", entry.Label);
        Assert.Contains(entry.Evidence, x => x.Label == "Observed role" && x.Value == "Captain");
        Assert.DoesNotContain(entry.Evidence, x => x.Value is { } value &&
            (value.Contains("General") || value.Contains("private response")));
        var legacy = Assert.Single(Value<IEnumerable<ActivityEventDto>>(await new ActivityController(db).Get(null, null, default)));
        Assert.Null(legacy.SubjectPlayerId);
        Assert.Equal(entry.Label, legacy.Title);
        Assert.DoesNotContain(legacy.Details, x => x.Value.Contains("private response") || x.Value == "General");
    }

    [Theory]
    [InlineData("Rejected", 403, "DONE", "rejected")]
    [InlineData("NotSent", null, "DONE", "not sent")]
    [InlineData("NotSent", 0, "DONE", "not sent")]
    [InlineData("Unknown", 503, "OPEN", "unknown")]
    [InlineData("Unknown", null, "DONE", "unknown")]
    [InlineData("Acknowledged", 200, "OPEN", "acknowledged")]
    [InlineData("Acknowledged", 204, "DONE", "acknowledged")]
    [InlineData("Acknowledged", 500, "DONE", "unknown")]
    [InlineData("private response", 200, "DONE", "unknown")]
    public async Task Promotion_write_attempt_reports_only_the_original_request(
        string outcome, int? httpStatus, string status, string expected)
    {
        // The linked candidate has since been approved for General. Neither that
        // nor closing the record establishes that the original request succeeded.
        await using var db = await HistoryAsync(Attempt, JsonUtil.Serialize(new
        {
            CandidateId = 7, PlayerId = 1, Player = "Stone", RequestedRole = "Captain",
            Outcome = outcome, HttpStatus = httpStatus, Source = "web", HandledBy = "First",
            Details = new { Body = "private response", AcceptedRank = "General" }
        }), status);
        var console = new ReadOnlyConsoleController(new(db, Config));
        var item = Assert.Single((await console.GetActivity(Attempt, status, "Stone", null, null, null, null)).Items);
        Assert.Equal(status, item.Status);
        Assert.Equal(1, item.PlayerId);
        Assert.Equal("First", item.Actor);
        Assert.Contains("Wise Old Man", item.Label);
        Assert.Contains(expected, item.Label, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(item.Evidence, x => x.Label == "Action" && x.Value == "Role write attempt");
        Assert.Contains(item.Evidence, x => x.Label == "Requested role" && x.Value == "Captain");
        Assert.DoesNotContain(item.Evidence, x => IsResult(x.Label));
        var observation = item.Evidence.Single(x => x.Label == "Observation").Value;
        Assert.DoesNotContain("approved", observation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("General", observation);
        Assert.DoesNotContain("private response", observation);
        var recent = Assert.Single((await console.GetOverview(default)).RecentChanges);
        Assert.Equal(item.Label, recent.Label);
        Assert.Equal(observation, recent.Detail);

        var profile = await new ReadOnlyConsoleQueryService(db, Config).GetProfileAsync(1, null, default);
        var entry = Assert.Single(profile!.LifecycleEvents);
        Assert.Equal(item.Label, entry.Label);
        Assert.Contains(entry.Evidence, x => x.Label == "Action");
        var legacy = Assert.Single(Value<IEnumerable<ActivityEventDto>>(await new ActivityController(db).Get(null, null, default)));
        Assert.Equal(item.Label, legacy.Title);
        Assert.Equal(observation, legacy.Description);
        Assert.DoesNotContain(legacy.Details, x => x.Value.Contains("private response") || x.Value == "General" || x.Value == "APPROVED");
        var app = new AppController(db, Config);
        var change = Assert.Single(Value<HomeResponseDto>(await app.GetHome(default)).MeaningfulChanges);
        Assert.Contains(item.Label, change.Title);
        Assert.NotEqual("success", change.Tone);
        Assert.Equal(item.Label, Assert.Single(Value<ClanLogResponseDto>(await app.GetClanLog(default)).Important).Title);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData("""{"Player":"Original","PlayerId":1,"CandidateId":7,"Outcome":"Unknown"}""", "Original")]
    [InlineData("""{"Player":"Stone","PlayerId":2,"CandidateId":7,"Outcome":"Unknown"}""", "Stone")]
    [InlineData("""{"CandidateId":7,"Details":{"Player":"Wrong","Outcome":"Acknowledged"}}""", null)]
    [InlineData("""{"Outcome":"Rejected","Outcome":"Acknowledged"}""", null)]
    [InlineData("{", null)]
    public async Task Promotion_write_attempt_does_not_follow_the_current_owner(string json, string? target)
    {
        await using var db = await HistoryAsync(Attempt, json);
        var service = new ReadOnlyConsoleQueryService(db, Config);
        var entry = Assert.Single((await service.GetActivityAsync(null, null, null, null, null, null, null, 10, default)).Items);
        Assert.Equal(target, entry.PlayerName);
        Assert.Null(entry.PlayerId);
        Assert.Contains("unknown", entry.Label);
        Assert.Empty((await service.GetProfileAsync(1, null, default))!.LifecycleEvents);
        var legacy = Assert.Single(Value<IEnumerable<ActivityEventDto>>(await new ActivityController(db).Get(null, null, default)));
        Assert.Null(legacy.SubjectPlayerId);
        Assert.Equal(target, legacy.Player);
        Assert.Equal(target, Assert.Single((await service.GetOverviewAsync(default)).RecentChanges).PlayerName);
        Assert.DoesNotContain("Wrong", legacy.Description);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    private static bool IsResult(string label) => label.Replace(" ", "").ToLowerInvariant() is
        "acceptedrank" or "recordedrole" or "acceptedrole" or "updatedrole" or "databaserankafter" or "wiseoldmanrankafter" or "dbrankafter" or "womrankafter";

    private static readonly DateTimeOffset When = DateTimeOffset.UtcNow.AddMinutes(-2);
    private static readonly IConfiguration Config = new ConfigurationBuilder().Build();
    private static T Value<T>(IActionResult result) => Assert.IsAssignableFrom<T>(Assert.IsType<OkObjectResult>(result).Value);

    private static async Task<TrackerDbContext> HistoryAsync(string type, string json, string status = "DONE")
    {
        var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var player = new Player { Id = 1, Username = "Stone", Status = PlayerStatus.ACTIVE, LastSeen = When };
        db.Players.Add(player);
        db.PromotionCandidates.Add(new PromotionCandidate
        {
            Id = 7, Player = player, OldRank = "Commander", NewRank = "General", Status = PromotionStatus.APPROVED, CreatedAt = When
        });
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            Id = 1, PlayerId = player.Id, EventType = type, MetadataJson = json, Status = status, CreatedAt = When
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return db;
    }
}
