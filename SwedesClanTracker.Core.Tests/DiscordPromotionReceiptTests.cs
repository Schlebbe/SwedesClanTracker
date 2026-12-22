using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Core;
using SwedesClanTracker.Core.Tests.Postgres;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed partial class DiscordMissingActionBehaviorTests
{
    [Theory]
    [InlineData(0, 321)]
    [InlineData(900, 777)]
    public async Task Promotion_receipt_requires_an_acknowledged_message_in_the_target_channel(int messageId, int channelId)
    {
        await using var db = CreateDbContext();
        db.Add(new PromotionCandidate
        {
            Player = new Player { Username = "Fresh", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" },
            OldRank = "Brassican", NewRank = "Commander", Reason = "2200 total"
        });
        await db.SaveChangesAsync();
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321, (ulong)messageId);
        ((FakeUserMessageProxy)state.Message!).Channel = CreateFakeMessageChannel(new FakeMessageState(), (ulong)channelId, (ulong)messageId);
        await using var provider = BuildProvider(db, new FakeWiseOldManClient());
        using var worker = CreateWorker(provider, new RecordingHttpClientFactory(), new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = _ => Task.FromResult<object?>(channel)
        });
        SetWorkerDiscordState(worker, 321);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InvokePrivateAsync(worker, "PostPendingPromotionCandidates", CancellationToken.None));
        Assert.Equal(1, state.SendCalls);
        var lease = await db.LifecycleEvents.AsNoTracking().SingleAsync();
        Assert.Equal("DISCORD_POST_LEASE", lease.EventType);
        Assert.Equal("OPEN", lease.Status);
    }

    [PostgresFact]
    public Task Promotion_receipt_survives_one_serialization_abort_without_resending() =>
        CheckPromotionReceiptAsync("recover");

    [PostgresFact]
    public Task Promotion_receipt_after_deadlock_retires_the_delivery_if_ownership_moved() =>
        CheckPromotionReceiptAsync("transfer");

    [PostgresFact]
    public Task Promotion_receipt_does_not_replay_an_unknown_transaction_outcome() =>
        CheckPromotionReceiptAsync("unknown");

    [PostgresFact]
    public Task Promotion_receipt_does_not_retry_a_second_abort() =>
        CheckPromotionReceiptAsync("repeat");

    [PostgresFact]
    public Task Promotion_receipt_cannot_reuse_a_closed_lease() =>
        CheckPromotionReceiptAsync("closed");

    [PostgresFact]
    public Task Promotion_receipt_cannot_consume_a_different_owners_lease() =>
        CheckPromotionReceiptAsync("other-lease");

    private static async Task CheckPromotionReceiptAsync(string scenario)
    {
        await using var cluster = new DisposablePostgres();
        await cluster.StartAsync();
        await using var writer = await cluster.OpenAsync();
        await writer.Database.MigrateAsync();
        var player = new Player { Username = "Fresh", Status = PlayerStatus.ACTIVE, EligibleRank = "Commander" };
        player.Snapshots.Add(new PlayerSnapshot { TotalLevel = 2200, Timestamp = DateTimeOffset.UtcNow });
        var candidate = new PromotionCandidate
        {
            Player = player, OldRank = "Brassican", NewRank = "Commander", CreatedAt = DateTimeOffset.UtcNow,
            Reason = "2200 total", WomRoleAtEvaluation = "Commander",
            CandidateType = PromotionCandidateType.wom_already_at_new_rank
        };
        var other = new Player { Username = "Other", Status = PlayerStatus.ACTIVE };
        writer.AddRange(candidate, other);
        await writer.SaveChangesAsync();

        // Fail real receipt SQL in the private cluster. Sequence increments survive
        // rollback, so the count detects an extra write even when no event survives.
        await writer.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE receipt_attempt;
            CREATE FUNCTION abort_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('receipt_attempt') <= TG_ARGV[1]::integer THEN
                    RAISE EXCEPTION 'synthetic receipt failure' USING ERRCODE = TG_ARGV[0];
                END IF;
                RETURN NEW;
            END $$;
            """);
        var trigger = scenario switch
        {
            "unknown" => "('08007', '1')",
            "repeat" => "('40P01', '2')",
            "transfer" => "('40P01', '1')",
            _ => "('40001', '1')"
        };
        var sql = """
            CREATE TRIGGER abort_delivery AFTER INSERT ON "LifecycleEvents"
            FOR EACH ROW WHEN (NEW."EventType" IN ('PROMOTION_DISCORD_POSTED', 'PROMOTION_DISCORD_DELETE_SCHEDULED'))
            EXECUTE FUNCTION abort_receipt
            """ + trigger;
        await writer.Database.ExecuteSqlRawAsync(sql);

        await using var first = await cluster.OpenAsync();
        await using var retry = await cluster.OpenAsync();
        await using var next = await cluster.OpenAsync();
        var scopes = new Queue<TrackerDbContext>([first, retry, next]);
        var state = new FakeMessageState();
        var channel = CreateFakeMessageChannel(state, 321, 900);
        var responses = new List<string>();
        var http = new RecordingHttpClientFactory();
        await using var provider = new ServiceCollection()
            .AddScoped(_ =>
            {
                var db = scopes.Dequeue();
                if (db == retry && scenario is "transfer" or "closed" or "other-lease")
                {
                    // A second transaction can change the case after the aborted
                    // transaction releases its locks, before the retry takes them.
                    var lease = writer.LifecycleEvents.Single(x => x.EventType == "DISCORD_POST_LEASE");
                    if (scenario == "transfer") candidate.Player = other;
                    if (scenario == "closed") lease.Status = "DONE";
                    else lease.PlayerId = other.Id;
                    writer.SaveChanges();
                }
                return db;
            })
            .AddScoped<IPromotionApprovalService>(s =>
                new PromotionApprovalService(s.GetRequiredService<TrackerDbContext>(), new FakeWiseOldManClient()))
            .BuildServiceProvider();
        using var worker = CreateWorker(provider, http, new DiscordPromotionBotWorkerTestHooks
        {
            ResolveMessageChannelAsync = id => Task.FromResult(id == 321 ? channel : null),
            RespondToComponentAsync = (_, text, _) => { responses.Add(text); return Task.CompletedTask; },
            UpdateComponentMessageAsync = (_, _) => throw new InvalidOperationException("Unexpected Discord edit")
        });
        SetWorkerDiscordState(worker, 321);
        Task Post() => InvokePrivateAsync(worker, "PostPendingPromotionCandidates", CancellationToken.None);
        if (scenario is "unknown" or "repeat")
        {
            var failure = await Record.ExceptionAsync(Post);
            var postgres = Assert.IsType<Npgsql.PostgresException>(failure?.GetBaseException());
            Assert.Equal(scenario == "unknown" ? "08007" : "40P01", postgres.SqlState);
        }
        else if (scenario is "closed" or "other-lease") await Assert.ThrowsAsync<InvalidOperationException>(Post);
        else await Post();

        var attempts = await writer.Database.SqlQueryRaw<long>("SELECT last_value AS \"Value\" FROM receipt_attempt").SingleAsync();
        Assert.Equal(scenario is "unknown" or "closed" or "other-lease" ? 1 : 2, attempts);
        var events = await writer.LifecycleEvents.AsNoTracking().ToListAsync();
        var savedLease = Assert.Single(events, e => e.EventType == "DISCORD_POST_LEASE");
        Assert.Equal(scenario is "unknown" or "repeat" or "other-lease" ? "OPEN" : "DONE", savedLease.Status);
        Assert.Equal(scenario is "other-lease" or "transfer" ? other.Id : player.Id, savedLease.PlayerId);
        Assert.Equal(1, state.SendCalls);
        if (scenario is "recover" or "transfer")
        {
            var receipt = Assert.Single(events, e => e.Id != savedLease.Id);
            Assert.Equal(scenario == "recover" ? "PROMOTION_DISCORD_POSTED" : "PROMOTION_DISCORD_DELETE_SCHEDULED", receipt.EventType);
            Assert.Equal(candidate.PlayerId, receipt.PlayerId);
            Assert.Equal(321UL, ExtractMetadataUlong(receipt.MetadataJson, "ChannelId"));
            Assert.Equal(900UL, ExtractMetadataUlong(receipt.MetadataJson, "DiscordMessageId"));
            if (scenario == "recover")
            {
                Assert.Equal((ulong)candidate.Id, ExtractMetadataUlong(receipt.MetadataJson, "CandidateId"));
                await Post();
                Assert.Equal(1, state.SendCalls);
                Assert.Equal(1, state.GetCalls);
            }
            else Assert.Contains("stale-promotion-delivery", receipt.MetadataJson);
        }
        else Assert.Single(events);
        if (scenario != "recover")
        {
            var button = Assert.Single(ReadMessageButtons(state.Message!), x => x.CustomId.StartsWith("promo:approve:"));
            await InvokeHandlerAsync(worker, "ProcessButtonActionAsync", CreateComponent(), button.CustomId.Split(':'));
            Assert.Equal(ReviewCases.Stale, Assert.Single(responses));
        }
        Assert.Equal(PromotionStatus.PENDING, (await writer.PromotionCandidates.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(0, http.RequestCount);
    }
}
