using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Discord;
using Discord.Net.Rest;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Core.Tests;

public sealed class DiscordRankAuditPrivacyTests
{
    [Fact]
    public async Task Invoking_admin_receives_one_private_summary_with_the_original_csv()
    {
        var trace = await DispatchAsync();

        Assert.Equal(2, trace.Packets.Count);
        var defer = trace.Packets[0];
        Assert.Equal((int)InteractionResponseType.DeferredChannelMessageWithSource, defer.GetProperty("type").GetInt32());
        Assert.True(IsPrivate(defer.GetProperty("data")));
        var report = trace.Packets[1];
        Assert.True(IsPrivate(report));
        Assert.Equal("Discord Rank Audit", report.GetProperty("embeds")[0].GetProperty("title").GetString());
        Assert.Matches(@"^discord-rank-audit-\d{8}-\d{6}\.csv$", trace.FileName);
        Assert.Equal(trace.FileName, Assert.Single(report.GetProperty("attachments").EnumerateArray()).GetProperty("filename").GetString());
        Assert.StartsWith("Verdict,Username,Database Rank,Expected Role,", trace.Csv);
        Assert.Contains("\"SkippedRecruit\",\"Fixture\",\"Recruit\"", trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED", "DISCORD_INTERACTION_RESPONSE_DELETE_SCHEDULED"], trace.Events);
    }

    [Theory]
    [InlineData(0, true)]   // No admin role configured
    [InlineData(992, true)] // Member holds a different role
    [InlineData(991, false)] // Non-guild user
    public async Task Denied_request_gets_only_a_private_denial(int configuredRole, bool member)
    {
        var trace = await DispatchAsync(configuredRole: (ulong)configuredRole, member: member);

        var denial = Assert.Single(trace.Packets).GetProperty("data");
        Assert.True(IsPrivate(denial));
        Assert.Contains("admin Discord role", denial.GetProperty("content").GetString());
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED"], trace.Events);
    }

    [Theory]
    [InlineData(991)] // Admin
    [InlineData(992)] // Denied member
    public async Task Previously_acknowledged_interaction_never_inherits_a_potentially_public_deferral(int configuredRole)
    {
        var trace = await DispatchAsync(configuredRole: (ulong)configuredRole, scenario: Scenario.PublicDeferral);

        Assert.Empty(trace.Packets);
        Assert.Null(trace.Csv);
    }

    [Theory]
    [InlineData(991, InteractionResponseType.DeferredChannelMessageWithSource)]
    [InlineData(992, InteractionResponseType.ChannelMessageWithSource)]
    public async Task Lost_acknowledgement_never_sends_a_followup(int configuredRole, InteractionResponseType expected)
    {
        var trace = await DispatchAsync(configuredRole: (ulong)configuredRole, scenario: Scenario.LostAcknowledgement);

        var request = Assert.Single(trace.Packets);
        Assert.Equal((int)expected, request.GetProperty("type").GetInt32());
        Assert.True(IsPrivate(request.GetProperty("data")));
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED"], trace.Events);
    }

    [Fact]
    public async Task Failed_attachment_does_not_fall_back_to_a_public_report()
    {
        var trace = await DispatchAsync(scenario: Scenario.RejectedUpload);

        Assert.Equal(3, trace.Packets.Count);
        Assert.True(IsPrivate(trace.Packets[0].GetProperty("data")));
        Assert.True(IsPrivate(trace.Packets[1]));
        Assert.NotNull(trace.Csv);
        Assert.True(IsPrivate(trace.Packets[2]));
        Assert.Equal("Command failed.", trace.Packets[2].GetProperty("content").GetString());
        Assert.DoesNotContain("Fixture", trace.Packets[2].ToString());
    }

    [Fact]
    public async Task Neighboring_single_player_rank_check_still_uses_the_channel()
    {
        var trace = await DispatchAsync(name: "discord-rank-check");

        Assert.Equal(2, trace.Packets.Count);
        Assert.False(IsPrivate(trace.Packets[0].GetProperty("data")));
        Assert.False(IsPrivate(trace.Packets[1]));
        Assert.Equal("Discord Rank Check: Fixture", trace.Packets[1].GetProperty("embeds")[0].GetProperty("title").GetString());
        Assert.Null(trace.Csv);
        Assert.Equal(["DISCORD_SLASH_COMMAND_USED", "DISCORD_CHANNEL_RESPONSE_DELETE_SCHEDULED"], trace.Events);
    }

    private static bool IsPrivate(JsonElement payload) =>
        payload.TryGetProperty("flags", out var flags) && (flags.GetInt32() & (int)MessageFlags.Ephemeral) != 0;

    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    private enum Scenario { Normal, PublicDeferral, LostAcknowledgement, RejectedUpload }

    private static async Task<Recorder> DispatchAsync(
        string name = "discord-rank-audit", ulong configuredRole = 991, bool member = true, Scenario scenario = Scenario.Normal)
    {
        var database = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection()
            .AddDbContext<TrackerDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        db.Players.Add(new Player { Username = "Fixture", CurrentRank = "Recruit", Status = PlayerStatus.ACTIVE });
        await db.SaveChangesAsync();

        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var worker = new DiscordPromotionBotWorker(
            scopes, new ConfigurationBuilder().Build(), null!, new TempleRosterCache(), new PlayerUpdateQueue(),
            new AppStatusReporter(scopes, NullLogger<AppStatusReporter>.Instance),
            NullLogger<DiscordPromotionBotWorker>.Instance);
        typeof(DiscordPromotionBotWorker).GetField("_options", Instance)!.SetValue(worker,
            new DiscordBotOptions { GuildId = 123, ChannelId = 456, AdminRoleId = configuredRole });
        var recorder = new Recorder(scenario);
        using var client = new DiscordSocketClient(new DiscordSocketConfig { RestClientProvider = _ => recorder });
        // No gateway connection: only the local IRestClient recorder is installed.
        await client.LoginAsync(TokenType.Bot, "fixture-only");
        var command = CreateCommand(client, name, member);
        Assert.Equal(456UL, command.ChannelId);
        if (scenario == Scenario.PublicDeferral)
        {
            await command.DeferAsync(ephemeral: false);
            recorder.Packets.Clear();
        }
        var dispatch = typeof(DiscordPromotionBotWorker).GetMethod("HandleSlashCommandAsync", Instance)!;
        await (Task)dispatch.Invoke(worker, [command])!;
        Assert.All(recorder.Endpoints, endpoint =>
        {
            Assert.Contains("/synthetic-interaction", endpoint);
            Assert.DoesNotContain("channels/", endpoint);
        });
        recorder.Events = await db.LifecycleEvents.OrderBy(x => x.Id).Select(x => x.EventType).ToArrayAsync();
        return recorder;
    }

    // Discord.Net's gateway entities have internal constructors. Feed their real command parser
    // a synthetic payload so we test the slash dispatcher, role gate and serialized REST flags together.
    private static SocketSlashCommand CreateCommand(DiscordSocketClient client, string name, bool member)
    {
        static object New(Type type, params object[] args) =>
            Activator.CreateInstance(type, Instance, null, args, null)!;
        var global = (SocketUser)New(typeof(SocketUser).Assembly.GetType("Discord.WebSocket.SocketGlobalUser")!, client, 777UL);
        global.GetType().GetProperty("Username")!.SetValue(global, "TestInvoker");
        SocketUser user = global;
        SocketTextChannel? channel = null;
        if (member)
        {
            var guild = (SocketGuild)New(typeof(SocketGuild), client, 123UL);
            channel = (SocketTextChannel)New(typeof(SocketTextChannel), client, 456UL, guild);
            var roles = new ConcurrentDictionary<ulong, SocketRole> { [991] = (SocketRole)New(typeof(SocketRole), guild, 991UL) };
            typeof(SocketGuild).GetField("_roles", Instance)!.SetValue(guild, roles);
            user = (SocketGuildUser)New(typeof(SocketGuildUser), guild, global);
            typeof(SocketGuildUser).GetField("_roleIds", Instance)!.SetValue(user, ImmutableArray.Create(991UL));
        }

        var create = typeof(SocketSlashCommand).GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!;
        var options = name == "discord-rank-check"
            ? """[{"name":"player","type":3,"value":"Fixture"}]"""
            : "[]";
        var json = $$"""
            {"id":"{{SnowflakeUtils.ToSnowflake(DateTimeOffset.UtcNow)}}","application_id":"888","type":2,
             "token":"synthetic-interaction","version":1,"channel_id":"456","guild_id":"123",
             "channel":{"id":"456","type":0,"name":"fixture","guild_id":"123"},
             "data":{"id":"987","name":"{{name}}","type":1,"options":{{options}} },"entitlements":[],"authorizing_integration_owners":{} }
            """;
        var api = typeof(DiscordSocketClient).GetProperty("ApiClient", Instance | BindingFlags.DeclaredOnly)!.GetValue(client)!;
        var serializer = (Newtonsoft.Json.JsonSerializer)api.GetType().GetProperty("Serializer", Instance)!.GetValue(api)!;
        using var reader = new JsonTextReader(new StringReader(json));
        var data = serializer.Deserialize(reader, create.GetParameters()[1].ParameterType);
        return (SocketSlashCommand)create.Invoke(null, [client, data, channel, user])!;
    }

    private sealed class Recorder(Scenario scenario) : IRestClient
    {
        public List<JsonElement> Packets { get; } = [];
        public List<string> Endpoints { get; } = [];
        public string? Csv { get; private set; }
        public string? FileName { get; private set; }
        public string[] Events { get; set; } = [];

        public void SetHeader(string key, string value) { }
        public void SetCancelToken(CancellationToken cancelToken) { }
        public void Dispose() { }

        public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken token, bool headerOnly,
            string reason, IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders) =>
            throw new InvalidOperationException("Unexpected empty request.");

        public Task<RestResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> parts,
            CancellationToken token, bool headerOnly, string reason, IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders)
        {
            var file = parts.Single(x => x.Key != "payload_json").Value;
            var stream = (Stream)file.GetType().GetProperty("Stream")!.GetValue(file)!;
            FileName = (string)file.GetType().GetProperty("Filename")!.GetValue(file)!;
            using var reader = new StreamReader(stream, leaveOpen: true);
            Csv = reader.ReadToEnd();
            return SendAsync(method, endpoint, (string)parts["payload_json"], token, headerOnly, reason, requestHeaders);
        }

        public Task<RestResponse> SendAsync(string method, string endpoint, string json, CancellationToken token, bool headerOnly,
            string reason, IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders)
        {
            Endpoints.Add(endpoint);
            Packets.Add(System.Text.Json.JsonSerializer.Deserialize<JsonElement>(json));
            var status = HttpStatusCode.OK;
            var response = """
                {"id":"333","channel_id":"456","author":{"id":"888","username":"FakeBot","discriminator":"0000","bot":true},
                 "content":"","type":0,"timestamp":"2026-01-01T00:00:00Z","embeds":[],"attachments":[],"mentions":[],"mention_roles":[]}
                """;
            if (endpoint.Contains("/callback"))
            {
                if (scenario == Scenario.LostAcknowledgement)
                    throw new InvalidOperationException("Synthetic failure after the callback was sent.");
                status = HttpStatusCode.NoContent;
            }
            else if (scenario == Scenario.RejectedUpload && Packets[^1].TryGetProperty("attachments", out _))
            {
                status = HttpStatusCode.BadRequest;
                response = """{"code":50035,"message":"synthetic rejection"}""";
            }
            return Task.FromResult(new RestResponse(status, [], new MemoryStream(Encoding.UTF8.GetBytes(response))));
        }
    }
}
