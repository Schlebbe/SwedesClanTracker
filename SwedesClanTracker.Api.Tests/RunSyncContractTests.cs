using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class RunSyncContractTests
{
    [Fact]
    public async Task Run_once_reports_planned_count_without_dispatching_or_refreshing_players()
    {
        await using var db = CreateContext();
        db.Players.Add(new Player { Username = "Existing", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        var clients = new Rosters();
        var controller = new TrackerController(db, new TrackerSyncService(db, clients, clients));

        var response = Assert.IsType<OkObjectResult>(await controller.RunSync(default));

        var field = Assert.Single(JsonSerializer.SerializeToElement(response.Value).EnumerateObject());
        Assert.Equal("queued", field.Name);
        Assert.Equal(2, field.Value.GetInt32());
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Players.CountAsync());
        Assert.Contains(await db.LifecycleEvents.ToListAsync(), e => e.EventType == "NEW_PLAYER");
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType == "PRIORITY_UPDATE_REQUEST"));
        Assert.False(await db.Players.AnyAsync(p => p.LastSynced != null));
    }

    [Fact]
    public async Task Failed_WOM_lookup_does_not_return_a_successful_count_or_undo_discovery()
    {
        await using var db = CreateContext();
        var clients = new Rosters(unavailable: true);
        var controller = new TrackerController(db, new TrackerSyncService(db, clients, clients));

        await Assert.ThrowsAsync<HttpRequestException>(() => controller.RunSync(default));

        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Players.CountAsync());
        Assert.Equal(2, await db.LifecycleEvents.CountAsync(e => e.EventType == "NEW_PLAYER"));
    }

    private static TrackerDbContext CreateContext() => new(new DbContextOptionsBuilder<TrackerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    // Reject unexpected per-player fetches or provider mutations.
    internal sealed class Rosters(bool unavailable = false) : ITempleClient, IWiseOldManClient
    {
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["Existing", "Discovered"]);

        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) =>
            unavailable ? throw new HttpRequestException("WOM offline") :
                Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
                {
                    ["Existing"] = "Brassican", ["Discovered"] = "Brassican"
                });

        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public string? FreshRole { get; set; }
        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct) =>
            FreshRole is not null && username == "Existing" ? Task.FromResult<string?>(FreshRole) : throw new NotSupportedException();
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true) => throw new NotSupportedException();
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateCacheAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
