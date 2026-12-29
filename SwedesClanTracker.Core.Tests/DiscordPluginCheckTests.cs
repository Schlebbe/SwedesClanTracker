using System.Net;
using System.Reflection;
using System.Text.Json;
using Discord;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwedesClanTracker.Core;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed class DiscordPluginCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static WomMemberActivity Member(string name, long xp, double daysAgo, string role = "captain") =>
        new(name, role, xp, Now.AddDays(-daysAgo));

    private static async Task<(PluginCheck.Result Result, string Text)> CheckAsync(Hiscores hiscores, params WomMemberActivity[] members)
    {
        var clock = new InstantClock(Now);
        var result = await PluginCheck.RunAsync(hiscores, PluginCheck.Due(members, Now), clock, default);
        return (result, PluginCheck.Describe(result, members, clock.GetUtcNow()).Description);
    }

    [Fact]
    public async Task Lists_only_members_who_are_behind_after_a_quiet_week_with_the_longest_first()
    {
        var hiscores = new Hiscores
        {
            ["Zaxxs"] = 903_709_677 + 3_008_353, ["GrevenALaroy"] = 938_870_877 + 7_704_131, ["R0lx"] = 500,
            ["Small gain"] = 10_100, ["Smurf"] = 60_000, ["Never seen"] = 40_000
        };
        var (result, text) = await CheckAsync(hiscores,
            Member("Zaxxs", 903_709_677, 12.7), Member("GrevenALaroy", 938_870_877, 139.6), Member("R0lx", 500, 139.6),
            Member("Small gain", 100, 30), Member("Playing now", 1, 0.2), Member("Six days", 1, 6.9),
            Member("Smurf", 0, 8, "imp"), new WomMemberActivity("Never seen", "captain", 0, null));

        // Someone WOM heard from this week is never looked up.
        Assert.Equal(["Zaxxs", "GrevenALaroy", "R0lx", "Small gain", "Smurf", "Never seen"], hiscores.Asked);
        Assert.Equal(0, result.Unanswered);
        Assert.StartsWith("**4 of 8** members have over 10,000 XP", text);
        Assert.Contains("""
            Player        Missing   Updated
            Never seen        40k     never
            GrevenALaroy     7.7M  139d ago
            Zaxxs            3.0M   12d ago
            Smurf             60k    8d ago imp
            ```
            """.ReplaceLineEndings("\n"), text);
        Assert.Contains("This isn't proof", text);
        Assert.DoesNotContain("didn't answer", text);
        Assert.DoesNotContain("@", text);
    }

    [Fact]
    public async Task Says_so_when_nobody_is_behind()
    {
        var (_, text) = await CheckAsync(new Hiscores { ["R0lx"] = 500 }, Member("R0lx", 500, 30));
        Assert.StartsWith("Nobody that I could check", text);
        Assert.DoesNotContain("proof", text);
    }

    [Fact]
    public async Task Warns_when_a_group_update_hides_people()
    {
        // Two days ago somebody pressed "Update all", which took a few minutes.
        var updated = Enumerable.Range(0, 60).Select(x => Member($"P{x}", 5, 2 + x * 4 / 86400d)).ToArray();
        var (_, text) = await CheckAsync(new Hiscores { ["Zaxxs"] = 3_000_000 }, [.. updated, Member("Zaxxs", 0, 12)]);
        var at = Now.AddDays(-2).ToUnixTimeSeconds();
        Assert.StartsWith($"⚠️ 60 members were updated at the same time <t:{at}:R>, probably with **Update all** on Wise Old Man. " +
            $"They can't be checked until <t:{at + 7 * 86400}:D>, so people can be missing here.\n\n**1 of 61** members", text);

        // It is also what explains an empty list.
        (_, text) = await CheckAsync(new Hiscores(), updated);
        Assert.Contains("so people can be missing here.\n\nNobody that I could check", text);

        // Neither one from before this week nor a busy evening is worth a warning.
        Assert.Null(PluginCheck.GroupUpdate(updated, Now.AddDays(6)));
        Assert.Null(PluginCheck.GroupUpdate(Enumerable.Range(0, 200).Select(x => Member($"P{x}", 5, x / 1440d)), Now));
        Assert.Null(PluginCheck.GroupUpdate(updated.Take(24), Now));
    }

    [Fact]
    public async Task Asks_once_a_second_and_retries_a_temporary_failure()
    {
        var clock = new InstantClock(Now);
        var hiscores = new Hiscores { ["A"] = 20_000, ["B"] = 20_000, ["C"] = 20_000 };
        hiscores.Fails["A"] = 1;
        var result = await PluginCheck.RunAsync(hiscores, [Member("A", 0, 8), Member("B", 0, 8), Member("C", 0, 8)], clock, default);
        Assert.Equal(["A", "B", "C", "A"], hiscores.Asked);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.GetUtcNow() - Now);
        Assert.Equal((3, 0), (result.Xp.Count, result.Unanswered));
    }

    [Fact]
    public async Task Stops_when_the_hiscores_refuse_or_keep_failing_and_says_the_list_is_incomplete()
    {
        var members = Enumerable.Range(1, 30).Select(x => Member($"P{x}", 0, 8)).ToArray();
        var refused = new Hiscores { ["P1"] = 20_000 };
        refused.Refuse.Add("P2");
        var (result, text) = await CheckAsync(refused, members);
        Assert.Equal(["P1", "P2"], refused.Asked);
        Assert.Equal(29, result.Unanswered);
        Assert.Contains("didn't answer for 29 players, so the list isn't complete. Try again later.", text);
        Assert.Contains("P1 ", text);

        var down = new Hiscores { Down = true };
        (result, _) = await CheckAsync(down, members);
        Assert.Equal((10, 30), (down.Asked.Count, result.Unanswered));
        Assert.False(result.IsReusable);
    }

    [Fact]
    public async Task Random_errors_do_not_leave_gaps_or_end_the_check()
    {
        // The first three tries for every sixth player fail, which is worse than the real hiscores.
        var members = Enumerable.Range(1, 60).Select(x => Member($"P{x}", 0, 8)).ToArray();
        var hiscores = new Hiscores();
        foreach (var member in members) hiscores[member.Username] = 20_000;
        hiscores.Fails = members.Where((_, x) => x % 6 == 0).ToDictionary(x => x.Username, _ => 3);
        var (result, text) = await CheckAsync(hiscores, members);
        Assert.Equal((60, 0, true), (result.Xp.Count, result.Unanswered, result.IsReusable));
        Assert.StartsWith("**60 of 60**", text);

        // One that never answers is mentioned, but the rest of the list is still good to reuse.
        hiscores.Fails = new() { ["P1"] = 99 };
        (result, text) = await CheckAsync(hiscores, members);
        Assert.Equal((59, 1, true), (result.Xp.Count, result.Unanswered, result.IsReusable));
        Assert.Contains("didn't answer for 1 player, so the list isn't complete.", text);
        Assert.DoesNotContain("Try again", text);
    }

    [Fact]
    public async Task Stops_in_time_for_the_answer_when_the_hiscores_are_slow()
    {
        var clock = new InstantClock(Now);
        var members = Enumerable.Range(1, 300).Select(x => Member($"P{x}", 0, 8)).ToArray();
        var hiscores = new Hiscores { BeforeAnswer = () => clock.Advance(TimeSpan.FromSeconds(9)) };
        foreach (var member in members) hiscores[member.Username] = 1;
        var result = await PluginCheck.RunAsync(hiscores, members, clock, default);
        Assert.InRange(clock.GetUtcNow() - Now, PluginCheck.MaxDuration, PluginCheck.MaxDuration + TimeSpan.FromSeconds(10));
        Assert.Equal(300 - hiscores.Asked.Count, result.Unanswered);
    }

    [Fact]
    public async Task A_name_that_left_the_hiscores_is_mentioned_and_a_long_list_still_fits()
    {
        var (_, text) = await CheckAsync(new Hiscores(), Member("Big Goon69", 5, 8));
        Assert.Contains("Not on the hiscores: `Big Goon69`. They may have changed name.", text);

        var hiscores = new Hiscores();
        var members = Enumerable.Range(1, 400).Select(x => Member($"Long name{x:000}", 0, 8, "imp")).ToArray();
        foreach (var member in members.Take(350)) hiscores[member.Username] = 123_456_789;
        (_, text) = await CheckAsync(hiscores, members);
        Assert.InRange(text.Length, 3500, 4096);
        Assert.Matches(@"```\n…and \d+ more\.", text);
        Assert.Contains("and 30 more. They may have changed name.", text);
    }

    [Fact]
    public async Task Command_answers_at_once_posts_the_list_later_and_reuses_it()
    {
        var release = new TaskCompletionSource();
        var hiscores = new Hiscores { ["Zaxxs"] = 3_000_000, Wait = release.Task };
        var wom = new Wom { Activity = [Member("Zaxxs", 0, 12), Member("CC 9", 1, 0)] };
        var clock = new InstantClock(Now);
        await using var services = Services(hiscores, wom);
        using var worker = Worker(services, clock);

        // The command returns while the check is still waiting for the hiscores.
        var first = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", async packets =>
        {
            Assert.Equal("Checking 1 of 2 members against the hiscores. The rest had an update on Wise Old Man this week. " +
                "The list comes here in about 1 minute.", packets()[^1].GetProperty("content").GetString());
            var second = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check");
            Assert.Contains("already running", second.Packets[^1].GetProperty("content").GetString());
            release.SetResult();
            await Run(worker);
        });
        Assert.Contains("Zaxxs            3.0M   12d ago", Description(first));
        // Only the list stays, and the progress message is gone.
        Assert.StartsWith("DELETE", first.Endpoints[^1]);
        Assert.Equal(["Zaxxs"], hiscores.Asked);

        // WOM heard from them in the meantime, which needs no new check to show.
        wom.Activity = [Member("Zaxxs", 3_000_000, 0), Member("CC 9", 1, 0)];
        var again = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check");
        Assert.StartsWith("Nobody that I could check", Description(again));
        Assert.Equal(["Zaxxs"], hiscores.Asked);

        // After a few hours it is checked again.
        clock.Advance(PluginCheck.KeepResult);
        wom.Activity = [Member("Zaxxs", 0, 12)];
        await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", _ => Run(worker));
        Assert.Equal(["Zaxxs", "Zaxxs"], hiscores.Asked);

        // The progress messages and "already running" (each the first message of its command) delete
        // themselves. The lists don't: two that followed a check, and one that was posted right away.
        await using var scope = services.CreateAsyncScope();
        var scheduled = (await scope.ServiceProvider.GetRequiredService<TrackerDbContext>().LifecycleEvents
                .Where(x => x.EventType == "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED").ToListAsync())
            .Select(x => JsonDocument.Parse(x.MetadataJson).RootElement.GetProperty("DiscordMessageId").GetUInt64());
        Assert.Equal([1000UL], scheduled.Distinct());
        Assert.Equal("DELETE channels/456/messages/1000", first.Endpoints[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_list_is_posted_when_WOM_has_no_answer_at_the_end(bool fails)
    {
        var release = new TaskCompletionSource();
        var wom = new Wom { Activity = [Member("Zaxxs", 0, 12)] };
        await using var services = Services(new Hiscores { ["Zaxxs"] = 3_000_000, Wait = release.Task }, wom);
        using var worker = Worker(services, new InstantClock(Now));
        var sent = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", async _ =>
        {
            wom.Fails = fails;
            wom.Activity = [];
            release.SetResult();
            await Run(worker);
        });
        Assert.Contains("Zaxxs            3.0M   12d ago", Description(sent));
        Assert.DoesNotContain(sent.Packets, x => x.TryGetProperty("content", out var text) && text.GetString() == "The check failed. Try again later.");
    }

    [Fact]
    public async Task A_list_that_is_posted_right_away_stays_too()
    {
        var wom = new Wom { Activity = [Member("Zaxxs", 0, 12)] };
        await using var services = Services(new Hiscores { ["Zaxxs"] = 3_000_000 }, wom);
        using var worker = Worker(services, new InstantClock(Now));
        await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", _ => Run(worker));
        var before = await CountAsync();
        var again = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check");
        Assert.Contains("Zaxxs", Description(again));
        Assert.Equal(before, await CountAsync());

        async Task<int> CountAsync()
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TrackerDbContext>().LifecycleEvents.CountAsync(x => x.EventType.Contains("DELETE_SCHEDULED"));
        }
    }

    [Fact]
    public void Clear_recognises_a_finished_list_and_nothing_else()
    {
        var list = PluginCheck.Describe(new(Now, new Dictionary<string, long?>(), 0), [], Now);
        Assert.True(PluginCheck.IsList(Message(MessageSource.Bot, list)));
        // Discord marks the reply to a command as coming from a webhook.
        Assert.True(PluginCheck.IsList(Message(MessageSource.Webhook, list)));
        Assert.False(PluginCheck.IsList(Message(MessageSource.User, list)));
        Assert.False(PluginCheck.IsList(Message(MessageSource.Webhook)));
        Assert.False(PluginCheck.IsList(Message(MessageSource.Bot, new EmbedBuilder().WithTitle("Always Included list").Build())));
    }

    private static IMessage Message(MessageSource source, params Embed[] embeds)
    {
        var message = DispatchProxy.Create<IMessage, FakeMessage>();
        ((FakeMessage)(object)message).Values = new() { ["get_Source"] = source, ["get_Embeds"] = embeds };
        return message;
    }

    public class FakeMessage : DispatchProxy
    {
        public Dictionary<string, object> Values { get; set; } = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Values[method!.Name];
    }

    [Fact]
    public async Task An_incomplete_or_failed_check_is_not_reused()
    {
        var hiscores = new Hiscores { Down = true };
        await using var services = Services(hiscores, new Wom { Activity = [Member("Zaxxs", 0, 12)] });
        using var worker = Worker(services, new InstantClock(Now));
        var incomplete = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", _ => Run(worker));
        Assert.Contains("didn't answer for 1 player,", Description(incomplete));

        hiscores.Down = false;
        hiscores.Wait = Task.FromException(new InvalidOperationException("synthetic"));
        var failed = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", _ => Run(worker));
        Assert.Contains(failed.Packets, x => x.TryGetProperty("content", out var text) && text.GetString() == "The check failed. Try again later.");

        // A failure doesn't leave the command locked.
        hiscores.Wait = Task.CompletedTask;
        hiscores["Zaxxs"] = 20_000;
        var worked = await DiscordRankAuditPrivacyTests.DispatchOnWorkerAsync(worker, "plugin-check", _ => Run(worker));
        Assert.Contains("Zaxxs", Description(worked));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "545457,2010,80944328\n1,2,3", HiscoreStatus.Found, 80944328)]
    [InlineData(HttpStatusCode.OK, "<html>Sorry, busy</html>", HiscoreStatus.Unavailable, 0)]
    [InlineData(HttpStatusCode.OK, "-1,1,-1\n", HiscoreStatus.Found, 0)]
    [InlineData(HttpStatusCode.OK, "-1,847,23883929\n", HiscoreStatus.Found, 23883929)]
    [InlineData(HttpStatusCode.NotFound, "", HiscoreStatus.NotFound, 0)]
    [InlineData(HttpStatusCode.BadGateway, "", HiscoreStatus.Unavailable, 0)]
    [InlineData(HttpStatusCode.TooManyRequests, "", HiscoreStatus.Refused, 0)]
    public async Task Reads_the_hiscores_answer(HttpStatusCode status, string body, HiscoreStatus expected, long xp)
    {
        var handler = new Handler(status, body);
        var answer = await new HiscoresClient(new HttpClient(handler)).GetOverallXpAsync("Fe_DT", default);
        Assert.Equal(new HiscoreXp(expected, xp), answer);
        Assert.EndsWith("player=Fe%20DT", handler.Asked!.AbsoluteUri);
    }

    [Fact]
    public void Reads_xp_and_last_update_from_the_group_export()
    {
        const string header = "Player,Role,Experience,Last progressed,Last updated,Joined at (Client Sync)\n";
        var members = WiseOldManClient.ParseActivity("\uFEFF" + header +
            "Lanco,owner,1745397103,08/10/2026 18:04:51,08/10/2026 18:04:52,05/26/2021\nNew One,imp,,,,\nOdd,imp,x,,,\n" +
            "No XP,imp,,,08/10/2026 18:04:52,\n");
        Assert.Equal([new("Lanco", "owner", 1745397103, new(2026, 8, 10, 18, 4, 52, TimeSpan.Zero)), new("New One", "imp", 0, null)], members);
        // Without the columns there is nothing to compare, and the roles still work.
        Assert.Empty(WiseOldManClient.ParseActivity("Player,Role\nLanco,owner\n"));
        Assert.Equal("owner", WiseOldManClient.ParseRoles("Player,Role\nLanco,owner\n")["lanco"]);
    }

    private static string Description((IReadOnlyList<System.Text.Json.JsonElement> Packets, IReadOnlyList<string> Endpoints) sent) =>
        sent.Packets.Last(x => x.TryGetProperty("embeds", out var embeds) && embeds.GetArrayLength() > 0)
            .GetProperty("embeds")[0].GetProperty("description").GetString()!;

    private static Task Run(DiscordPromotionBotWorker worker) =>
        (Task)typeof(DiscordPromotionBotWorker).GetField("_pluginCheckRun", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker)!;

    private static ServiceProvider Services(IHiscoresClient hiscores, IWiseOldManClient wom)
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection().AddSingleton(hiscores).AddSingleton(wom)
            .AddDbContext<TrackerDbContext>(o => o.UseInMemoryDatabase(database)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        db.Players.Add(new Player { Username = "Anchor", Status = PlayerStatus.ACTIVE });
        db.SaveChanges();
        return services;
    }

    private static DiscordPromotionBotWorker Worker(ServiceProvider services, TimeProvider clock)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var worker = new DiscordPromotionBotWorker(scopes, new ConfigurationBuilder().Build(), null!, new TempleRosterCache(), new PlayerUpdateQueue(),
            new AppStatusReporter(scopes, NullLogger<AppStatusReporter>.Instance), NullLogger<DiscordPromotionBotWorker>.Instance, cleanupClock: clock);
        typeof(DiscordPromotionBotWorker).GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(worker, new DiscordBotOptions { GuildId = 123, ChannelId = 456, AdminRoleId = 991 });
        return worker;
    }

    private sealed class Hiscores : Dictionary<string, long>, IHiscoresClient
    {
        public List<string> Asked { get; } = [];
        public Dictionary<string, int> Fails { get; set; } = [];
        public HashSet<string> Refuse { get; } = [];
        public bool Down { get; set; }
        public Task Wait { get; set; } = Task.CompletedTask;
        public Action? BeforeAnswer { get; set; }

        public async Task<HiscoreXp> GetOverallXpAsync(string username, CancellationToken ct)
        {
            Asked.Add(username);
            await Wait;
            BeforeAnswer?.Invoke();
            if (Refuse.Contains(username)) return new(HiscoreStatus.Refused);
            if (Down || (Fails.TryGetValue(username, out var left) && left > 0 && (Fails[username] = left - 1) >= 0)) return new(HiscoreStatus.Unavailable);
            return TryGetValue(username, out var xp) ? new(HiscoreStatus.Found, xp) : new(HiscoreStatus.NotFound);
        }
    }

    private sealed class Wom : IWiseOldManClient
    {
        public IReadOnlyList<WomMemberActivity> Activity { get; set; } = [];
        public bool Fails { get; set; }
        public Task<IReadOnlyList<WomMemberActivity>> GetMemberActivityAsync(CancellationToken ct) =>
            Fails ? Task.FromException<IReadOnlyList<WomMemberActivity>>(new HttpRequestException("synthetic")) : Task.FromResult(Activity);
        public Task<string?> GetMemberRoleAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> GetMemberRolesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsImpAccountAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<WomRoleUpdateResult> UpdateMemberRoleAsync(string username, string role, CancellationToken ct, bool invalidateCache = true) => throw new NotSupportedException();
        public Task<(bool Success, string Details)> RemoveMemberAsync(string username, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateCacheAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    // A delay moves this clock forward instead of taking any time.
    private sealed class InstantClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks;
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => start.AddTicks(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero) Advance(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Done();
        }

        private sealed class Done : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
