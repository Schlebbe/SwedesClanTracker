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
