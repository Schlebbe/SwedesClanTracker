using System.Net;
using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Core.Tests;

[Collection("WiseOldManClient")]
public class WiseOldManNameChangeTests
{
    private const string Recorded = """
        [{"id":1258532,"playerId":568453,"oldName":"alkolistt","newName":"acrophy","status":"approved","reviewContext":null,
          "resolvedAt":"2026-12-01T00:12:33.558Z","createdAt":"2026-12-01T00:11:59.650Z","updatedAt":"2026-12-01T00:12:33.559Z"}]
        """;

    [Fact]
    public async Task Lookup_reads_the_recorded_change()
    {
        var handler = new Handler(HttpStatusCode.OK, Recorded);
        var change = Assert.Single(await Client(handler, 9101).FindNameChangesAsync("Two_Words", default));
        Assert.Equal((1258532L, 568453L, "alkolistt", "acrophy", true), (change.Id, change.PlayerId, change.OldName, change.NewName, change.IsApproved));
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T00:12:33.558Z"), change.At);
        Assert.Equal("GET /v2/names?username=Two%20Words&limit=50", Assert.Single(handler.Requests));
    }

    [Theory]
    [InlineData(1, 0, 50, 1)] // Fifty names that start the same way hide it on the first page.
    [InlineData(1, 30, 50, 0)] // Older than any rename we look for, so one request is enough.
    [InlineData(1, 0, 500, 3)] // Never more than four requests.
    public async Task Short_name_is_followed_past_the_first_page(int id, int daysOld, int others, int extraRequests)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-daysOld);
        var rows = Enumerable.Range(1, others).Select(x => (Id: 1000L + x, Old: $"zamorak{x}", New: $"other{x}", At: at.AddMinutes(-x)))
            .Append((Id: id, Old: "zam", New: "zam two", At: at.AddMinutes(-others - 1))).ToList();
        var handler = new Handler(HttpStatusCode.OK, "") { Rows = rows };
        var found = await Client(handler, 9105).FindNameChangesAsync("Zam", default);
        Assert.Equal(extraRequests + 1, handler.Requests.Count);
        Assert.Equal(extraRequests == 1, found.Any(x => x.Id == id));
        Assert.Equal(found.Count, found.Select(x => x.Id).Distinct().Count());
        if (extraRequests > 0) Assert.Equal("GET /v2/names?username=Zam&limit=50&offset=50", handler.Requests[1]);
    }

    private static readonly DateTimeOffset Start = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static WomNameChange Change(long player, string old, string next, int day) =>
        new(day, old, next, "approved", Start.AddDays(day), Start.AddDays(day)) { PlayerId = player };

    [Fact]
    public void Owner_of_a_name_is_told_apart_from_whoever_had_it_before()
    {
        // Four real changes by one player within three months. Somebody else then takes two of the names.
        WomNameChange[] history =
        [
            Change(1, "yannickh", "pog tank", 17), Change(1, "pog tank", "lampitt", 26), Change(1, "lampitt", "urghh fml", 49),
            Change(1, "urghh fml", "sur", 98), Change(2, "stranger", "pog tank", 27), Change(3, "other", "lampitt", 50)
        ];
        Assert.Equal("lampitt", Assert.Single(WomNameChanges.Away(history, "Pog tank")).NewName);
        Assert.Equal("urghh fml", Assert.Single(WomNameChanges.Away(history, "Lampitt")).NewName);
        Assert.Equal(2, WomNameChanges.Into(history, "Pog tank")!.PlayerId);
        Assert.False(WomNameChanges.ChangedBack(history, "Pog tank", "Sur"));

        Assert.True(WomNameChanges.ChangedBack([.. history, Change(1, "sur", "urghh fml", 99)], "Urghh Fml", "Sur"));
        Assert.Empty(WomNameChanges.Away([.. history, Change(1, "sur", "urghh fml", 99)], "Urghh Fml"));
        // WOM only knows how they once got the first name. That is not a change back to it.
        Assert.False(WomNameChanges.ChangedBack([Change(1, "even older", "yannickh", 1)], "YannickH", "Pog tank"));
        // How they got the name long ago is not a change back to it, even when WOM missed the change since.
        var got = Change(1, "acrophy", "alkolistt", 1);
        Assert.False(WomNameChanges.ChangedBack([got], "Alkolistt", "Acrophy", got.At.AddDays(1)));
        Assert.True(WomNameChanges.ChangedBack([got], "Alkolistt", "Acrophy", got.At));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "[{\"id\":1}]")]
    [InlineData(HttpStatusCode.OK, "[null]")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.BadGateway, "[]")]
    public async Task Unreadable_answer_is_not_the_same_as_no_record(HttpStatusCode status, string body) =>
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(new Handler(status, body), 9102).FindNameChangesAsync("Name", default));

    [Fact]
    public async Task Rate_limit_stops_every_later_request()
    {
        var handler = new Handler(HttpStatusCode.TooManyRequests, "");
        var client = Client(handler, 9103);
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => client.FindNameChangesAsync("Name", default));
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => client.FindNameChangesAsync("Name", default));
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => client.SubmitNameChangeAsync("Old", "New", default));
        await Assert.ThrowsAsync<WiseOldManRateLimitException>(() => client.GetMemberRolesFreshAsync(default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, true, true)]
    [InlineData(HttpStatusCode.BadRequest, false, true)] // Not tracked, or already submitted.
    [InlineData(HttpStatusCode.ServiceUnavailable, false, false)]
    public async Task Submission_sends_only_the_two_names(HttpStatusCode status, bool accepted, bool final)
    {
        var handler = new Handler(status, "{\"message\":\"text\"}");
        var result = await Client(handler, 9104).SubmitNameChangeAsync("Wallnero", "Ollon Glans", default);
        Assert.Equal((accepted, final), (result.Accepted, result.Final));
        Assert.Equal("""POST /v2/names {"oldName":"Wallnero","newName":"Ollon Glans"}""", Assert.Single(handler.Requests));
    }

    private static WiseOldManClient Client(HttpMessageHandler handler, int groupId) => new(new HttpClient(handler),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WiseOldMan:GroupId"] = groupId.ToString(), ["WiseOldMan:VerificationCode"] = "secret-code"
        }).Build());

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<(long Id, string Old, string New, DateTimeOffset At)>? Rows { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.wiseoldman.net", request.RequestUri!.Host);
            Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct))}".Trim());
            if (Rows is null) return new(status) { Content = new StringContent(body) };
            var offset = System.Text.RegularExpressions.Regex.Match(request.RequestUri.Query, @"offset=(\d+)");
            return new(status)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(
                    Rows.Skip(offset.Success ? int.Parse(offset.Groups[1].Value) : 0).Take(50).Select(x =>
                        new { id = x.Id, playerId = x.Id, oldName = x.Old, newName = x.New, status = "approved", createdAt = x.At, resolvedAt = x.At })))
            };
        }
    }
}
