using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using SwedesClanTracker.Core;
using SwedesClanTracker.Api.Services;

var options = new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService()
        ? AppContext.BaseDirectory
        : default
};
var builder = WebApplication.CreateBuilder(options);
builder.Host.UseWindowsService(options =>
{
    options.ServiceName = "SwedesClanTracker-Api";
});
builder.Services.AddSystemd();

Program.ConfigureServices(builder);
var app = builder.Build();
Program.ConfigureApp(app);
app.Run();

public partial class Program
{
    internal static void ConfigureServices(WebApplicationBuilder builder)
    {
        builder.Services.AddTrackerCore(builder.Configuration);
        builder.Services.AddScoped<ReadOnlyConsoleQueryService>();
        builder.Services.AddControllers().AddJsonOptions(o =>
        {
            o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddAuthorization();
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
        });
        builder.Services.AddOptions<AuthOptions>()
            .Bind(builder.Configuration.GetSection("Auth"))
            .Validate(static o => IsConfiguredCredential(o.Username), "Auth:Username must be set to a non-placeholder value.")
            .Validate(static o => IsConfiguredCredential(o.Password), "Auth:Password must be set to a non-placeholder value.")
            .ValidateOnStart();
    }

    private static bool IsConfiguredCredential(string? value)
    {
        // Reject copied or swapped examples in either field without changing the value used at login.
        var candidate = value?.Trim();
        return !string.IsNullOrEmpty(candidate)
            && !candidate.Equals("CHANGE_ME", StringComparison.OrdinalIgnoreCase)
            && !candidate.Equals("YOUR_ADMIN_USER", StringComparison.OrdinalIgnoreCase)
            && !candidate.Equals("YOUR_ADMIN_PASS", StringComparison.OrdinalIgnoreCase);
    }

    internal static void ConfigureApp(WebApplication app)
    {
        // ValidateOnStart runs after ConfigureApp. Validate the login options before touching the database.
        _ = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TrackerDbContext>();
            db.Database.Migrate();
        }

        app.UseForwardedHeaders();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();

        app.MapPost("/api/auth/login", async ([FromBody] LoginRequest req, HttpContext ctx, IOptions<AuthOptions> authOptions) =>
        {
            var user = authOptions.Value.Username;
            var pass = authOptions.Value.Password;
            if (req.Username != user || req.Password != pass) return Results.Unauthorized();
            var claims = new[] { new Claim(ClaimTypes.Name, req.Username), new Claim(ClaimTypes.Role, "Admin") };
            var id = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(id));
            return Results.Ok();
        });

        app.MapPost("/api/auth/logout", [Authorize] async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            // The typed result identifies this bodyless endpoint as an API for cookie challenges.
            return TypedResults.Ok();
        });
    }
}

public record LoginRequest(string Username, string Password);
public class AuthOptions { public string Username { get; set; } = ""; public string Password { get; set; } = ""; }
