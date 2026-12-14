using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;

namespace SwedesClanTracker.Api.Tests;

public sealed partial class PromotionWomRecoveryTests
{
    private const string Attempt = "PROMOTION_WOM_WRITE_ATTEMPT";

    [PostgresFact]
    public async Task Acknowledged_PUT_survives_failed_local_commit_and_a_second_operator_reconciles_without_replay()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var observer = await cluster.OpenAsync();
        await observer.Database.MigrateAsync();
        var id = await SeedAsync(observer);
        var wom = new Wom();
        wom.OnWrite = async () => wom.BeforeWrite = await observer.LifecycleEvents.AsNoTracking().SingleOrDefaultAsync();

        // A deferred trigger lets both the approval and Discord event reach SaveChanges;
        // it is the subsequent transaction commit which rolls back.
        await observer.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_approval() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'synthetic commit failure'; END; $$;
            CREATE CONSTRAINT TRIGGER reject_approval AFTER UPDATE ON "PromotionCandidates"
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_approval();
            """);
        await using (var first = await cluster.OpenAsync())
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => Web(first, wom, "first").Approve(id, default));
            Assert.Equal("P0001", failure.SqlState);
        }
        await observer.Database.ExecuteSqlRawAsync("""DROP TRIGGER reject_approval ON "PromotionCandidates";""");
        Assert.Equal(PromotionStatus.PENDING, (await observer.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal("Brassican", (await observer.Players.SingleAsync()).CurrentRank);

        // A fresh but lagging / externally reverted lower role is not permission to send again.
        await using (var second = await cluster.OpenAsync())
        {
            var result = Assert.IsAssignableFrom<ObjectResult>(await Web(second, wom, "second").Approve(id, default));
            Assert.Equal(1, wom.Writes);
            Assert.Equal(409, result.StatusCode);
            Assert.Contains("verify", Assert.IsType<ProblemDetails>(result.Value).Detail!, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(Attempt, wom.BeforeWrite!.EventType);
        Assert.Equal("OPEN", wom.BeforeWrite.Status);
        Assert.Equal("Unknown", Meta(wom.BeforeWrite).GetProperty("Outcome").GetString());
        var attempt = await observer.LifecycleEvents.AsNoTracking().SingleAsync();
        Assert.Equal(wom.BeforeWrite.Id, attempt.Id);
        Assert.Equal("OPEN", attempt.Status);
        var receipt = Meta(attempt);
        Assert.Equal("Acknowledged", receipt.GetProperty("Outcome").GetString());
        Assert.Equal("first", receipt.GetProperty("HandledBy").GetString());
        Assert.Equal(id, receipt.GetProperty("CandidateId").GetInt32());
        Assert.Equal("Synthetic", receipt.GetProperty("Player").GetString());
        Assert.Equal("Brassican", receipt.GetProperty("OldRank").GetString());
        Assert.Equal("Commander", receipt.GetProperty("RequestedRole").GetString());

        // Another operator might have fixed the role manually. Attribute only the local decision to them.
        wom.Role = "Commander";
        await using (var third = await cluster.OpenAsync())
            Assert.IsType<OkObjectResult>(await Web(third, wom, "second").Approve(id, default));
        Assert.Equal(1, wom.Writes);
        Assert.Equal(3, wom.Reads);
        var rows = await observer.LifecycleEvents.AsNoTracking().ToListAsync();
        var original = Assert.Single(rows, e => e.EventType == Attempt);
        Assert.Equal("DONE", original.Status);
        Assert.Equal(attempt.MetadataJson, original.MetadataJson);
        var accepted = Meta(Assert.Single(rows, e => e.EventType == "WOM_ROLE_UPDATE_APPLIED"));
        Assert.True(accepted.GetProperty("Skipped").GetBoolean());
        Assert.Equal("second", accepted.GetProperty("HandledBy").GetString());
        Assert.Single(rows, e => e.EventType == "PROMOTION_DISCORD_ACTION_APPLIED");
        await using var check = await cluster.OpenAsync();
        Assert.Equal("Commander", (await check.Players.SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.APPROVED, (await check.PromotionCandidates.SingleAsync()).Status);
    }

    [Fact]
    public async Task Unconfirmed_write_cannot_be_replayed_by_bulk_or_as_a_renamed_player()
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        var wom = new Wom { Timeout = true };
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default)).StatusCode);
        db.ChangeTracker.Clear();
        wom.Timeout = false;
        var bulk = Assert.IsType<OkObjectResult>(await Web(db, wom).ApproveAll(default));
        Assert.Equal(1, wom.Writes);
        Assert.Equal(0, JsonSerializer.SerializeToElement(bulk.Value).GetProperty("approved").GetInt32());
        var player = await db.Players.SingleAsync();
        player.Username = "Renamed";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        wom.Role = "Commander";
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default)).StatusCode);
        Assert.Equal(1, wom.Writes);
        var row = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("OPEN", row.Status);
        Assert.Equal("Unknown", Meta(row).GetProperty("Outcome").GetString());
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
    }

    [Fact]
    public async Task Crash_before_dispatch_requires_manual_verification_even_on_a_replacement_with_a_stored_match()
    {
        var options = new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new InterruptDispatch()).Options;
        var wom = new Wom();
        await using var first = new TrackerDbContext(options);
        var id = await SeedAsync(first);
        var crash = await Assert.ThrowsAsync<IOException>(() => Web(first, wom).Approve(id, default));
        Assert.Equal("stopped before dispatch", crash.Message);
        Assert.Equal(0, wom.Writes);
        await using var db = new TrackerDbContext(options);
        var prior = await db.PromotionCandidates.SingleAsync();
        var attempt = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("Unknown", Meta(attempt).GetProperty("Outcome").GetString());
        Assert.Equal(JsonValueKind.Null, Meta(attempt).GetProperty("HttpStatus").ValueKind);
        prior.Status = PromotionStatus.DISMISSED;
        var replacement = new PromotionCandidate
        {
            PlayerId = prior.PlayerId, OldRank = prior.OldRank, NewRank = prior.NewRank, CreatedAt = DateTimeOffset.UtcNow,
            CandidateType = PromotionCandidateType.wom_already_at_new_rank, WomRoleAtEvaluation = "Commander"
        };
        db.Add(replacement);
        await db.SaveChangesAsync();

        foreach (var role in new[] { "Brassican", "General", "Imp", "mEmBeR", null })
        {
            wom.Role = role;
            Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(replacement.Id, default)).StatusCode);
            Assert.Equal("OPEN", attempt.Status);
            Assert.Equal(PromotionStatus.PENDING, replacement.Status);
        }
        wom.Role = "Commander";
        Assert.IsType<OkObjectResult>(await Web(db, wom).Approve(replacement.Id, default));
        Assert.Equal(7, wom.Reads);
        Assert.Equal(0, wom.Writes);
        Assert.Equal("DONE", attempt.Status);
        Assert.Equal("Unknown", Meta(attempt).GetProperty("Outcome").GetString());
        Assert.Equal(id, Meta(attempt).GetProperty("CandidateId").GetInt32());
        Assert.Equal(PromotionStatus.DISMISSED, prior.Status);
        Assert.Equal(PromotionStatus.APPROVED, replacement.Status);
    }

    private sealed class InterruptDispatch : SaveChangesInterceptor
    {
        private bool interrupted;

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (!interrupted && data.Context!.ChangeTracker.Entries<LifecycleEvent>().Any(e => e.Entity.EventType == Attempt))
            {
                interrupted = true;
                throw new IOException("stopped before dispatch");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Definitive_rejection_does_not_block_an_explicit_retry_or_store_the_response_body()
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        var wom = new Wom { Rejected = true };
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default)).StatusCode);
        var attempt = await db.LifecycleEvents.SingleAsync();
        Assert.Equal("DONE", attempt.Status);
        Assert.Equal("Rejected", Meta(attempt).GetProperty("Outcome").GetString());
        Assert.DoesNotContain("private response", attempt.MetadataJson);
        wom.Rejected = false;
        Assert.IsType<OkObjectResult>(await Web(db, wom).Approve(id, default));
        Assert.Equal(2, wom.Reads);
        Assert.Equal(2, wom.Writes);
        Assert.Equal(PromotionStatus.APPROVED, (await db.PromotionCandidates.SingleAsync()).Status);
    }

    [PostgresFact]
    public async Task Changed_eligibility_cannot_write_a_lower_role_after_an_interrupted_higher_promotion()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        await CheckRetargetedApprovalAsync(db, "Brassican");
    }

    [Fact]
    public async Task A_new_stored_match_cannot_bypass_an_unresolved_higher_promotion()
    {
        await using var db = Memory();
        await CheckRetargetedApprovalAsync(db, "Commander");
    }

    private static async Task CheckRetargetedApprovalAsync(TrackerDbContext db, string laterCachedRole)
    {
        var player = new Player { Username = "Retarget", Status = PlayerStatus.ACTIVE };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        var wom = new Wom { Timeout = true, PassiveRole = "Brassican" };
        var sync = new TrackerSyncService(db, new Stats(), wom);
        var tracker = new TrackerController(db, sync);
        async Task<PromotionCandidate> Recalculate(int pets, string target)
        {
            db.ChangeTracker.Clear();
            Assert.IsType<OkResult>(await tracker.SetManualPets(player.Id, new SetManualPetRequest(pets), default));
            await sync.ProcessPlayerAsync(player.Id, default);
            db.ChangeTracker.Clear();
            return await db.PromotionCandidates.SingleAsync(c => c.NewRank == target && c.Status == PromotionStatus.PENDING);
        }

        var higher = await Recalculate(10, "Captain");
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(higher.Id, default)).StatusCode);
        Assert.Equal("Captain", wom.ExternalRole); // fake applied the PUT but lost the reply
        wom.Timeout = false;
        wom.PassiveRole = laterCachedRole;
        var lower = await Recalculate(9, "Commander");
        Assert.Equal(laterCachedRole, lower.WomRoleAtEvaluation);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(lower.Id, default)).StatusCode);
        Assert.Equal(2, wom.Reads);
        Assert.Equal(1, wom.Writes);
        Assert.Equal("Captain", wom.ExternalRole);
        Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        var original = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.EventType == Attempt);
        Assert.Equal("OPEN", original.Status);
        Assert.Equal("Captain", Meta(original).GetProperty("RequestedRole").GetString());
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType == "PROMOTION_DISCORD_ACTION_APPLIED"));

        // The external role finally becomes visible. It is not proof of eligibility.
        wom.Role = "Captain";
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(lower.Id, default)).StatusCode);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(higher.Id, default)).StatusCode);
        await Recalculate(10, "Captain");
        Assert.IsType<OkObjectResult>(await Web(db, wom).Approve(higher.Id, default));
        Assert.Equal(1, wom.Writes);
        Assert.Equal("Captain", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        var reconciled = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == original.Id);
        Assert.Equal("DONE", reconciled.Status);
        Assert.Equal(original.MetadataJson, reconciled.MetadataJson);
    }

    [Fact]
    public async Task A_strictly_higher_promotion_requires_a_fresh_role_at_least_as_high_as_the_open_attempt()
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        var wom = new Wom { Timeout = true, PassiveRole = "Brassican" };
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom, "first").Approve(id, default)).StatusCode);
        var original = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        var player = await db.Players.SingleAsync();
        player.ManualPetOverride = 10;
        await db.SaveChangesAsync();
        await new TrackerSyncService(db, new Stats(), wom).ProcessPlayerAsync(player.Id, default);
        var next = await db.PromotionCandidates.SingleAsync(c => c.NewRank == "Captain");
        wom.Timeout = false;
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom, "next").Approve(next.Id, default)).StatusCode);
        Assert.Equal(1, wom.Writes);
        wom.Role = "Commander";
        var ok = Assert.IsType<OkObjectResult>(await Web(db, wom, "next").Approve(next.Id, default));
        Assert.Equal("Captain", JsonSerializer.SerializeToElement(ok.Value).GetProperty("UpdatedRole").GetString());
        Assert.Equal(2, wom.Writes);
        Assert.Equal(3, wom.Reads);
        var unresolved = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == original.Id);
        Assert.Equal("OPEN", unresolved.Status);
        Assert.Equal(original.MetadataJson, unresolved.MetadataJson);
        var applied = Meta(await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.EventType == "WOM_ROLE_UPDATE_APPLIED"));
        Assert.Equal("next", applied.GetProperty("HandledBy").GetString());
        Assert.Equal("Commander", applied.GetProperty("PreviousWomRole").GetString());
        Assert.False(applied.GetProperty("Skipped").GetBoolean());

        // The old hold can be closed explicitly without recreating that
        // proposal, lowering the rank or attributing either external write.
        wom.Role = "Captain";
        var recovery = new PromotionWomRecovery(db, wom);
        var review = Assert.Single(await recovery.ListAsync(default));
        Assert.Equal(original.Id, review.AttemptId);
        Assert.True((await recovery.ReconcileAsync(original.Id, review.ReviewVersion!, "reviewer", default)).Reconciled);
        Assert.Equal(2, wom.Writes);
        Assert.Equal("Captain", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        Assert.Empty(await recovery.ListAsync(default));
        Assert.Equal(original.MetadataJson, (await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.Id == original.Id)).MetadataJson);
    }

    [Fact]
    public async Task Verifying_an_interrupted_write_never_upgrades_a_database_only_card_to_an_external_write()
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        var wom = new Wom { Timeout = true, PassiveRole = "Captain" };
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom, "first").Approve(id, default)).StatusCode);
        var original = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        var player = await db.Players.SingleAsync();
        player.ManualPetOverride = 10;
        await db.SaveChangesAsync();
        await new TrackerSyncService(db, new Stats(), wom).ProcessPlayerAsync(player.Id, default);
        db.ChangeTracker.Clear();
        var next = await db.PromotionCandidates.SingleAsync(c => c.NewRank == "Captain");
        Assert.Equal(PromotionCandidateType.wom_already_at_new_rank, next.CandidateType);

        // A fresh Commander satisfies the earlier attempt, but the operator
        // was only offered a database update, not permission to change WOM.
        wom.Timeout = false;
        wom.Role = "Commander";
        var result = Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom, "next").Approve(next.Id, default));
        Assert.Equal(409, result.StatusCode);
        Assert.Contains("database only", Assert.IsType<ProblemDetails>(result.Value).Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, wom.Reads);
        Assert.Equal(1, wom.Writes);
        Assert.Equal("Commander", wom.ExternalRole);
        Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.AsNoTracking().SingleAsync(c => c.Id == next.Id)).Status);
        var unresolved = await db.LifecycleEvents.AsNoTracking().SingleAsync(e => e.EventType == Attempt);
        Assert.Equal("OPEN", unresolved.Status);
        Assert.Equal(original.MetadataJson, unresolved.MetadataJson);
        Assert.False(await db.LifecycleEvents.AnyAsync(e => e.EventType == "WOM_ROLE_UPDATE_APPLIED"));

        wom.Role = "Captain";
        Assert.IsType<OkObjectResult>(await Web(db, wom, "next").Approve(next.Id, default));
        Assert.Equal(1, wom.Writes);
        Assert.Equal("Captain", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        Assert.True(Meta(await db.LifecycleEvents.SingleAsync(e => e.EventType == "WOM_ROLE_UPDATE_APPLIED"))
            .GetProperty("Skipped").GetBoolean());
    }

    [Fact]
    public async Task Contradictory_success_leaves_a_durable_unknown_attempt_and_blocks_lagging_replay()
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        var wom = new Wom { ReportedRole = "Imp" };
        var first = Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default));
        Assert.Equal(409, first.StatusCode);
        db.ChangeTracker.Clear();
        var attempt = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        Assert.Equal(Attempt, attempt.EventType);
        Assert.Equal("OPEN", attempt.Status);
        Assert.Equal("Unknown", Meta(attempt).GetProperty("Outcome").GetString());
        Assert.Equal(200, Meta(attempt).GetProperty("HttpStatus").GetInt32());
        foreach (var role in new[] { "Brassican", "Member", "Imp" })
        {
            wom.Role = role;
            Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default)).StatusCode);
        }
        Assert.Equal(1, wom.Writes);
        Assert.Equal("Brassican", (await db.Players.AsNoTracking().SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData("synthetic_one")]
    [InlineData("synthetic-one")]
    [InlineData("synthetic\u00a0one")]
    public async Task An_ambiguous_tracker_identity_cannot_make_a_first_WOM_write(string alias)
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        (await db.Players.SingleAsync()).Username = "Synthetic One";
        db.Players.Add(new Player { Username = alias, Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var wom = new Wom();
        var result = Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default));
        Assert.Equal(409, result.StatusCode);
        Assert.Equal(0, wom.Writes);
        Assert.Empty(await db.LifecycleEvents.ToArrayAsync());
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
    }

    [Fact]
    public async Task An_exact_roster_match_cannot_reconcile_two_players_with_the_same_WOM_name()
    {
        await using var db = Memory();
        var id = await SeedAsync(db);
        var wom = new Wom { Timeout = true };
        Assert.Equal(503, Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default)).StatusCode);
        db.Players.Add(new Player { Username = "synthetic", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        wom.Role = "Commander";
        var result = Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default));
        Assert.Equal(409, result.StatusCode);
        Assert.Equal(1, wom.Writes);
        Assert.Equal("OPEN", (await db.LifecycleEvents.SingleAsync()).Status);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.SingleAsync()).Status);
    }

    private sealed class Stats : ITempleClient
    {
        public Task<PlayerStatsDto?> GetPlayerStatsAsync(string username, CancellationToken ct) =>
            Task.FromResult<PlayerStatsDto?>(new(2200, 0, 0, 0));
        public Task<int?> GetPetsAsync(string username, CancellationToken ct) => Task.FromResult<int?>(0);
        public Task<IReadOnlyList<string>> GetRosterAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private static TrackerDbContext Memory() => new(new DbContextOptionsBuilder<TrackerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static JsonElement Meta(LifecycleEvent row) => JsonSerializer.Deserialize<JsonElement>(row.MetadataJson);

    private static async Task<int> SeedAsync(TrackerDbContext db, string name = "Synthetic")
    {
        var player = new Player { Username = name, Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander", CreatedAt = DateTimeOffset.UtcNow,
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican"
        };
        db.Add(candidate);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return candidate.Id;
    }

    private static PromotionsController Web(TrackerDbContext db, Wom wom, string actor = "admin") =>
        new(db, new PromotionApprovalService(db, wom))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, actor)], "test"))
                }
            }
        };

    private sealed class Wom : IWiseOldManClient
    {
        public int Writes;
        public int Reads;
        public string? Role = "Brassican";
        public string? PassiveRole;
        public string? ExternalRole;
        public string? ReportedRole;
        public bool Timeout;
        public bool Rejected;
        public Func<string, Task>? OnRead;
        public Func<Task>? OnWrite;
        public LifecycleEvent? BeforeWrite;

        public async Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            Reads++;
            if (OnRead is not null) await OnRead(username);
            return Role;
        }

        public async Task<WomRoleUpdateResult> UpdateMemberRoleAsync(
            string username, string role, CancellationToken ct, bool invalidateCache = true)
        {
            Writes++;
            if (OnWrite is not null) await OnWrite();
            if (Rejected) return new(false, 403, "private response", null, null, null);
            ExternalRole = role;
            return Timeout ? new(false, 0, "private response", null, null, null) : new(true, 200, "ok", ReportedRole ?? role, 42, username);
        }

        public Task<string?> GetMemberRoleAsync(string u, CancellationToken ct) =>
            PassiveRole is null ? throw new NotSupportedException() : Task.FromResult<string?>(PassiveRole);
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsImpAccountAsync(string u, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string Details)> RemoveMemberAsync(string u, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateCacheAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
