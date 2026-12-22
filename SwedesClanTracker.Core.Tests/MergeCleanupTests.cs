using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace SwedesClanTracker.Core.Tests;

[Collection("WiseOldManClient")]
public sealed class MergeCleanupTests
{
    [Theory]
    [InlineData("860", "Member", HttpStatusCode.TooManyRequests)]
    [InlineData("861", null, HttpStatusCode.ServiceUnavailable)]
    [InlineData("862", "Captain", HttpStatusCode.OK)]
    public async Task Cached_role_or_absence_cannot_authorize_cleanup_or_merge_during_failure_or_cooldown(
        string group, string? cached, HttpStatusCode failure)
    {
        await using var db = CreateDb();
        var (id, version) = await SeedAsync(db);
        var handler = new Roster(cached);
        using var http = new HttpClient(handler);
        var wom = Client(http, group);
        Assert.Equal(cached, await wom.GetMemberRoleAsync("Old Alias", default));
        handler.Status = failure;
        handler.Role = ""; // HTTP 200 with a missing role is not proof of absence either.
        var service = new MergeReviewService(db, wom);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await service.ConfirmSuggestedAsync(id, "tester", "web", default, version);
            Assert.Empty(handler.Removals);
            Assert.False(result.Success);
            Assert.False(result.Stale);
            Assert.Contains("retry", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(db.ChangeTracker.HasChanges());
            await AssertPendingAsync(db, id, version);
        }
        Assert.Equal(2, handler.Reads);
    }

    [Theory]
    [InlineData("863", null)]
    [InlineData("864", "Recruit")]
    [InlineData("865", "Captain")]
    [InlineData("866", "custom")]
    public async Task Fresh_absence_or_a_non_member_role_needs_no_delete(string group, string? current)
    {
        await using var db = CreateDb();
        var (id, version) = await SeedAsync(db);
        var handler = new Roster("member");
        using var http = new HttpClient(handler);
        var wom = Client(http, group);
        await wom.GetMemberRolesAsync(default);
        handler.Role = current;

        var result = await new MergeReviewService(db, wom)
            .ConfirmSuggestedAsync(id, "tester", "discord", default, version);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, handler.Reads);
        Assert.Empty(handler.Removals);
        Assert.Equal("Current", (await db.Players.AsNoTracking().SingleAsync()).Username);
    }

    [Fact]
    public async Task Unconfirmed_member_removal_leaves_the_same_review_pending_for_retry()
    {
        await using var db = CreateDb();
        var (id, version) = await SeedAsync(db);
        var handler = new Roster("Member") { RejectDelete = true };
        using var http = new HttpClient(handler);
        var service = new MergeReviewService(db, Client(http, "867"));

        var result = await service.ConfirmSuggestedAsync(id, "tester", "web", default, version);
        Assert.False(result.Success);
        Assert.Single(handler.Removals);
        Assert.Equal(2, handler.Reads); // Preflight and verification after failed DELETE.
        await AssertPendingAsync(db, id, version);

        handler.RejectDelete = false;
        Assert.True((await service.ConfirmSuggestedAsync(id, "tester", "web", default, version)).Success);
        Assert.Equal(3, handler.Reads);
        Assert.Equal(["Old Alias", "Old Alias"], handler.Removals);
        Assert.Single(await db.LifecycleEvents.Where(e => e.EventType == "MERGE_ACTION_APPLIED").ToListAsync());
    }

    [Postgres.PostgresFact]
    public async Task Postgres_merge_retry_after_local_failure_rechecks_absence_instead_of_repeating_delete()
    {
        await using var cluster = new Postgres.DisposablePostgres();
        await cluster.StartAsync();
        var handler = new Roster("member");
        using var http = new HttpClient(handler);
        var wom = Client(http, "868");
        int id;
        string version;
        await using (var db = await cluster.OpenAsync())
        {
            await db.Database.MigrateAsync();
            (id, version) = await SeedAsync(db);
            // Simulate failure after SQL writes but before the review transaction commits.
            db.SavedChanges += (_, _) => throw new DbUpdateException("Synthetic failure before commit.");
            var service = new MergeReviewService(db, wom);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(
                () => service.ConfirmSuggestedAsync(id, "tester", "web", default, version));
            Assert.Equal("Synthetic failure before commit.", failure.Message);
            Assert.Equal(["Old Alias"], handler.Removals);
        }

        await using var retry = await cluster.OpenAsync();
        await AssertPendingAsync(retry, id, version);
        var result = await new MergeReviewService(retry, wom)
            .ConfirmSuggestedAsync(id, "tester", "web", default, version);
        Assert.True(result.Success, result.Message);
        Assert.Equal(2, handler.Reads);
        Assert.Equal(["Old Alias"], handler.Removals);
        await using var check = await cluster.OpenAsync();
        var canonical = await check.Players.SingleAsync();
        Assert.NotEqual(id, canonical.Id);
        Assert.Equal("Current", canonical.Username);
        Assert.Equal(canonical.Id, (await check.PlayerSnapshots.SingleAsync()).PlayerId);
        Assert.Equal(canonical.Id, (await check.LifecycleEvents.SingleAsync(e => e.EventType == "MERGE_ACTION_APPLIED")).PlayerId);
    }

    private static TrackerDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(int Id, string Version)> SeedAsync(TrackerDbContext db)
    {
        var old = new Player { Username = "Old Alias", Status = PlayerStatus.MISSING_PENDING_REVIEW };
        var current = new Player { Username = "Current", Status = PlayerStatus.MERGE_SUGGESTED };
        current.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2000, Timestamp = DateTimeOffset.UtcNow });
        db.AddRange(old, current);
        await db.SaveChangesAsync();
        var metadata = JsonUtil.Serialize(new { NewPlayer = current.Username, SuggestedPrevious = old.Username, PreviousPlayerId = old.Id });
        db.AddRange(new LifecycleEvent { PlayerId = current.Id, EventType = "MERGE_SUGGESTED", MetadataJson = metadata },
            new LifecycleEvent { PlayerId = current.Id, EventType = "MERGE_ACTION_REQUIRED", MetadataJson = metadata });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (current.Id, (await ReviewCases.ReadAsync(db, default)).Get(current.Id)!.Version);
    }

    private static async Task AssertPendingAsync(TrackerDbContext db, int id, string version)
    {
        Assert.Equal(2, await db.Players.CountAsync());
        Assert.Equal(id, (await db.PlayerSnapshots.AsNoTracking().SingleAsync()).PlayerId);
        Assert.Equal(version, (await ReviewCases.ReadAsync(db, default)).Get(id)!.Version);
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType == "MERGE_ACTION_APPLIED"));
    }

    private static WiseOldManClient Client(HttpClient http, string group) =>
        new(http, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WiseOldMan:GroupId"] = group, ["WiseOldMan:VerificationCode"] = "fake"
        }).Build());

    private sealed class Roster(string? role) : HttpMessageHandler
    {
        public string? Role { get; set; } = role;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool RejectDelete { get; set; }
        public List<string> Removals { get; } = [];
        public int Reads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Removals.Add(body.RootElement.GetProperty("members")[0].GetString()!);
                if (RejectDelete) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                Role = null;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Reads++;
            var row = Role is null ? "" : $"Old_Alias,{Role}\n";
            return new HttpResponseMessage(Status) { Content = new StringContent("Player,Role\n" + row) };
        }
    }
}
