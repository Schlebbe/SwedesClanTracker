using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Core.Tests;

[Collection("WiseOldManClient")]
public sealed class WiseOldManClientTests
{
    private static int nextWriteGroup = 9000;

    [Theory]
    [InlineData("Test Player, mEmbeR ")]
    [InlineData("Test Player,Member\ntest-player,Member")]
    [InlineData("Test Player,Imp")]
    [InlineData("Test Player,Kitten")]
    [InlineData("Test Player,Deputy_Owner")]
    [InlineData("Test Player,unrecognized")]
    [InlineData("Test Player,Brassican\nTest_Player,IMP")]
    [InlineData("Test Player,Commander\ntest_player,Commander")]
    [InlineData("Test Player,Commander\ntest-player,Member")]
    [InlineData("Test Player,Commander\ntest\u00a0player,Imp")]
    [InlineData("Test Player,")]
    [InlineData("Other,Brassican")]
    [InlineData(null)]
    public async Task Direct_batch_role_put_requires_a_unique_current_clan_rank_even_when_cache_is_warm(string? row)
    {
        var handler = new RoleWriteHandler(row);
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, CreateConfiguration(Interlocked.Increment(ref nextWriteGroup).ToString(), true));
        await wom.InvalidateCacheAsync(default);
        Assert.Equal("Brassican", await wom.GetMemberRoleFreshAsync("Test Player", default));

        var result = await wom.UpdateMemberRoleAsync(" Test_Player ", "Captain", default, invalidateCache: false);

        Assert.False(result.Success);
        Assert.Null(result.UpdatedRole);
        Assert.Equal(0, handler.Puts);
        Assert.Equal(2, handler.Reads);
    }

    [Theory]
    [InlineData(" mEmbeR ", "Brassican", true)]
    [InlineData("Member", "Captain", true)]
    [InlineData("Member", "Imp", false)]
    [InlineData("Member", "Member", false)]
    [InlineData("General", "Member", false)]
    [InlineData("General", "imp", true)]
    public async Task Checked_role_write_allows_Member_only_as_a_source_for_a_clan_rank(
        string current, string target, bool permitted)
    {
        var handler = new RoleWriteHandler($"Test Player,{current}");
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, CreateConfiguration(Interlocked.Increment(ref nextWriteGroup).ToString(), true));
        Assert.Equal("Brassican", await wom.GetMemberRoleFreshAsync("Test Player", default));

        var check = await wom.CheckRoleForUpdateAsync(" Test_Player ", default);
        Assert.True(check.CanWrite);
        Assert.Equal(permitted, check.CanWriteTo(target));
        var result = await check.UpdateAsync(target, default);

        Assert.Equal(permitted, result.Success);
        Assert.Equal(permitted ? 1 : 0, handler.Puts);
        Assert.Equal(2, handler.Reads);
    }

    [Theory]
    [InlineData(200, """{"role":"iMP","playerId":27}""", false)]
    [InlineData(200, """{"role":"captain","Role":"member"}""", false)]
    [InlineData(200, """{"role":null}""", false)]
    [InlineData(200, """{"role":"caPTain","player":{"displayName":"Alias"}}""", true)]
    [InlineData(204, "", true)]
    [InlineData(403, "private-response", false)]
    public async Task Role_reply_must_not_contradict_the_target_or_leak_provider_errors(int status, string body, bool accepted)
    {
        var handler = new RoleWriteHandler(null) { Status = (HttpStatusCode)status, Body = body };
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, CreateConfiguration(Interlocked.Increment(ref nextWriteGroup).ToString(), true));
        var result = await wom.UpdateMemberRoleAsync(" Test_Player ", "Captain", default);

        Assert.Equal(accepted, result.Success);
        Assert.Equal(status, result.HttpStatus);
        Assert.Equal(accepted, result.UpdatedRole is not null);
        Assert.DoesNotContain("private-response", result.Details);
        Assert.Equal(1, handler.Reads);
        Assert.Equal(1, handler.Puts);
    }

    [Fact]
    public async Task Superseded_roster_cannot_authorize_a_delayed_or_replayed_write()
    {
        var handler = new RoleWriteHandler("Test Player,Member");
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, CreateConfiguration(Interlocked.Increment(ref nextWriteGroup).ToString(), true));
        var check = await wom.CheckRoleForUpdateAsync(" Test_Player ", default);
        Assert.True(check.CanWrite);
        Assert.Equal("Member", await wom.GetMemberRoleFreshAsync("Test Player", default));
        Assert.False((await check.UpdateAsync("Captain", default)).Success);
        Assert.False((await check.UpdateAsync("Captain", default)).Success);
        Assert.Equal(0, handler.Puts);
    }

    private sealed class RoleWriteHandler(string? row) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public string Body { get; init; } = "{}";
        public int Reads { get; private set; }
        public int Puts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var current = ++Reads == 1 ? "Test Player,Brassican" : row;
                return Task.FromResult(current is null ? CreateRateLimitedResponse() : CreateCsvResponse("Player,Role\n" + current));
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Puts++;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    [Fact]
    public async Task Successful_role_put_cannot_be_overwritten_by_an_inflight_stale_csv_fetch()
    {
        var handler = new CacheContendingHandler { PauseWrite = true };
        using var httpClient = new HttpClient(handler);
        var client = new WiseOldManClient(httpClient, CreateConfiguration("123", true));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var write = client.UpdateMemberRoleAsync("Gynofobi", "Commander", timeout.Token);
        await handler.PutStarted.Task.WaitAsync(timeout.Token);
        var csvFetch = client.GetMemberRoleFreshAsync("Gynofobi", timeout.Token);
        await handler.CsvFetchStarted.Task.WaitAsync(timeout.Token);
        handler.ReleasePut.TrySetResult(true);
        var result = await write;

        Assert.True(result.Success);
        Assert.Equal(200, result.HttpStatus);
        Assert.Equal(1, handler.PutCalls);

        handler.ReleaseCsv.TrySetResult(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => csvFetch);
        Assert.Equal("commander", await client.GetMemberRoleAsync("Gynofobi", default));
        Assert.Equal(3, handler.CsvCalls);
    }

    [Fact]
    public async Task Rate_limited_refresh_uses_stale_cache_and_does_not_retry_during_cooldown()
    {
        var handler = new RateLimitAfterInitialFetchHandler();
        using var httpClient = new HttpClient(handler);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WiseOldMan:GroupId"] = "124"
            })
            .Build();
        var client = new WiseOldManClient(httpClient, configuration);

        await client.GetMemberRolesAsync(CancellationToken.None);
        await client.InvalidateCacheAsync(CancellationToken.None);

        var staleRole = await client.GetMemberRoleAsync("Gynofobi", CancellationToken.None);
        var staleRoleDuringCooldown = await client.GetMemberRoleAsync("Gynofobi", CancellationToken.None);

        Assert.Equal("officer", staleRole);
        Assert.Equal("officer", staleRoleDuringCooldown);
        Assert.Equal(2, handler.CsvCalls);
    }

    [Fact]
    public async Task Rate_limited_fetch_without_cache_throws_and_suppresses_follow_up_request()
    {
        var handler = new AlwaysRateLimitedHandler();
        using var httpClient = new HttpClient(handler);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WiseOldMan:GroupId"] = "125"
            })
            .Build();
        var client = new WiseOldManClient(httpClient, configuration);

        var first = await Assert.ThrowsAsync<WiseOldManRateLimitException>(
            () => client.GetMemberRolesAsync(CancellationToken.None));
        var second = await Assert.ThrowsAsync<WiseOldManRateLimitException>(
            () => client.GetMemberRolesAsync(CancellationToken.None));

        Assert.True(first.RetryAfterUtc > DateTimeOffset.UtcNow.AddSeconds(20));
        Assert.Equal(first.RetryAfterUtc, second.RetryAfterUtc);
        Assert.Equal(1, handler.CsvCalls);
    }

    [Fact]
    public async Task Failed_remove_does_not_confirm_stale_absence_when_fresh_refresh_is_rate_limited()
    {
        var handler = new ScriptedMutationHandler(
            HttpStatusCode.TooManyRequests,
            () => CreateCsvResponse("username,role\nAnotherPlayer,member\n"),
            CreateRateLimitedResponse);
        using var httpClient = new HttpClient(handler);
        var configuration = CreateConfiguration("126", includeVerificationCode: true);
        var client = new WiseOldManClient(httpClient, configuration);

        // Prime a valid snapshot which is already missing the member. This is the
        // stale absence that must not confirm a failed DELETE.
        await client.GetMemberRolesAsync(CancellationToken.None);

        var result = await client.RemoveMemberAsync("Gynofobi", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(nameof(WiseOldManRateLimitException), result.Details, StringComparison.Ordinal);
        Assert.Equal(1, handler.DeleteCalls);
        Assert.Equal(2, handler.CsvCalls);
    }

    [Fact]
    public async Task Failed_remove_confirms_absence_only_after_successful_fresh_refresh()
    {
        var handler = new ScriptedMutationHandler(
            HttpStatusCode.TooManyRequests,
            () => CreateCsvResponse("username,role\nGynofobi,officer\n"),
            () => CreateCsvResponse("username,role\nAnotherPlayer,member\n"));
        using var httpClient = new HttpClient(handler);
        var configuration = CreateConfiguration("127", includeVerificationCode: true);
        var client = new WiseOldManClient(httpClient, configuration);

        await client.GetMemberRolesAsync(CancellationToken.None);

        var result = await client.RemoveMemberAsync("Gynofobi", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("not present", result.Details, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, handler.DeleteCalls);
        Assert.Equal(2, handler.CsvCalls);
    }

    [Fact]
    public async Task Fresh_role_lookup_bypasses_valid_cache_and_observes_current_absence()
    {
        var handler = new ScriptedMutationHandler(
            HttpStatusCode.OK,
            () => CreateCsvResponse("username,role\nGynofobi,officer\n"),
            () => CreateCsvResponse("username,role\nAnotherPlayer,member\n"));
        using var httpClient = new HttpClient(handler);
        var configuration = CreateConfiguration("128", includeVerificationCode: false);
        var client = new WiseOldManClient(httpClient, configuration);

        await client.GetMemberRolesAsync(CancellationToken.None);
        var role = await client.GetMemberRoleFreshAsync("Gynofobi", CancellationToken.None);

        Assert.Null(role);
        Assert.Equal(2, handler.CsvCalls);
    }

    [Fact]
    public async Task Fresh_role_lookup_fails_closed_and_suppresses_requests_during_cooldown()
    {
        var handler = new ScriptedMutationHandler(
            HttpStatusCode.OK,
            () => CreateCsvResponse("username,role\nGynofobi,officer\n"),
            CreateRateLimitedResponse);
        using var httpClient = new HttpClient(handler);
        var configuration = CreateConfiguration("129", includeVerificationCode: false);
        var client = new WiseOldManClient(httpClient, configuration);

        await client.GetMemberRolesAsync(CancellationToken.None);
        var first = await Assert.ThrowsAsync<WiseOldManRateLimitException>(
            () => client.GetMemberRoleFreshAsync("Gynofobi", CancellationToken.None));
        var second = await Assert.ThrowsAsync<WiseOldManRateLimitException>(
            () => client.GetMemberRoleFreshAsync("Gynofobi", CancellationToken.None));

        Assert.Equal(first.RetryAfterUtc, second.RetryAfterUtc);
        Assert.Equal(2, handler.CsvCalls);
    }

    [Fact]
    public async Task Fresh_role_lookup_without_group_configuration_fails_closed()
    {
        using var httpClient = new HttpClient(new ScriptedMutationHandler(HttpStatusCode.OK));
        var configuration = new ConfigurationBuilder().Build();
        var client = new WiseOldManClient(httpClient, configuration);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetMemberRoleFreshAsync("Gynofobi", CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Roster_invalidated_while_reading_cannot_confirm_membership(bool forceFresh)
    {
        var handler = new CacheContendingHandler();
        using var http = new HttpClient(handler);
        var wom = new WiseOldManClient(http, CreateConfiguration(forceFresh ? "821" : "822", false));
        Task observation = forceFresh
            ? wom.GetMemberRoleFreshAsync("Example", default)
            : wom.IsMemberForReconciliationAsync("Example", default);

        await handler.CsvFetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await wom.InvalidateCacheAsync(default);
        handler.ReleaseCsv.TrySetResult(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => observation);
        Assert.True(await wom.IsMemberForReconciliationAsync("Gynofobi", default));
        Assert.Equal(2, handler.CsvCalls);
    }

    private sealed class CacheContendingHandler : HttpMessageHandler
    {
        public TaskCompletionSource<bool> CsvFetchStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleaseCsv { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool PauseWrite { get; init; }
        public TaskCompletionSource<bool> PutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleasePut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PutCalls { get; private set; }
        public int CsvCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                CsvCalls++;
                if (PauseWrite && CsvCalls == 1) return CreateCsvResponse("Player,Role\nGynofobi,Brassican");
                if (CsvCalls == (PauseWrite ? 2 : 1))
                {
                    CsvFetchStarted.TrySetResult(true);
                    await ReleaseCsv.Task.WaitAsync(cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("username,role\nGynofobi,officer\n")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("username,role\nGynofobi,commander\n")
                };
            }

            if (request.Method == HttpMethod.Put)
            {
                PutCalls++;
                PutStarted.TrySetResult(true);
                if (PauseWrite) await ReleasePut.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"role\":\"commander\"}")
                };
            }

            throw new InvalidOperationException($"Unexpected WOM request: {request.Method} {request.RequestUri}");
        }
    }

    private sealed class RateLimitAfterInitialFetchHandler : HttpMessageHandler
    {
        public int CsvCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get)
            {
                throw new InvalidOperationException($"Unexpected WOM request: {request.Method} {request.RequestUri}");
            }

            CsvCalls++;
            if (CsvCalls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("username,role\nGynofobi,officer\n")
                });
            }

            return Task.FromResult(CreateRateLimitedResponse());
        }
    }

    private sealed class AlwaysRateLimitedHandler : HttpMessageHandler
    {
        public int CsvCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get)
            {
                throw new InvalidOperationException($"Unexpected WOM request: {request.Method} {request.RequestUri}");
            }

            CsvCalls++;
            return Task.FromResult(CreateRateLimitedResponse());
        }
    }

    private sealed class ScriptedMutationHandler(
        HttpStatusCode deleteStatus,
        params Func<HttpResponseMessage>[] csvResponses) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _csvResponses = new(csvResponses);

        public int CsvCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                CsvCalls++;
                if (!_csvResponses.TryDequeue(out var responseFactory))
                {
                    throw new InvalidOperationException("No scripted CSV response remains.");
                }

                return Task.FromResult(responseFactory());
            }

            if (request.Method == HttpMethod.Delete)
            {
                DeleteCalls++;
                return Task.FromResult(new HttpResponseMessage(deleteStatus)
                {
                    Content = new StringContent("delete response")
                });
            }

            throw new InvalidOperationException($"Unexpected WOM request: {request.Method} {request.RequestUri}");
        }
    }

    private static IConfiguration CreateConfiguration(string groupId, bool includeVerificationCode)
    {
        var values = new Dictionary<string, string?>
        {
            ["WiseOldMan:GroupId"] = groupId
        };
        if (includeVerificationCode)
        {
            values["WiseOldMan:VerificationCode"] = "test-code";
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private static HttpResponseMessage CreateCsvResponse(string csv) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(csv)
        };

    private static HttpResponseMessage CreateRateLimitedResponse()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
        return response;
    }
}
