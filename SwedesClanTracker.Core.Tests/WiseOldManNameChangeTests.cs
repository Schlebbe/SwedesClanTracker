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
        Assert.Equal((1258532L, "alkolistt", "acrophy", true), (change.Id, change.OldName, change.NewName, change.IsApproved));
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T00:12:33.558Z"), change.At);
        Assert.Equal("GET /v2/names?username=Two%20Words&limit=50", Assert.Single(handler.Requests));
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
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.wiseoldman.net", request.RequestUri!.Host);
            Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct))}".Trim());
            return new(status) { Content = new StringContent(body) };
        }
    }
}
