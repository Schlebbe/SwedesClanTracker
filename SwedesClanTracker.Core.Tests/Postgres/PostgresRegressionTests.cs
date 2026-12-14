using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SwedesClanTracker.Core.Tests.Postgres;

public class PostgresRegressionTests
{
    [PostgresFact]
    public async Task Migrations_preserve_legacy_promotions_and_can_run_again()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        const string initial = "20260525213832_InitialPostgres";
        const string classification = "20261028130000_AddPromotionCandidateWomClassification";
        await db.Database.MigrateAsync(initial);
        Assert.Equal([initial], await db.Database.GetAppliedMigrationsAsync());
        // The current EF model already expects both new columns; reproduce the old row in SQL.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Players" ("Id", "Username", "CurrentRank", "EligibleRank", "Status", "LastSeen", "StoredPetCount")
                VALUES (1, 'Legacy', 'Brassican', 'Commander', 0, now(), 0);
            INSERT INTO "PromotionCandidates" ("PlayerId", "OldRank", "NewRank", "Reason", "Status", "CreatedAt")
                VALUES (1, 'Brassican', 'Commander', 'legacy', 0, now());
            """);

        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();
        await using var check = await cluster.OpenAsync();
        var applied = (await check.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.Contains(initial, applied);
        Assert.Contains(classification, applied);
        Assert.Empty(await check.Database.GetPendingMigrationsAsync());
        Assert.False(check.Database.HasPendingModelChanges());
        var candidate = await check.PromotionCandidates.Include(c => c.Player).SingleAsync();
        Assert.Equal("Legacy", candidate.Player.Username);
        Assert.Equal("Commander", candidate.NewRank);
        Assert.Equal(PromotionStatus.PENDING, candidate.Status);
        Assert.Equal(PromotionCandidateType.unknown_wom_role, candidate.CandidateType);
        Assert.Null(candidate.WomRoleAtEvaluation);
    }

    [PostgresFact]
    public async Task Competing_approvals_wait_for_the_first_decision_and_issue_one_WOM_write()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var first = await cluster.OpenAsync();
        await first.Database.MigrateAsync();
        var player = new Player
        {
            Username = "Candidate", CurrentRank = "Brassican", EligibleRank = "Commander",
            Status = PlayerStatus.ACTIVE, LastSeen = DateTimeOffset.UtcNow
        };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander",
            CandidateType = PromotionCandidateType.needs_wom_rank_update, WomRoleAtEvaluation = "Brassican",
            CreatedAt = DateTimeOffset.UtcNow
        };
        first.Add(candidate);
        await first.SaveChangesAsync();

        await using var second = await cluster.OpenAsync();
        var stale = await second.PromotionCandidates.Include(c => c.Player).SingleAsync();
        await using var observer = await cluster.OpenAsync();
        var firstPid = ((NpgsqlConnection)first.Database.GetDbConnection()).ProcessID;
        var secondPid = ((NpgsqlConnection)second.Database.GetDbConnection()).ProcessID;
        Assert.NotEqual(firstPid, secondPid);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var wom = new PausedWom();
        var a = new PromotionApprovalService(first, wom).ApproveAsync(
            candidate, player, "first", "test", timeout.Token);
        Task<PromotionApprovalResult>? b = null;
        try
        {
            await wom.Entered.Task.WaitAsync(timeout.Token);
            b = new PromotionApprovalService(second, wom).ApproveAsync(
                stale, stale.Player, "second", "test", timeout.Token);
            // Do not infer lock contention from scheduling, a sleep, or a stale tracked entity.
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!await observer.Database.SqlQuery<bool>(
                       $"SELECT {firstPid} = ANY(pg_blocking_pids({secondPid})) AS \"Value\"").SingleAsync(wait.Token))
            {
                Assert.False(b.IsCompleted, "The competing decision did not wait for the first approval.");
                await Task.Delay(25, wait.Token);
            }
        }
        finally
        {
            wom.Release.TrySetResult();
            if (b == null) await a;
            else await Task.WhenAll(a, b);
        }

        Assert.True((await a).Approved);
        Assert.False((await b).Approved);
        Assert.Equal(1, wom.Reads);
        Assert.Equal(1, wom.Writes);
        await using var check = await cluster.OpenAsync();
        Assert.Equal("Commander", (await check.Players.SingleAsync()).CurrentRank);
        Assert.Equal(PromotionStatus.APPROVED, (await check.PromotionCandidates.SingleAsync()).Status);
        var applied = await check.LifecycleEvents.SingleAsync();
        Assert.Equal("WOM_ROLE_UPDATE_APPLIED", applied.EventType);
        Assert.Equal("DONE", applied.Status);
    }

    private sealed class PausedWom : IWiseOldManClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;
        public int Writes;

        public Task<string?> GetMemberRoleFreshAsync(string username, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult<string?>("Brassican");
        }

        public async Task<WomRoleUpdateResult> UpdateMemberRoleAsync(
            string username, string role, CancellationToken ct, bool invalidateCache = true)
        {
            Interlocked.Increment(ref Writes);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new WomRoleUpdateResult(true, 200, "ok", role, null, username);
        }

        public Task<string?> GetMemberRoleAsync(string u, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsImpAccountAsync(string u, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string Details)> RemoveMemberAsync(string u, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateCacheAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
