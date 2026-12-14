using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;

namespace SwedesClanTracker.Api.Tests;

public sealed partial class PromotionWomRecoveryTests
{
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("wrapped-after")]
    public async Task Journal_deadline_returns_503_and_cannot_poison_a_later_approval(string stage)
    {
        var options = JournalOptions(stage);
        var wom = new Wom();
        await using var db = new TrackerDbContext(options);
        var id = await SeedAsync(db);
        var failure = Assert.IsAssignableFrom<ObjectResult>(await Web(db, wom).Approve(id, default));
        Assert.Equal(503, failure.StatusCode);
        var detail = Assert.IsType<ProblemDetails>(failure.Value).Detail!;
        Assert.Contains("timed out", detail);
        Assert.Contains("No update was sent", detail);
        Assert.Equal(0, wom.Writes);
        await using var retry = new TrackerDbContext(options);
        Assert.Equal(PromotionStatus.PENDING, (await retry.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal("Brassican", (await retry.Players.SingleAsync()).CurrentRank);
        var rows = await retry.LifecycleEvents.AsNoTracking().ToListAsync();
        if (stage == "before") Assert.Empty(rows);
        else
        {
            var row = Assert.Single(rows);
            Assert.Equal(Attempt, row.EventType);
            Assert.Equal("DONE", row.Status);
            Assert.Equal("NotSent", Meta(row).GetProperty("Outcome").GetString());
        }
        Assert.IsType<OkObjectResult>(await Web(retry, wom).Approve(id, default));
        Assert.Equal(1, wom.Writes);
    }

    [Fact]
    public async Task Approve_all_continues_after_an_ambiguous_intent_commit_without_approving_that_card()
    {
        await using var db = new TrackerDbContext(JournalOptions("wrapped-after"));
        var first = await SeedAsync(db);
        var second = await SeedAsync(db, "Other");
        var wom = new Wom();
        var result = Assert.IsType<OkObjectResult>(await Web(db, wom).ApproveAll(default));
        var payload = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(1, payload.GetProperty("approved").GetInt32());
        var updates = payload.GetProperty("womUpdates").EnumerateArray().ToArray();
        Assert.Equal(2, updates.Length);
        Assert.Equal(first, updates[0].GetProperty("Id").GetInt32());
        Assert.False(updates[0].GetProperty("Success").GetBoolean());
        Assert.True(updates[0].GetProperty("Retryable").GetBoolean());
        Assert.Equal(second, updates[1].GetProperty("Id").GetInt32());
        Assert.True(updates[1].GetProperty("Success").GetBoolean());
        Assert.Equal(1, wom.Writes);
        Assert.Equal(PromotionStatus.PENDING, (await db.PromotionCandidates.AsNoTracking().SingleAsync(c => c.Id == first)).Status);
        Assert.Single(await db.LifecycleEvents.Where(e => e.EventType == "PROMOTION_DISCORD_ACTION_APPLIED").ToArrayAsync());
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("caller-after-send")]
    public async Task Real_request_cancellation_propagates_and_only_a_known_non_send_can_close(string stage)
    {
        using var request = new CancellationTokenSource();
        var options = JournalOptions(stage, request);
        var wom = new Wom();
        if (stage == "caller-after-send")
            wom.OnWrite = () => { request.Cancel(); return Task.CompletedTask; };
        await using var db = new TrackerDbContext(options);
        var id = await SeedAsync(db);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Web(db, wom).Approve(id, request.Token));
        await using var reopened = new TrackerDbContext(options);
        var row = await reopened.LifecycleEvents.SingleAsync();
        Assert.Equal(Attempt, row.EventType);
        Assert.Equal("caller" == stage ? "DONE" : "OPEN", row.Status);
        Assert.Equal("caller" == stage ? "NotSent" : "Acknowledged", Meta(row).GetProperty("Outcome").GetString());
        Assert.Equal("caller" == stage ? 0 : 1, wom.Writes);
        Assert.Equal(PromotionStatus.PENDING, (await reopened.PromotionCandidates.SingleAsync()).Status);
        Assert.Equal("Brassican", (await reopened.Players.SingleAsync()).CurrentRank);
    }

    [Theory]
    [InlineData("dispatch")]
    [InlineData("record")]
    [InlineData("cleanup")]
    public async Task Possible_dispatch_or_inconclusive_cleanup_keeps_the_unknown_hold_after_restart(string stage)
    {
        var options = JournalOptions(stage);
        var wom = new Wom();
        if (stage == "dispatch") wom.OnWrite = () => throw new TaskCanceledException();
        await using var first = new TrackerDbContext(options);
        var id = await SeedAsync(first);
        var failure = Assert.IsAssignableFrom<ObjectResult>(await Web(first, wom).Approve(id, default));
        Assert.Equal(503, failure.StatusCode);
        if (stage != "cleanup") Assert.Contains("may have changed", Assert.IsType<ProblemDetails>(failure.Value).Detail);
        await using var retry = new TrackerDbContext(options);
        var attempt = await retry.LifecycleEvents.SingleAsync();
        Assert.Equal("OPEN", attempt.Status);
        Assert.Equal("Unknown", Meta(attempt).GetProperty("Outcome").GetString());
        wom.OnWrite = null;
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await Web(retry, wom).Approve(id, default)).StatusCode);
        Assert.Equal(stage == "cleanup" ? 0 : 1, wom.Writes);
        Assert.Equal("Brassican", (await retry.Players.SingleAsync()).CurrentRank);
    }

    [PostgresFact]
    public async Task Actual_journal_insert_crossing_the_approval_deadline_does_not_abort_bulk()
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var db = await cluster.OpenAsync();
        await db.Database.MigrateAsync();
        await SeedAsync(db);
        await SeedAsync(db, "Other");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE journal_inserts;
            CREATE FUNCTION delay_initial_journal() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('journal_inserts') = 1 THEN PERFORM pg_sleep(20); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER slow_intent BEFORE INSERT ON "LifecycleEvents"
            FOR EACH ROW WHEN (NEW."EventType" = 'PROMOTION_WOM_WRITE_ATTEMPT')
            EXECUTE FUNCTION delay_initial_journal();
            """);
        var wom = new Wom();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var result = Assert.IsType<OkObjectResult>(await Web(db, wom).ApproveAll(deadline.Token));
        var payload = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(1, payload.GetProperty("approved").GetInt32());
        var updates = payload.GetProperty("womUpdates").EnumerateArray().ToArray();
        Assert.True(updates[0].GetProperty("Retryable").GetBoolean());
        Assert.Contains("timed out", updates[0].GetProperty("Details").GetString());
        Assert.True(updates[1].GetProperty("Success").GetBoolean());
        await using var observer = await cluster.OpenAsync();
        Assert.Equal(1, wom.Writes);
        Assert.Equal(1, await observer.PromotionCandidates.CountAsync(c => c.Status == PromotionStatus.PENDING));
        Assert.False(await observer.LifecycleEvents.AnyAsync(e => e.EventType == Attempt));
        Assert.Equal(1, await observer.LifecycleEvents.CountAsync(e => e.EventType == "WOM_ROLE_UPDATE_APPLIED"));
    }

    private static DbContextOptions<TrackerDbContext> JournalOptions(string stage, CancellationTokenSource? caller = null) =>
        new DbContextOptionsBuilder<TrackerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new JournalFault(stage, caller)).Options;

    private sealed class JournalFault(string stage, CancellationTokenSource? caller) : SaveChangesInterceptor
    {
        private bool triggered;
        private static bool IsIntent(LifecycleEvent e) => e.EventType == Attempt && e.Status == "OPEN" &&
            Meta(e).GetProperty("Outcome").GetString() == "Unknown";

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var e in eventData.Context!.ChangeTracker.Entries<LifecycleEvent>())
            {
                if (e.Entity.EventType != Attempt) continue;
                if (stage == "cleanup" && triggered && e.Entity.Status == "DONE") throw new TimeoutException();
                if (triggered) break;
                if (stage == "before" && e.State == EntityState.Added && IsIntent(e.Entity) ||
                    stage == "record" && e.State == EntityState.Modified)
                {
                    triggered = true;
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (!triggered && stage is "after" or "wrapped-after" or "caller" or "cleanup" &&
                data.Context!.ChangeTracker.Entries<LifecycleEvent>().Any(e => IsIntent(e.Entity)))
            {
                triggered = true;
                caller?.Cancel();
                if (stage == "wrapped-after")
                    throw new DbUpdateException("private db details", new NpgsqlException("private cause", new TimeoutException()));
                throw new OperationCanceledException(cancellationToken);
            }
            return ValueTask.FromResult(result);
        }
    }
}
