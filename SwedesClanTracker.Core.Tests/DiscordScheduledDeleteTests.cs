using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public class DiscordScheduledDeleteTests : IAsyncDisposable
{
    private const string Followup = "DISCORD_INTERACTION_FOLLOWUP_DELETE_SCHEDULED";
    private const string Original = "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED";
    private const string Channel = "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED";
    private const string Sentinel = "synthetic-queue-marker";
    private readonly Clock _clock = new();
    private readonly ServiceProvider _services;
    private readonly DiscordPromotionBotWorker _worker;
    private readonly RecordingHandler _http = new();
    private readonly CapturingLogger _logs = new();
    private const ulong FixtureGuildId = 555;
    private readonly DiscordSocketClient _client = DiscordRankAuditPrivacyTests.CreateOfflineClient();
    private readonly FakeChannel _channel = (FakeChannel)DispatchProxy.Create<ITextChannel, FakeChannel>();

    public DiscordScheduledDeleteTests()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
            .AddDbContext<TrackerDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddDiscordInteractionCleanupClient().ConfigurePrimaryHttpMessageHandler(() => _http);
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        db.Players.Add(new Player { Id = 1, Username = "Fixture", Status = PlayerStatus.MISSING_PENDING_REVIEW });
        db.SaveChanges();

        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        _worker = new DiscordPromotionBotWorker(
            scopes, new ConfigurationBuilder().Build(), new FixtureClientFactory(_services.GetRequiredService<IHttpClientFactory>()),
            new TempleRosterCache(), new PlayerUpdateQueue(),
            new AppStatusReporter(scopes, NullLogger<AppStatusReporter>.Instance),
            _services.GetRequiredService<ILogger<DiscordPromotionBotWorker>>(),
            new DiscordPromotionBotWorkerTestHooks
            {
                ResolveMessageChannelAsync = id => Task.FromResult<object?>(id == 123 ? _channel : null)
            }, _clock);
        SetField(_worker, "_client", _client);
        SetField(_worker, "_options", new DiscordBotOptions { ChannelId = 123, GuildId = FixtureGuildId });
    }

    [Fact]
    public async Task Component_producer_to_maintenance_cycle_deletes_the_followup_by_its_id()
    {
        await ScheduleFollowupAsync();
        var row = Assert.Single(await ReadAsync());
        Assert.Equal(Followup, row.EventType);
        Assert.DoesNotContain("ChannelId", row.MetadataJson);
        Assert.DoesNotContain("DiscordMessageId", row.MetadataJson);
        Assert.DoesNotContain("MessageDescription", row.MetadataJson);
        _clock.Advance(4);
        await TickAsync();
        Assert.Empty(_http.Calls);
        _clock.Advance(1);

        await TickAsync();
        await TickAsync();

        Assert.Equal("789", Assert.Single(_http.Calls));
        Assert.Empty(_channel.Deleted);
        AssertTerminal(Assert.Single(await ReadAsync()), "DONE", "DELETED");
        Assert.False(_logs.Unsafe);
    }

    [Fact]
    public async Task Original_and_channel_producers_use_only_their_own_targets()
    {
        var command = Interaction<SocketSlashCommand>();
        await InvokeAsync("ScheduleInteractionResponseDeleteAsync", command);
        await InvokeAsync("ScheduleChannelResponseDeleteAsync", 123UL, 42UL, "test-reply");
        Assert.All(await ReadAsync(), x => Assert.DoesNotContain("MessageDescription", x.MetadataJson));
        await TickAsync();
        Assert.Empty(_http.Calls);
        Assert.Empty(_channel.Deleted);

        _clock.Advance(5);
        await TickAsync();

        Assert.Equal("@original", Assert.Single(_http.Calls));
        Assert.Equal(42UL, Assert.Single(_channel.Deleted));
        var rows = await ReadAsync();
        Assert.Equal([Original, Channel], rows.Select(x => x.EventType));
        Assert.All(rows, x => AssertTerminal(x, "DONE", "DELETED"));
        Assert.False(_logs.Unsafe);
    }

    [Fact]
    public async Task Bad_input_cannot_delete_early_fall_back_to_another_target_or_poison_later_jobs()
    {
        var now = _clock.GetUtcNow();
        var valid = JsonUtil.Serialize(new
        {
            DeleteAfterUtc = now, ApplicationId = "456", InteractionToken = Sentinel, FollowupMessageId = "789",
            ChannelId = 123, DiscordMessageId = 42
        });
        await SeedAsync(
            Row(Followup, "{bad:" + Sentinel), Row(Original, "[]"),
            Row(Followup, valid.Replace("FollowupMessageId", "missing")),
            Row(Original, valid.Replace($"\"{Sentinel}\"", "123")),
            Row(Followup, valid.Replace("DeleteAfterUtc", "missing")),
            Row(Followup, valid.Replace("\"789\"", "0")),
            Row(Channel, JsonUtil.Serialize(new { ChannelId = 123, DiscordMessageId = 42, DeleteAfterUtc = "invalid" })),
            Row(Channel, JsonUtil.Serialize(new { ChannelId = 123, DiscordMessageId = 42, DeleteAfterUtc = now, HardDeleteAfterUtc = false })),
            Row(Followup, valid));

        await TickAsync();

        Assert.Equal("789", Assert.Single(_http.Calls));
        Assert.Empty(_channel.Deleted);
        var rows = await ReadAsync();
        Assert.All(rows[..^1], x => AssertTerminal(x, "FAILED", "INVALID"));
        AssertTerminal(rows[^1], "DONE", "DELETED");
        Assert.False(_logs.Unsafe);
    }

    [Theory]
    [InlineData(404, "DONE", "NOT_FOUND")]
    [InlineData(400, "FAILED", "REJECTED")]
    [InlineData(401, "FAILED", "REJECTED")]
    [InlineData(403, "FAILED", "REJECTED")]
    [InlineData(302, "FAILED", "REJECTED")]
    public async Task Terminal_responses_do_not_retry_or_keep_credentials(int code, string status, string outcome)
    {
        await ScheduleFollowupAsync();
        _http.Respond = _ => new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(Sentinel) };
        _clock.Advance(5);

        await TickAsync();
        await TickAsync();

        Assert.Single(_http.Calls);
        AssertTerminal(Assert.Single(await ReadAsync()), status, outcome);
        Assert.False(_logs.Unsafe);
    }

    [Fact]
    public async Task Transient_failures_retry_with_the_original_target_and_honor_Retry_After_past_the_delay_cap()
    {
        await ScheduleFollowupAsync();
        _clock.Advance(5);
        _http.Respond = _ => throw new HttpRequestException("synthetic transport error " + Sentinel);
        await TickAsync();
        AssertOpen(Assert.Single(await ReadAsync()));
        _clock.Advance(1);
        _http.Respond = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5)) }
        };
        await TickAsync();
        _clock.Advance(4);
        await TickAsync();
        Assert.Equal(2, _http.Calls.Count);
        AssertOpen(Assert.Single(await ReadAsync()));

        _clock.Advance(1);
        _http.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);
        await TickAsync();

        Assert.Equal(["789", "789", "789"], _http.Calls);
        AssertTerminal(Assert.Single(await ReadAsync()), "DONE", "DELETED");
        Assert.True(_logs.SawRetry);
        Assert.False(_logs.Unsafe);
    }

    [Theory]
    [InlineData(5, 10, 2)]
    [InlineData(20, 20, 0)]
    public async Task Expiry_uses_interaction_age_not_queue_age_even_if_not_due(int delay, int cap, int attempts)
    {
        SetField(_worker, "_discordDeleteDelayMinutes", delay);
        SetField(_worker, "_discordDeleteHardCapMinutes", cap);
        await ScheduleFollowupAsync(ageMinutes: 2);
        _http.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        _clock.Advance(5);
        await TickAsync();
        _clock.Advance(7);
        await TickAsync();
        AssertOpen(Assert.Single(await ReadAsync()));

        _clock.Advance(1);
        await TickAsync();
        _clock.Advance(10);
        await TickAsync();

        Assert.Equal(attempts, _http.Calls.Count);
        AssertTerminal(Assert.Single(await ReadAsync()), "FAILED", "EXPIRED");
    }

    [Fact]
    public async Task Shutdown_preserves_the_pending_job_and_completed_rows_stay_completed()
    {
        await ScheduleFollowupAsync();
        await ScheduleFollowupAsync(messageId: 790);
        _clock.Advance(5);
        using var stop = new CancellationTokenSource();
        _http.Respond = ct =>
        {
            if (_http.Calls.Count == 2) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TickAsync(stop.Token));

        var rows = await ReadAsync();
        AssertTerminal(rows[0], "DONE", "DELETED");
        AssertOpen(rows[1]);
        await TickAsync();
        Assert.Equal(["789", "790", "790"], _http.Calls);
        Assert.All(await ReadAsync(), x => AssertTerminal(x, "DONE", "DELETED"));
    }

    [Fact]
    public async Task Promotion_delay_cannot_raise_the_cap_even_when_rescheduled()
    {
        SetField(_worker, "_discordDeleteDelayMinutes", 20);
        SetField(_worker, "_discordDeleteHardCapMinutes", 10);
        await SeedAsync(Row("PROMOTION_DISCORD_POSTED", JsonUtil.Serialize(new { CandidateId = 7, ChannelId = 123, DiscordMessageId = 42 })));
        void Schedule() => Method("ScheduleDelete").Invoke(_worker, [7, 1]);
        Schedule();
        _clock.Advance(1);
        Schedule();
        var scheduled = Assert.Single(await ReadAsync(), x => x.EventType == "PROMOTION_DISCORD_DELETE_SCHEDULED");
        var data = JsonSerializer.Deserialize<JsonElement>(scheduled.MetadataJson);
        var expected = _clock.GetUtcNow().AddMinutes(10);
        Assert.Equal(expected, data.GetProperty("DeleteAfterUtc").GetDateTimeOffset());
        Assert.Equal(expected, data.GetProperty("HardDeleteAfterUtc").GetDateTimeOffset());
        _clock.Advance(9);
        await TickAsync();
        Assert.Empty(_channel.Deleted);

        _clock.Advance(1);
        await TickAsync();
        Assert.Equal(42UL, Assert.Single(_channel.Deleted));
    }

    [Fact]
    public async Task Legacy_response_descriptions_are_discarded_on_completion_without_losing_channel_identity()
    {
        await SeedAsync(Row(Channel, JsonUtil.Serialize(new
        {
            DeleteAfterUtc = _clock.GetUtcNow(), ChannelId = 123, DiscordMessageId = 42,
            Extra = new { Reason = "slash-lookup-followup", MessageDescription = Sentinel }
        })));

        await TickAsync();

        var row = Assert.Single(await ReadAsync());
        AssertTerminal(row, "DONE", "DELETED");
        Assert.True(DiscordDeleteScheduleMatcher.MatchesOpenOrCompletedSchedule(row, 42));
        Assert.False(_logs.Unsafe);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Earlier_network_work_can_cancel_or_extend_a_queued_channel_delete(bool cancel)
    {
        await ScheduleFollowupAsync();
        await InvokeAsync("ScheduleChannelResponseDeleteAsync", 123UL, 42UL, "test-reply");
        _clock.Advance(5);
        _http.Respond = _ =>
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var row = db.LifecycleEvents.Single(x => x.EventType == Channel);
            if (cancel)
            {
                DiscordDeleteScheduleMatcher.MarkCancelled(row, "promotion-card-restored", _clock.GetUtcNow());
                row.Status = "DONE";
            }
            else
            {
                var metadata = System.Text.Json.Nodes.JsonNode.Parse(row.MetadataJson)!;
                metadata["DeleteAfterUtc"] = _clock.GetUtcNow().AddMinutes(2);
                row.MetadataJson = metadata.ToJsonString();
            }
            db.SaveChanges();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };

        await TickAsync();

        Assert.Single(_http.Calls);
        Assert.Empty(_channel.Deleted);
        var channel = Assert.Single(await ReadAsync(), x => x.EventType == Channel);
        Assert.Equal(cancel, DiscordDeleteScheduleMatcher.IsCancelled(channel));
        _clock.Advance(2);
        await TickAsync();
        Assert.Equal(cancel ? 0 : 1, _channel.Deleted.Count);
    }

    [Theory]
    [InlineData("transient")]
    [InlineData("refused")]
    [InlineData("same-requirement")]
    public async Task A_handled_card_cannot_swallow_the_next_WOM_rank_requirement(string scenario)
    {
        const string requiredType = "WOM_RANK_MISMATCH_REQUIRED";
        const string postedType = "WOM_RANK_MISMATCH_DISCORD_POSTED";
        Task Post() => InvokeAsync("PostWomRankMismatchMessages", CancellationToken.None);
        var required = Row(requiredType, JsonUtil.Serialize(new { Player = "Fixture", ExpectedRank = "Brassican", ActualWomRole = "Captain" }));
        await SeedAsync(required);
        await Post();
        var originalMessageId = Assert.Single(_channel.Posted);
        var original = Assert.Single(await ReadAsync(), x => x.EventType == postedType);
        var recurrence = Row(requiredType, required.MetadataJson);
        await using (var scope = _services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            var action = Row("WOM_RANK_MISMATCH_ACTION_APPLIED", JsonUtil.Serialize(new
            {
                RequiredEventId = required.Id, ChannelId = 123, DiscordMessageId = originalMessageId
            }));
            action.Status = "DONE";
            action.CreatedAt = original.CreatedAt;
            db.Add(action);
            if (scenario != "same-requirement")
            {
                (await db.LifecycleEvents.FindAsync(required.Id))!.Status = "DONE";
                db.Add(recurrence);
            }
            await db.SaveChangesAsync();
        }

        // The real post pass sees a handled card and schedules its cleanup.
        await Post();
        await Post();
        Assert.Single(_channel.Posted);
        Assert.Empty(_channel.Deleted);
        Assert.Equal("OPEN", Assert.Single(await ReadAsync(), x => x.EventType == Channel).Status);

        _channel.Failure = scenario == "transient"
            ? new IOException("synthetic transport error " + Sentinel)
            : new Discord.Net.HttpException(HttpStatusCode.Forbidden, null!, DiscordErrorCode.MissingPermissions, "denied", []);
        _clock.Advance(5);
        await TickAsync();
        if (scenario == "transient")
        {
            await Post();
            _clock.Advance(5);
            await TickAsync(); // the initial scheduling cap is not a token expiry
            await Post();
            Assert.Single(_channel.Posted);
            Assert.Equal("OPEN", Assert.Single(await ReadAsync(), x => x.EventType == Channel).Status);
            _channel.Failure = null;
            await TickAsync();
            Assert.Equal(2, _channel.Deleted.Count); // no tight retry on the same tick
            _clock.Advance(1);
            await TickAsync();
        }

        await Post();
        await Post();
        await InvokeAsync("ReconcileCompletedMessageDeletes", CancellationToken.None);
        await TickAsync();
        var rows = await ReadAsync();
        var cleanup = Assert.Single(rows, x => x.EventType == Channel);
        if (scenario == "transient")
        {
            AssertTerminal(cleanup, "DONE", "DELETED");
            Assert.Equal(3, _channel.Deleted.Count);
        }
        else
        {
            AssertTerminal(cleanup, "FAILED", "REJECTED");
            Assert.Single(_channel.Deleted); // permanent refusal is not automatically retried
        }

        Assert.All(_channel.Deleted, id => Assert.Equal(originalMessageId, id));
        Assert.Equal(0, _channel.Modifications);
        Assert.Equal(original.MetadataJson, Assert.Single(rows, x => x.Id == original.Id).MetadataJson);
        Assert.Empty(_http.Calls);
        if (scenario == "same-requirement")
        {
            Assert.Single(_channel.Posted);
            return;
        }

        Assert.Equal(2, _channel.Posted.Count);
        var replacement = Assert.Single(rows, x => x.EventType == postedType && x.Id != original.Id);
        Assert.True(LifecycleMetadataMatcher.HasIntProperty(replacement.MetadataJson, "RequiredEventId", recurrence.Id));
        Assert.True(LifecycleMetadataMatcher.HasUlongProperty(replacement.MetadataJson, "DiscordMessageId", _channel.Posted[1]));
        Assert.Equal("OPEN", Assert.Single(rows, x => x.Id == recurrence.Id).Status);
    }

    [Theory]
    [InlineData("TEMPLE")]
    [InlineData("WOM")]
    public async Task Restored_missing_cards_and_unconfirmed_WOM_actions_stay_protected(string provider)
    {
        var now = _clock.GetUtcNow();
        var missing = JsonUtil.Serialize(new { ChannelId = 123, DiscordMessageId = 42, DeleteAfterUtc = now });
        await SeedAsync(
            Row(provider + "_MISSING_DISCORD_POSTED", missing),
            Row(provider + "_MISSING_ACTION_REQUIRED", "{}"),
            Row(provider + "_MISSING_DISCORD_DELETE_SCHEDULED", missing),
            Row(Channel, JsonUtil.Serialize(new
            {
                ChannelId = 123, DiscordMessageId = 43, DeleteAfterUtc = now, Extra = new { Reason = "wom-only-action-handled" }
            })));

        await TickAsync();

        Assert.Empty(_http.Calls);
        Assert.Empty(_channel.Deleted);
        var rows = await ReadAsync();
        AssertTerminal(rows[2], "DONE", "CANCELLED");
        AssertTerminal(rows[3], "FAILED", "WOM_ACTION_MISSING");
    }

    private Task ScheduleFollowupAsync(ulong messageId = 789, int ageMinutes = 0) =>
        InvokeAsync("ScheduleInteractionFollowupDeleteAsync", Interaction<SocketMessageComponent>(ageMinutes), messageId);

    private T Interaction<T>(int ageMinutes = 0) where T : SocketInteraction
    {
        var interaction = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        SetField(interaction, "<Id>k__BackingField", SnowflakeUtils.ToSnowflake(_clock.GetUtcNow().AddMinutes(-ageMinutes)));
        SetField(interaction, "<ApplicationId>k__BackingField", 456UL);
        SetField(interaction, "<Token>k__BackingField", Sentinel);
        return interaction;
    }

    private LifecycleEvent Row(string eventType, string metadata) =>
        new() { PlayerId = 1, EventType = eventType, MetadataJson = metadata, CreatedAt = _clock.GetUtcNow() };

    private async Task SeedAsync(params LifecycleEvent[] events)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        db.LifecycleEvents.AddRange(events);
        await db.SaveChangesAsync();
    }

    private static void AssertOpen(LifecycleEvent row)
    {
        Assert.Equal("OPEN", row.Status);
        Assert.True(row.MetadataJson.Contains(Sentinel, StringComparison.Ordinal));
    }

    private static void AssertTerminal(LifecycleEvent row, string status, string outcome)
    {
        Assert.Equal(status, row.Status);
        Assert.False(row.MetadataJson.Contains(Sentinel, StringComparison.Ordinal));
        var data = JsonSerializer.Deserialize<JsonElement>(row.MetadataJson);
        Assert.False(data.TryGetProperty("InteractionToken", out _));
        Assert.Equal(outcome, data.GetProperty("DeletionOutcome").GetString());
    }

    private async Task<LifecycleEvent[]> ReadAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        return await db.LifecycleEvents.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync();
    }

    private Task TickAsync(CancellationToken ct = default) => InvokeAsync("ProcessScheduledDeletes", ct);

    private Task InvokeAsync(string methodName, params object?[] args) =>
        (Task)Method(methodName).Invoke(_worker, args)!;

    private static MethodInfo Method(string name) =>
        typeof(DiscordPromotionBotWorker).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void SetField(object target, string name, object value)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field is null) continue;
            field.SetValue(target, value);
            return;
        }
        throw new MissingFieldException(name);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int minutes) => _now = _now.AddMinutes(minutes);
    }

    // Fail closed on any client name that isn't explicitly wired to the fake handler.
    private sealed class FixtureClientFactory(IHttpClientFactory factory) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == "DiscordInteractionCleanup"
            ? factory.CreateClient(name) : throw new InvalidOperationException();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public Func<CancellationToken, HttpResponseMessage> Respond { get; set; } = _ => new(HttpStatusCode.NoContent);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Calls.Add(request.Method == HttpMethod.Delete && uri.Host == "discord.com" &&
                uri.AbsolutePath.StartsWith($"/api/v10/webhooks/456/{Sentinel}/messages/", StringComparison.Ordinal)
                ? uri.Segments[^1] : "invalid request");
            return Task.FromResult(Respond(ct));
        }
    }

    private sealed class CapturingLogger : ILoggerProvider, ILogger
    {
        public bool Unsafe { get; private set; }
        public bool SawRetry { get; private set; }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Dispose() { }
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, ex) + ex;
            Unsafe |= text.Contains(Sentinel) || text.Contains("/webhooks/");
            SawRetry |= text.Contains("retrying until");
        }
    }

    private class FakeChannel : DispatchProxy
    {
        public List<ulong> Deleted { get; } = [];
        public Exception? Failure { get; set; }
        public List<ulong> Posted { get; } = [];
        public int Modifications { get; set; }
        private readonly Dictionary<ulong, IUserMessage> _messages = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_Id":
                    return 123UL;
                case "get_GuildId":
                    return FixtureGuildId;
                case nameof(IMessageChannel.GetMessageAsync):
                    return Task.FromResult<IMessage?>(_messages.GetValueOrDefault((ulong)args![0]!));
                case nameof(IMessageChannel.SendMessageAsync):
                    var message = DispatchProxy.Create<IUserMessage, FakeMessage>();
                    var state = (FakeMessage)message;
                    state.Channel = this;
                    state.Id = (ulong)Posted.Count + 42;
                    Posted.Add(state.Id);
                    _messages.Add(state.Id, message);
                    return Task.FromResult(message);
                case nameof(IMessageChannel.DeleteMessageAsync):
                    var id = (ulong)args![0]!;
                    Deleted.Add(id);
                    if (Failure is not null) return Task.FromException(Failure);
                    _messages.Remove(id);
                    return Task.CompletedTask;
                default:
                    throw new NotSupportedException();
            }
        }
    }

    private class FakeMessage : DispatchProxy
    {
        public FakeChannel Channel { get; set; } = null!;
        public ulong Id { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Id") return Id;
            if (targetMethod?.Name == "get_Channel") return Channel;
            if (targetMethod?.Name != nameof(IUserMessage.ModifyAsync)) throw new NotSupportedException();
            Channel.Modifications++;
            return Task.CompletedTask;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _worker.Dispose();
        _client.Dispose();
        _http.Dispose();
        await _services.DisposeAsync();
    }
}
