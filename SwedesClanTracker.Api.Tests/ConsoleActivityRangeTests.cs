using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwedesClanTracker.Api.Contracts;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Api.Services;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class ConsoleActivityRangeTests
{
    [Theory]
    // Consecutive local midnights in Stockholm, including both daylight-saving transitions.
    [InlineData("2026-03-29T00:00:00+01:00", "2026-03-30T00:00:00+02:00", 23)]
    [InlineData("2026-10-25T00:00:00+02:00", "2026-10-26T00:00:00+01:00", 25)]
    [InlineData("2026-12-11T00:00:00+01:00", "2026-12-12T00:00:00+01:00", 24)]
    public async Task Calendar_day_includes_last_fraction_but_not_next_midnight(string start, string end, int hours)
    {
        var from = DateTimeOffset.Parse(start).ToUniversalTime();
        var before = DateTimeOffset.Parse(end).ToUniversalTime();
        Assert.Equal(hours, (before - from).TotalHours);
        await using var app = CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        db.LifecycleEvents.AddRange(
            Row(1, from.AddTicks(-1)), Row(2, from), Row(3, from.AddHours(8)),
            Row(4, from.AddHours(12)), Row(5, before.AddHours(-2)), Row(6, before.AddTicks(-1)),
            Row(7, before), Row(8, before.AddHours(1)), Row(9, from.AddHours(12), "OPEN"));
        await db.SaveChangesAsync();

        var query = $"?status=DONE&source=sync&from={Uri.EscapeDataString(start)}&before={Uri.EscapeDataString(end)}";
        var result = await ReadActivityAsync(scope.ServiceProvider, query);
        Assert.Equal(["6", "5", "4", "3", "2"], result.Items.Select(x => x.EventId));

        // Explicit timestamps retain the existing inclusive upper bound.
        var inclusive = await ReadActivityAsync(scope.ServiceProvider, $"?from={Uri.EscapeDataString(end)}&to={Uri.EscapeDataString(end)}");
        Assert.Equal("7", Assert.Single(inclusive.Items).EventId);
    }

    [Fact]
    public async Task Caps_before_metadata_filters_and_reports_older_rows_even_when_no_match_is_returned()
    {
        await using var app = CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var at = DateTimeOffset.UtcNow;
        var older = Row(1, at);
        older.MetadataJson = """{"Source":"discord","TraceId":"older"}""";
        db.LifecycleEvents.AddRange(older, Row(2, at), Row(3, at), Row(4, at, "OPEN"));
        await db.SaveChangesAsync();

        var capped = await ReadActivityAsync(scope.ServiceProvider, "?status=DONE&take=2&source=discord&correlationId=older");
        Assert.Empty(capped.Items);
        Assert.Equal(0, capped.TotalCount);
        Assert.Equal(2, capped.WindowSize);
        Assert.True(capped.HasEarlierEvents);

        var full = await ReadActivityAsync(scope.ServiceProvider, "?status=DONE&take=3&source=discord&correlationId=older");
        Assert.Equal("1", Assert.Single(full.Items).EventId);
        Assert.Equal(1, full.TotalCount);
        Assert.Equal(3, full.WindowSize);
        Assert.False(full.HasEarlierEvents);
    }

    [Fact]
    public async Task Only_links_live_case_ids_even_with_a_date_cutoff_and_normalized_subjects()
    {
        await using var app = CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        var at = DateTimeOffset.UtcNow;
        var carrier = new Player { Username = "Carrier", LastSeen = at, Status = PlayerStatus.ACTIVE };
        db.Players.Add(carrier);
        await db.SaveChangesAsync();
        LifecycleEvent Signal(int id, string name, int days) => new()
        {
            Id = id, EventType = "WOM_ONLY_ACTION_REQUIRED", Status = "OPEN", PlayerId = carrier.Id,
            CreatedAt = at.AddDays(days), MetadataJson = JsonUtil.Serialize(new { Username = name })
        };
        var closed = Signal(1, "Closed", -1);
        closed.EventType = "TEMPLE_MISSING_ACTION_REQUIRED";
        closed.Status = "DONE";
        db.LifecycleEvents.AddRange(closed, Signal(2, "old name", -1), Signal(3, "old_name", 0),
            Signal(4, "other", -1), Signal(5, "other", -1));
        await db.SaveChangesAsync();
        var service = scope.ServiceProvider.GetRequiredService<ReadOnlyConsoleQueryService>();

        var all = await ReadActivityAsync(scope.ServiceProvider, "");
        var filtered = await ReadActivityAsync(scope.ServiceProvider, $"?before={Uri.EscapeDataString(at.ToString("O"))}");
        var overview = await service.GetOverviewAsync(CancellationToken.None);
        Assert.Equal(["wom-only:3", "wom-only:5"], all.Items.Select(x => x.CaseId).OfType<string>());
        Assert.Equal(["wom-only:3", "wom-only:5"], overview.RecentChanges.Select(x => x.CaseId).OfType<string>());
        Assert.Equal("wom-only:5", Assert.Single(filtered.Items.Select(x => x.CaseId).OfType<string>()));
        Assert.DoesNotContain("is open", all.Items.Single(x => x.EventId == "1").Evidence.Single(x => x.Label == "Observation").Value);
        foreach (var item in all.Items.Where(x => x.CaseId != null))
            Assert.NotNull(await service.GetReviewDetailAsync(item.CaseId!, CancellationToken.None));
    }

    [Fact]
    public async Task Failed_priority_request_is_visible_in_activity_without_reporting_a_success()
    {
        await using var app = CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
        db.LifecycleEvents.Add(new LifecycleEvent
        {
            PlayerId = 1, EventType = "PRIORITY_UPDATE_REQUEST", Status = "FAILED", CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = """{"FailedAttempts":3,"LastFailure":"NoStats","Outcome":"Failed","RequestedBy":"Tester"}"""
        });
        await db.SaveChangesAsync();

        var row = Assert.Single((await ReadActivityAsync(scope.ServiceProvider, "?status=FAILED")).Items);
        Assert.Equal("Priority update failed", row.Label);
        Assert.Equal("FAILED", row.Status);
        Assert.Equal("Tester", row.Actor);
        Assert.Contains(row.Evidence, x => x.Label == "Last attempt" && x.Value == "Temple returned no stats");
        Assert.Null(row.CaseId);
    }

    private static LifecycleEvent Row(int id, DateTimeOffset at, string status = "DONE") => new()
    {
        Id = id, CreatedAt = at, Status = status, EventType = "NEW_PLAYER", MetadataJson = """{"Source":"sync"}"""
    };

    // Exercise the real MVC binding/authorization/projection path without listening on a socket,
    // invoking application startup migrations or contacting a configured provider.
    private static WebApplication CreateApp()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<TrackerDbContext>(options => options.UseInMemoryDatabase(database));
        builder.Services.AddScoped<ReadOnlyConsoleQueryService>();
        builder.Services.AddControllers().AddApplicationPart(typeof(ReadOnlyConsoleController).Assembly);
        builder.Services.AddAuthorization();
        return builder.Build();
    }

    private static async Task<ConsoleActivityResponse> ReadActivityAsync(IServiceProvider services, string query)
    {
        var pipeline = new ApplicationBuilder(services)
            .UseRouting().UseAuthorization().UseEndpoints(endpoints => endpoints.MapControllers()).Build();
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Operator")], "fixture"))
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/app/console/activity";
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = body;
        await pipeline(context);
        Assert.Equal((int)HttpStatusCode.OK, context.Response.StatusCode);
        return JsonSerializer.Deserialize<ConsoleActivityResponse>(body.ToArray(), JsonSerializerOptions.Web)!;
    }
}
