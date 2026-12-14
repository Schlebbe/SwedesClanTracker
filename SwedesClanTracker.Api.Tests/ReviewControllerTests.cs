using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

        Assert.IsType<ConflictObjectResult>(await controller.ManualMerge(636, new("Ticsmongo"), default));
        Assert.Equal(0, service.NewPlayerId);
        var response = await controller.ManualMerge(
            636,
            new MergeReassignRequest("Ticsmongo"),
            CancellationToken.None, "displayed-version");
        Assert.Equal("displayed-version", service.Version);

        Assert.IsType<OkObjectResult>(response);
        Assert.Equal(636, service.NewPlayerId);
        Assert.Equal("Ticsmongo", service.PreviousUsername);
        Assert.Equal("web-manual", service.Source);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("closed")]
    [InlineData("restored")]
    [InlineData("replaced")]
    [InlineData("wrong-type")]
    [InlineData("renamed")]
    [InlineData("edited")]
    [InlineData("controlled")]
    public async Task Old_web_action_cannot_change_a_different_case(string kind)
    {
        await using var db = CreateDbContext();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        switch (kind)
        {
            case "legacy": version = null; break;
            case "closed": required.Status = "DONE"; break;
            case "restored": player.Status = PlayerStatus.ACTIVE; break;
            case "replaced":
                required.Status = "DONE";
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = player.Id, EventType = required.EventType, MetadataJson = required.MetadataJson
                });
                break;
            case "wrong-type": required.EventType = "WOM_MISSING_ACTION_REQUIRED"; break;
            case "renamed": player.Username = "Different"; break;
            case "edited": required.MetadataJson = JsonUtil.Serialize(new { player.Username, Source = "replacement" }); break;
            case "controlled":
                db.LifecycleEvents.Add(new LifecycleEvent
                {
                    PlayerId = 99, EventType = "MERGE_ACTION_REQUIRED",
                    MetadataJson = JsonUtil.Serialize(new { SuggestedPreviousPlayerId = player.Id })
                });
                break;
        }
        await db.SaveChangesAsync();
        var initial = player.Status;
        Assert.IsType<ConflictObjectResult>(await controller.RemoveFromDb(player.Id, default, version));
        Assert.IsType<ConflictObjectResult>(await controller.AddBackToTemple(player.Id, default, version));
        Assert.IsType<ConflictObjectResult>(await controller.SetStatus(player.Id, new(PlayerStatus.REMOVED_CONFIRMED), default, version));
        Assert.Equal(0, http.Calls);
        Assert.Equal(initial, player.Status);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.False(await db.LifecycleEvents.AnyAsync(x => x.EventType == "TEMPLE_MISSING_ACTION_APPLIED"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queue_version_applies_once_and_only_removal_dismisses_promotions(bool remove)
    {
        await using var db = CreateDbContext();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        player.LastSeen = DateTimeOffset.UtcNow; // unrelated sync timestamps do not expire the action
        await db.SaveChangesAsync();
        var result = remove ? await controller.RemoveFromDb(player.Id, default, version) :
            await controller.AddBackToTemple(player.Id, default, version);
        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(remove ? PlayerStatus.REMOVED_CONFIRMED : PlayerStatus.ACTIVE, player.Status);
        Assert.Equal(remove ? PromotionStatus.DISMISSED : PromotionStatus.PENDING, pending.Status);
        Assert.Equal("DONE", required.Status);
        var update = await db.LifecycleEvents.SingleAsync(x => x.EventType == "TEMPLE_MISSING_ACTION_APPLIED");
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(update.MetadataJson, "RequiredEventId", required.Id));
        Assert.True(LifecycleMetadataMatcher.HasStringProperty(update.MetadataJson, "ReviewVersion", version!));
        Assert.IsType<ConflictObjectResult>(await controller.RemoveFromDb(player.Id, default, version));
        Assert.Equal(2, http.Calls);
    }

    [Theory]
    [InlineData(false, "accepted", 200, 2, "Accepted", "Accepted", "NotChecked")]
    [InlineData(true, "accepted", 200, 2, "NotRequested", "Accepted", "NotChecked")]
    [InlineData(false, "disabled", 200, 1, "Accepted", "SkippedUnconfigured", "NotChecked")]
    [InlineData(true, "disabled", 200, 1, "NotRequested", "SkippedUnconfigured", "NotChecked")]
    [InlineData(false, "temple-failure", 400, 1, "Failed", "NotRequested", "NotChecked")]
    [InlineData(false, "wom-present", 200, 3, "Accepted", "Failed", "Present")]
    [InlineData(false, "wom-absent", 400, 3, "Accepted", "Failed", "Absent")]
    [InlineData(false, "wom-invalid", 400, 3, "Accepted", "Failed", "Unknown")]
    [InlineData(true, "wom-absent", 200, 3, "NotRequested", "Failed", "Absent")]
    [InlineData(true, "wom-present", 400, 3, "NotRequested", "Failed", "Present")]
    [InlineData(false, "timeout", 502, 2, "Accepted", "Unknown", "NotChecked")]
    [InlineData(true, "timeout", 502, 2, "NotRequested", "Unknown", "NotChecked")]
    public async Task Missing_web_outcomes_distinguish_transport_roster_and_tracker(
        bool remove, string scenario, int status, int calls, string templeRequest, string womRequest, string membership)
    {
        await using var db = CreateDbContext();
        var config = scenario != "disabled" ? null : new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TempleOsrs:ApiKey"] = "fake", ["WiseOldMan:GroupId"] = "1" }).Build();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db, config);
        http.Fail = scenario == "temple-failure";
        http.WomCsv = scenario switch
        {
            "wom-present" => "Player,Role\nMissing,member",
            "wom-absent" => "Player,Role\nOther,member",
            "wom-invalid" => "private-response",
            _ => null
        };
        if (scenario == "timeout")
            http.DuringRequest = () => http.Calls == calls ? throw new TaskCanceledException("private-response") : Task.CompletedTask;

        var result = Assert.IsAssignableFrom<ObjectResult>(remove
            ? await controller.RemoveFromDb(player.Id, default, version)
            : await controller.AddBackToTemple(player.Id, default, version));

        Assert.Equal(status, result.StatusCode);
        Assert.Equal(calls, http.Calls);
        if (womRequest is "NotRequested" or "SkippedUnconfigured") Assert.Empty(http.WomMethods);
        else
        {
            Assert.Equal(remove ? HttpMethod.Delete : HttpMethod.Post, Assert.Single(http.WomMethods));
            if (remove) Assert.Equal(player.Username, http.WomMember.GetString());
            else
            {
                Assert.Equal(player.Username, http.WomMember.GetProperty("username").GetString());
                Assert.Equal("member", http.WomMember.GetProperty("role").GetString());
            }
        }
        var body = JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web);
        Assert.DoesNotContain("private-response", body.ToString());
        var providers = body.GetProperty("providers");
        Assert.Equal(templeRequest, providers.GetProperty("temple").GetProperty("request").GetString());
        Assert.Equal(remove ? "Absent" : "NotChecked", providers.GetProperty("temple").GetProperty("membership").GetString());
        var wom = providers.GetProperty("wom");
        Assert.Equal(womRequest, wom.GetProperty("request").GetString());
        Assert.Equal(membership, wom.GetProperty("membership").GetString());
        if (womRequest == "Failed") Assert.Equal(503, wom.GetProperty("httpStatus").GetInt32());
        if (scenario == "disabled") Assert.Contains("skipped", body.GetProperty("message").GetString());
        if (scenario == "accepted") Assert.Contains("membership not checked", body.GetProperty("message").GetString());
        Assert.Equal(status == 200 ? "DONE" : "OPEN", required.Status);
        Assert.Equal(status == 200 && remove ? PromotionStatus.DISMISSED : PromotionStatus.PENDING, pending.Status);
        var update = await db.LifecycleEvents.SingleOrDefaultAsync(x => x.EventType == "TEMPLE_MISSING_ACTION_APPLIED");
        if (status != 200)
        {
            Assert.Null(update);
            Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
            Assert.Equal("NOT_APPLIED", body.GetProperty("trackerResult").GetString());
            return;
        }

        Assert.Equal(remove ? PlayerStatus.REMOVED_CONFIRMED : PlayerStatus.ACTIVE, player.Status);
        Assert.Equal(player.Status.ToString(), body.GetProperty("trackerResult").GetString());
        Assert.Equal(player.Username, body.GetProperty("player").GetString());
        Assert.Equal(remove ? "removed_from_wom_and_tombstoned" : "added_to_temple_and_wom", body.GetProperty("action").GetString());
        Assert.NotNull(update);
        Assert.DoesNotContain("private-response", update.MetadataJson);
        using var metadata = JsonDocument.Parse(update.MetadataJson);
        var recorded = metadata.RootElement.GetProperty("Providers");
        Assert.Equal(templeRequest, recorded.GetProperty("Temple").GetProperty("Request").GetString());
        Assert.Equal(remove ? "Absent" : "NotChecked", recorded.GetProperty("Temple").GetProperty("Membership").GetString());
        Assert.Equal(womRequest, recorded.GetProperty("Wom").GetProperty("Request").GetString());
        Assert.Equal(membership, recorded.GetProperty("Wom").GetProperty("Membership").GetString());
    }

    [Theory]
    [InlineData("""[" mIssInG "]""", 200, "Present")]
    [InlineData("null", 200, "Unknown")]
    [InlineData("[null]", 200, "Unknown")]
    [InlineData("""["Other","___"]""", 200, "Unknown")]
    [InlineData("private-response", 200, "Unknown")]
    [InlineData("[]", 206, "Unknown")]
    [InlineData("[]", 503, "Unknown")]
    [InlineData("timeout", 200, "Unknown")]
    public async Task Web_remove_requires_confirmed_Temple_absence_before_any_WOM_delete(string json, int code, string membership)
    {
        await using var db = CreateDbContext();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        http.TempleJson = json;
        http.TempleStatus = (System.Net.HttpStatusCode)code;
        if (json == "timeout") http.DuringRequest = () => throw new TaskCanceledException("private-response");

        var conflict = Assert.IsType<ConflictObjectResult>(await controller.RemoveFromDb(player.Id, default, version));
        Assert.Equal(1, http.Calls);
        Assert.Empty(http.WomMethods);
        var body = JsonSerializer.SerializeToElement(conflict.Value, JsonSerializerOptions.Web);
        Assert.Equal("NOT_APPLIED", body.GetProperty("trackerResult").GetString());
        Assert.DoesNotContain("private-response", body.ToString());
        Assert.Contains("refresh", body.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        var providers = body.GetProperty("providers");
        Assert.Equal(membership, providers.GetProperty("temple").GetProperty("membership").GetString());
        Assert.Equal("NotRequested", providers.GetProperty("wom").GetProperty("request").GetString());
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.Equal("OPEN", required.Status);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType.EndsWith("_APPLIED")));
    }

    [Theory]
    [InlineData("dash-before")]
    [InlineData("dash-during")]
    [InlineData("sighting")]
    [InlineData("failed-delete")]
    public async Task Removal_respects_WOM_aliases_and_newer_Temple_sightings(string scenario)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        await using var other = new TrackerDbContext(options);
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db, username: "Test Player");
        var alias = new Player { Username = "TEST-PLAYER", Status = PlayerStatus.ACTIVE };
        if (scenario == "dash-before")
        {
            other.Add(alias);
            await other.SaveChangesAsync();
        }
        if (scenario == "failed-delete") http.WomCsv = "Player,Role\nTest-Player,Commander";
        http.DuringRequest = async () =>
        {
            if (http.Calls != 1) return;
            if (scenario == "dash-during") other.Add(alias);
            if (scenario == "sighting") (await other.Players.SingleAsync()).LastSeen = DateTimeOffset.UtcNow;
            await other.SaveChangesAsync();
        };
        var result = await controller.RemoveFromDb(player.Id, default, version);
        if (scenario == "failed-delete")
        {
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(HttpMethod.Delete, Assert.Single(http.WomMethods));
        }
        else
        {
            Assert.IsType<ConflictObjectResult>(result);
            Assert.Empty(http.WomMethods);
            Assert.Equal(scenario == "dash-before" ? 0 : 1, http.Calls);
        }
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal("OPEN", required.Status);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType.EndsWith("_APPLIED")));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("bad-id")]
    [InlineData("987")]
    public async Task Web_remove_without_WOM_still_requires_the_configured_Temple_roster(string group)
    {
        await using var db = CreateDbContext();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TempleOsrs:GroupId"] = group
        }).Build();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db, config);
        http.TempleJson = """["Missing"]""";
        Assert.IsType<ConflictObjectResult>(await controller.RemoveFromDb(player.Id, default, version));
        Assert.Empty(http.WomMethods);
        Assert.Equal(group == "987" ? "?id=987" : null, http.TempleReadQuery);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal("OPEN", required.Status);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_web_caller_cancellation_is_not_reported_as_a_provider_timeout(bool remove)
    {
        await using var db = CreateDbContext();
        var (controller, http, player, required, _, version) = await SeedMissingAsync(db);
        using var caller = new CancellationTokenSource();
        http.DuringRequest = () =>
        {
            caller.Cancel();
            return Task.FromCanceled(caller.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => remove
            ? controller.RemoveFromDb(player.Id, caller.Token, version)
            : controller.AddBackToTemple(player.Id, caller.Token, version));
        Assert.Equal(1, http.Calls);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal("OPEN", required.Status);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData("<html>error</html>", false)]
    [InlineData("username,role\nOther,officer\nBroken", false)]
    [InlineData("Player,Role\nMissing,new-role", false)]
    [InlineData("Player,Role,Experience\nOther,officer", false)]
    [InlineData("Player,Role,Experience\nOther,officer,\n", true)]
    [InlineData("Player,Role,Experience\n", true)]
    public async Task Failed_web_delete_requires_confirmed_absence(string csv, bool confirmed)
    {
        await using var db = CreateDbContext();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        http.Fail = true;
        http.WomCsv = csv;
        var result = await controller.RemoveFromDb(player.Id, default, version);
        Assert.Equal(3, http.Calls);
        if (confirmed) Assert.IsType<OkObjectResult>(result);
        else Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(confirmed ? PlayerStatus.REMOVED_CONFIRMED : PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal(confirmed ? PromotionStatus.DISMISSED : PromotionStatus.PENDING, pending.Status);
        Assert.Equal(confirmed ? "DONE" : "OPEN", required.Status);
    }

    [Fact]
    public async Task Failed_provider_does_not_consume_case_or_dismiss_pending_candidate()
    {
        await using var db = CreateDbContext();
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        http.Fail = true;
        Assert.IsType<BadRequestObjectResult>(await controller.RemoveFromDb(player.Id, default, version));
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.Equal("OPEN", required.Status);
        http.Fail = false;
        Assert.IsType<OkObjectResult>(await controller.RemoveFromDb(player.Id, default, version));
    }

    [Theory]
    [InlineData(null, "449")]
    [InlineData("987", "987")]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("", null)]
    [InlineData("not-numeric", null)]
    public async Task Temple_group_is_consistent_for_registered_discovery_and_web_add(string? configured, string? expected)
    {
        var builder = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TempleOsrs:ApiKey"] = "fake"
        });
        if (configured is not null)
        {
            builder.AddInMemoryCollection(new Dictionary<string, string?> { ["TempleOsrs:GroupId"] = "123" });
            builder.AddInMemoryCollection(new Dictionary<string, string?> { ["TempleOsrs:GroupId"] = configured });
        }

        var config = builder.Build();
        await using var db = CreateDbContext();
        var (controller, http, player, required, _, version) = await SeedMissingAsync(db, config);
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddTrackerCore(config);
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => http));
        await using var provider = services.BuildServiceProvider();
        var temple = provider.GetRequiredService<ITempleClient>();

        if (expected is null)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => temple.GetRosterAsync(default));
            Assert.IsType<BadRequestObjectResult>(await controller.AddBackToTemple(player.Id, default, version));
            Assert.Equal(0, http.Calls);
            Assert.Equal("OPEN", required.Status);
            return;
        }

        Assert.Empty(await temple.GetRosterAsync(default));
        Assert.IsType<OkObjectResult>(await controller.AddBackToTemple(player.Id, default, version));
        Assert.Equal($"?id={expected}", http.TempleReadQuery);
        Assert.Equal(expected, http.TempleWriteId);
        Assert.Equal(2, http.Calls);
    }

    private static async Task<(ReviewController, FakeHttp, Player, LifecycleEvent, PromotionCandidate, string?)>
        SeedMissingAsync(TrackerDbContext db, IConfiguration? configuration = null, string username = "Missing")
    {
        var player = new Player { Username = username, Status = PlayerStatus.MISSING_PENDING_REVIEW };
        db.Add(player);
        await db.SaveChangesAsync();
        var required = new LifecycleEvent
        {
            PlayerId = player.Id, EventType = "TEMPLE_MISSING_ACTION_REQUIRED",
            MetadataJson = JsonUtil.Serialize(new { player.Username })
        };
        var pending = new PromotionCandidate { PlayerId = player.Id };
        db.AddRange(required, pending);
        await db.SaveChangesAsync();

        var http = new FakeHttp();
        var config = configuration ?? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TempleOsrs:ApiKey"] = "fake", ["WiseOldMan:GroupId"] = "1", ["WiseOldMan:VerificationCode"] = "fake"
        }).Build();
        var controller = new ReviewController(db, config, http, null!)
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext() }
        };
        var queue = Assert.IsType<OkObjectResult>(await controller.Queue(default));
        var row = Assert.Single(Assert.IsAssignableFrom<IEnumerable<ReviewQueueRowDto>>(queue.Value));
        Assert.Equal(required.Id, row.TempleRequiredId);
        Assert.NotNull(row.ReviewVersion);
        return (controller, http, player, required, pending, row.ReviewVersion);
    }

    internal sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public string? TempleReadQuery { get; private set; }
        public string TempleJson { get; set; } = "[]";
        public System.Net.HttpStatusCode TempleStatus { get; set; } = System.Net.HttpStatusCode.OK;
        public string? TempleWriteId { get; private set; }
        public bool Fail { get; set; }
        public string? WomCsv { get; set; }
        public List<HttpMethod> WomMethods { get; } = [];
        public JsonElement WomMember { get; private set; }
        public Func<Task>? DuringRequest { get; set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (request.RequestUri!.AbsolutePath.EndsWith("/members"))
            {
                WomMethods.Add(request.Method);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                WomMember = Assert.Single(body.RootElement.GetProperty("members").EnumerateArray()).Clone();
            }
            if (DuringRequest is not null) await DuringRequest();
            if (WomCsv is not null && request.RequestUri!.AbsolutePath.EndsWith("/csv"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(WomCsv) };
            if (request.RequestUri!.AbsolutePath == "/api/groupmembers.php")
            {
                TempleReadQuery = request.RequestUri.Query;
                Assert.Equal(HttpMethod.Get, request.Method);
                return new HttpResponseMessage(TempleStatus) { Content = new StringContent(TempleJson) };
            }
            if (request.RequestUri.AbsolutePath == "/api/add_group_member.php")
            {
                var form = await request.Content!.ReadAsStringAsync(ct);
                TempleWriteId = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(form)["id"].ToString();
            }
            var failed = Fail || (WomCsv is not null && request.RequestUri.Host == "api.wiseoldman.net");
            return new HttpResponseMessage(failed ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("private-response")
            };
        }
    }

    [Theory]
    [InlineData("MERGE_SUGGESTED")]
    [InlineData("MERGE_ACTION_REQUIRED")]
    public async Task Web_status_cannot_repair_or_duplicate_a_partial_merge_case(string remainingType)
    {
        await using var db = CreateDbContext();
        var (controller, http, player, _, _, version) = await SeedMissingAsync(db);
        Assert.IsType<OkResult>(await controller.SetStatus(player.Id, new(PlayerStatus.MERGE_SUGGESTED), default, version));
        var review = Assert.IsType<ReviewCase>((await ReviewCases.ReadAsync(db, default)).Get(player.Id));
        var incomplete = await db.LifecycleEvents.SingleAsync(x => review.EventIds.Contains(x.Id) &&
            (x.EventType == "MERGE_SUGGESTED" || x.EventType == "MERGE_ACTION_REQUIRED") && x.EventType != remainingType);
        incomplete.Status = "DONE";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.IsType<ConflictObjectResult>(await controller.SetStatus(
            player.Id, new(PlayerStatus.MERGE_SUGGESTED), default, review.Version));
        Assert.Null((await ReviewCases.ReadAsync(db, default)).Get(player.Id));
        var remaining = Assert.Single(await db.LifecycleEvents.Where(x => x.EventType.StartsWith("MERGE_") && x.Status == "OPEN").ToArrayAsync());
        Assert.Equal(remainingType, remaining.EventType);
        Assert.Equal(0, http.Calls);
    }

    [Fact]
    public async Task Web_status_creates_an_immediately_bound_manual_case_and_reassign_requires_both_versions()
    {
        await using var db = CreateDbContext();
        var (controller, http, player, _, _, version) = await SeedMissingAsync(db);
        Assert.IsType<OkResult>(await controller.SetStatus(player.Id, new(PlayerStatus.MERGE_SUGGESTED), default, version));
        var queue = Assert.IsType<OkObjectResult>(await controller.Queue(default));
        var row = Assert.Single(Assert.IsAssignableFrom<IEnumerable<ReviewQueueRowDto>>(queue.Value));
        Assert.NotNull(row.MergeRequiredId);
        Assert.NotNull(row.ReviewVersion);
        Assert.NotEqual(version, row.ReviewVersion);
        Assert.IsType<ConflictObjectResult>(await controller.ReassignMerge(player.Id, new("Old"), default, row.ReviewVersion));
        Assert.Equal(0, http.Calls);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task New_evidence_inserted_during_http_does_not_get_consumed(bool remove, int duringCall)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        http.DuringRequest = async () =>
        {
            if (http.Calls != duringCall) return;
            await using var other = new TrackerDbContext(options);
            other.Add(new LifecycleEvent
            {
                PlayerId = player.Id, EventType = "WOM_MISSING_ACTION_REQUIRED",
                MetadataJson = JsonUtil.Serialize(new { player.Username })
            });
            await other.SaveChangesAsync();
        };
        var result = remove ? await controller.RemoveFromDb(player.Id, default, version)
            : await controller.AddBackToTemple(player.Id, default, version);
        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(conflict.Value, JsonSerializerOptions.Web);
        Assert.Equal("NOT_APPLIED", body.GetProperty("trackerResult").GetString());
        Assert.StartsWith(ReviewCases.ChangedDuringRequest, body.GetProperty("message").GetString());
        var providers = body.GetProperty("providers");
        Assert.Equal(remove ? "NotRequested" : "Accepted", providers.GetProperty("temple").GetProperty("request").GetString());
        Assert.Equal(duringCall == 2 ? "Accepted" : "NotRequested", providers.GetProperty("wom").GetProperty("request").GetString());
        Assert.Equal(duringCall, http.Calls);
        Assert.Equal(duringCall - 1, http.WomMethods.Count);
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, player.Status);
        Assert.Equal(PromotionStatus.PENDING, pending.Status);
        Assert.Equal("OPEN", required.Status);
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(x => x.Status == "OPEN"));
        Assert.False(db.ChangeTracker.HasChanges());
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
        public string? Version { get; private set; }
        public string? PreviousUsername { get; private set; }
        public string? Source { get; private set; }

        public Task<MergeActionResult> ConfirmSuggestedAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion) =>
            Task.FromResult(new MergeActionResult(true, "ok"));

        public Task<MergeActionResult> ReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion, string? previousVersion = null) =>
            Task.FromResult(new MergeActionResult(true, "ok"));

        public Task<MergeActionResult> ManualReassignAsync(int newPlayerId, string previousUsername, string handledBy, string source, CancellationToken ct, string? reviewVersion = null)
        {
            Version = reviewVersion;
            NewPlayerId = newPlayerId;
            PreviousUsername = previousUsername;
            Source = source;
            return Task.FromResult(new MergeActionResult(true, "ok"));
        }

        public Task<MergeActionResult> AbortAsync(int newPlayerId, string handledBy, string source, CancellationToken ct, string? reviewVersion) =>
            Task.FromResult(new MergeActionResult(true, "ok"));
    }
}
