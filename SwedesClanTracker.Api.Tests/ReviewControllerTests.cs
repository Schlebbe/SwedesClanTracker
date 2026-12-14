using System.Security.Claims;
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
        Assert.Equal(remove ? 1 : 2, http.Calls);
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
        Assert.Equal(2, http.Calls);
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
        SeedMissingAsync(TrackerDbContext db, IConfiguration? configuration = null)
    {
        var player = new Player { Username = "Missing", Status = PlayerStatus.MISSING_PENDING_REVIEW };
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

    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public string? TempleReadQuery { get; private set; }
        public string? TempleWriteId { get; private set; }
        public bool Fail { get; set; }
        public string? WomCsv { get; set; }
        public Func<Task>? DuringRequest { get; set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (DuringRequest is not null) await DuringRequest();
            if (WomCsv is not null && request.RequestUri!.AbsolutePath.EndsWith("/csv"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(WomCsv) };
            if (request.RequestUri!.AbsolutePath == "/api/groupmembers.php")
            {
                TempleReadQuery = request.RequestUri.Query;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") };
            }
            if (request.RequestUri.AbsolutePath == "/api/add_group_member.php")
            {
                var form = await request.Content!.ReadAsStringAsync(ct);
                TempleWriteId = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(form)["id"].ToString();
            }
            return new HttpResponseMessage(Fail ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.OK);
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task New_evidence_inserted_during_http_does_not_get_consumed(bool remove)
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new TrackerDbContext(options);
        var (controller, http, player, required, pending, version) = await SeedMissingAsync(db);
        http.DuringRequest = async () =>
        {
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
        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(1, http.Calls);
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
