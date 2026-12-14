using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace SwedesClanTracker.Core.Tests;

[Collection("WiseOldManClient")]
public sealed class RosterObservationTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[\"New Player\", \"___\"]")]
    [InlineData("[\"New Player\", 4]")]
    [InlineData("{}")]
    public async Task Invalid_temple_payload_aborts_before_any_membership_changes(string body)
    {
        await using var db = await SeedAsync();
        var handler = new RosterHandler(body, "Player,Role\n");
        using var http = new HttpClient(handler);
        var sync = new TrackerSyncService(db, new TempleClient(http, NullLogger<TempleClient>.Instance), Wom(http, "801"));

        await Assert.ThrowsAsync<JsonException>(() => sync.SyncRosterAndQueueAsync(default));
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.SingleAsync()).Status);
        Assert.Empty(await db.LifecycleEvents.ToListAsync());
        Assert.Equal(0, handler.WomReads);
    }

    [Theory]
    [InlineData("802", "[]", "Player,Role,Experience\nMember,officer,45\n", "TEMPLE_MISSING_ACTION_REQUIRED")]
    [InlineData("803", "[\"Member\"]", "username,role\n", "WOM_MISSING_ACTION_REQUIRED")]
    public async Task Valid_empty_roster_still_opens_missing_case(string group, string temple, string wom, string expected)
    {
        await using var db = await SeedAsync();
        using var http = new HttpClient(new RosterHandler(temple, wom));
        var sync = new TrackerSyncService(db, new TempleClient(http, NullLogger<TempleClient>.Instance), Wom(http, group));

        await sync.SyncRosterAndQueueAsync(default);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.MISSING_PENDING_REVIEW, (await db.Players.SingleAsync()).Status);
        Assert.True(await db.LifecycleEvents.AnyAsync(e => e.EventType == expected && e.Status == "OPEN"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task Missing_wom_group_is_not_an_empty_roster(string? group)
    {
        var handler = new RosterHandler("[]", "Player,Role\n");
        using var http = new HttpClient(handler);
        var wom = Wom(http, group);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wom.GetMemberRolesAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wom.GetMemberRoleFreshAsync("Member", default));
        Assert.Equal(0, handler.WomReads);
    }

    [Theory]
    [InlineData("804", HttpStatusCode.OK, "Player,Role\nOther,member\nbroken")]
    [InlineData("805", HttpStatusCode.TooManyRequests, "")]
    [InlineData("806", HttpStatusCode.ServiceUnavailable, "")]
    [InlineData("807", HttpStatusCode.PartialContent, "Player,Role\n")]
    [InlineData("824", HttpStatusCode.OK, "Player,Role,Experience\nOther,member,45\nLast,member")]
    public async Task Unavailable_wom_preserves_temple_discovery_without_reconciling_from_stale_absence(
        string group, HttpStatusCode status, string body)
    {
        await using var db = await SeedAsync();
        var handler = new RosterHandler("[\"Member\", \"New_Player\"]", "Player,Role\nOther,officer\n");
        using var http = new HttpClient(handler);
        var wom = Wom(http, group);
        Assert.Equal("officer", await wom.GetMemberRoleAsync("Other", default));
        await wom.InvalidateCacheAsync(default);
        handler.WomStatus = status;
        handler.WomBody = body;
        var sync = new TrackerSyncService(db, new TempleClient(http, NullLogger<TempleClient>.Instance), wom);

        var error = await Record.ExceptionAsync(() => sync.SyncRosterAndQueueAsync(default));
        Assert.True(error is HttpRequestException or WiseOldManRateLimitException);
        db.ChangeTracker.Clear();
        Assert.Equal(PlayerStatus.ACTIVE, (await db.Players.SingleAsync(p => p.Username == "Member")).Status);
        var discovered = await db.Players.SingleAsync(p => p.Username == "New Player");
        Assert.Equal(PlayerStatus.NEW_PENDING_REVIEW, discovered.Status);
        var discovery = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("NEW_PLAYER", discovery.EventType);
        Assert.Equal(discovered.Id, discovery.PlayerId);

        // Passive display is allowed to fall back. Reconciliation and live confirmation are not.
        Assert.Equal("officer", await wom.GetMemberRoleAsync("Other", default));
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => sync.SyncRosterAndQueueAsync(default));
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => wom.GetMemberRoleFreshAsync("Member", default));
        Assert.Equal(2, handler.WomReads);
    }

    [Theory]
    [InlineData("820", "Player,Role\nTest_Player,officer\nTEST PLAYER,commander")]
    [InlineData("810", "")]
    [InlineData("811", "null")]
    [InlineData("812", "name,rank\nSomeone,officer")]
    [InlineData("813", "username,role\nMember")]
    [InlineData("814", "Player,Role\n__,officer")]
    [InlineData("815", "Player,Role\nMember,  ")]
    [InlineData("816", "Player,Role\n\"Member,officer")]
    [InlineData("817", "Player,Role\nOther,member\nInvalid")]
    [InlineData("825", "Player,Role,Experience\nOther,member")]
    [InlineData("826", "username,role\nOther,member,unexpected")]
    public async Task Bad_wom_csv_cannot_confirm_failed_delete(string group, string csv)
    {
        var handler = new RosterHandler("[]", csv);
        using var http = new HttpClient(handler);
        var result = await Wom(http, group).RemoveMemberAsync("Member", default);

        Assert.False(result.Success);
        Assert.Contains(nameof(HttpRequestException), result.Details);
        Assert.Equal(1, handler.WomReads);
    }

    [Theory]
    [InlineData("818", "username,role\nA_B,unknown-rank\n")]
    [InlineData("827", "Player,Role,Experience,Last updated\nA_B,unknown-rank,\"10,000\",\n")]
    [InlineData("819", "\uFEFF\"Player\",\"Role\",Experience,Last updated\r\n\"A B\",\"unknown-rank\",,\r\n")]
    public async Task Both_wom_headers_keep_members_even_for_unknown_roles(string group, string csv)
    {
        using var http = new HttpClient(new RosterHandler("[]", csv));
        var wom = Wom(http, group);
        Assert.Equal("unknown-rank", await wom.GetMemberRoleFreshAsync("a b", default));
        Assert.False((await wom.RemoveMemberAsync("A_B", default)).Success);
    }

    [Fact]
    public async Task Failure_of_forced_refresh_blocks_reconciliation_even_within_normal_cache_lifetime()
    {
        var handler = new RosterHandler("[]", "Player,Role\nMember,officer\n");
        using var http = new HttpClient(handler);
        var wom = Wom(http, "823");
        Assert.True(await wom.IsMemberForReconciliationAsync("Member", default));
        Assert.False(await wom.IsMemberForReconciliationAsync("Other", default));
        Assert.Equal(1, handler.WomReads);

        handler.WomBody = "<html>error</html>";
        await Assert.ThrowsAsync<HttpRequestException>(() => wom.GetMemberRoleFreshAsync("Member", default));
        Assert.Equal("officer", await wom.GetMemberRoleAsync("Member", default));
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => wom.IsMemberForReconciliationAsync("Member", default));
        Assert.Equal(2, handler.WomReads);
    }

    [Fact]
    public async Task Even_a_well_formed_array_cannot_prove_absence_when_temple_reports_partial_content()
    {
        using var http = new HttpClient(new RosterHandler("[]", "") { TempleStatus = HttpStatusCode.PartialContent });
        var temple = new TempleClient(http, NullLogger<TempleClient>.Instance);
        await Assert.ThrowsAsync<HttpRequestException>(() => temple.GetRosterAsync(default));
    }

    private static async Task<TrackerDbContext> SeedAsync()
    {
        var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Players.Add(new Player { Username = "Member", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        return db;
    }

    private static WiseOldManClient Wom(HttpClient http, string? group) =>
        new(http, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WiseOldMan:GroupId"] = group,
            ["WiseOldMan:VerificationCode"] = "fake"
        }).Build());

    private sealed class RosterHandler(string templeBody, string womBody) : HttpMessageHandler
    {
        public int WomReads { get; private set; }
        public HttpStatusCode TempleStatus { get; init; } = HttpStatusCode.OK;
        public string WomBody { get; set; } = womBody;
        public HttpStatusCode WomStatus { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (request.RequestUri!.AbsolutePath == "/api/groupmembers.php")
                return Task.FromResult(new HttpResponseMessage(TempleStatus) { Content = new StringContent(templeBody) });
            Assert.EndsWith("/csv", request.RequestUri.AbsolutePath);
            WomReads++;
            return Task.FromResult(new HttpResponseMessage(WomStatus) { Content = new StringContent(WomBody) });
        }
    }
}
