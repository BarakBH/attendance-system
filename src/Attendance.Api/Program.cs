using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Attendance.Api;
using Attendance.Api.Endpoints;
using Attendance.Api.Security;
using Attendance.Application;
using Attendance.Application.Abstractions;
using Attendance.Domain.Common;
using Attendance.Infrastructure;
using Attendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;

var builder = WebApplication.CreateBuilder(args);

// Fail fast if the Europe/Zurich tz rules are unavailable (e.g. container without tzdata).
_ = ZurichTime.Info;

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.UseUtcTimestamp = true;
    });
}

builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
    {
        context.ProblemDetails.Extensions["traceId"] = Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;

        // Framework-level request errors (unparseable route/query values, malformed JSON bodies) get the same
        // stable code as application validation errors, with a generic detail that leaks no internals.
        if (context.Exception is BadHttpRequestException)
        {
            context.ProblemDetails.Detail = "The request is malformed or contains an invalid value.";
        }

        if (context.ProblemDetails.Status == StatusCodes.Status400BadRequest && !context.ProblemDetails.Extensions.ContainsKey("code"))
        {
            context.ProblemDetails.Extensions["code"] = "request.invalid";
        }
    });

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddSingleton<AttendanceMetrics>();
builder.Services.AddScoped<CurrentEmployeeAccessor>();
builder.Services.AddScoped<ICurrentEmployeeAccessor>(sp => sp.GetRequiredService<CurrentEmployeeAccessor>());

// Cookies are always Secure, except for an explicit, Development-only relaxation that allows the local
// plain-HTTP setup (Vite proxy -> http://localhost:5080). Refused in every other environment.
var allowInsecureCookies = builder.Configuration.GetValue<bool>("Security:AllowInsecureDevelopmentCookies");
if (allowInsecureCookies && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException("Security:AllowInsecureDevelopmentCookies may only be enabled in the Development environment.");
}

var cookieSecurePolicy = allowInsecureCookies ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

// Authentication: ASP.NET Core Identity application cookie (D3).
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "attendance.auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = cookieSecurePolicy;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    // API semantics: status codes instead of login/access-denied redirects.
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});
builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromMinutes(5));

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-XSRF-TOKEN";
    options.Cookie.Name = "attendance.antiforgery";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = cookieSecurePolicy;
    options.Cookie.SameSite = SameSiteMode.Strict;
});

builder.Services.AddScoped<IAuthorizationHandler, ActiveEmployeeHandler>();
builder.Services.AddAuthorizationBuilder().AddAttendancePolicies();

var loginPermitLimit = builder.Configuration.GetValue("RateLimiting:LoginPermitsPerMinute", 10);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AuthEndpoints.LoginRateLimitPolicy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = loginPermitLimit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

builder.Services.AddHealthChecks().AddDbContextCheck<AttendanceDbContext>("database", tags: ["ready"]);
builder.Services.AddOpenApi();

var app = builder.Build();

// BadHttpRequestException (binding/parsing failures) is a client error, not a 500.
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError,
});
app.UseStatusCodePages();

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        // Responses contain personal and attendance data: never store them in browser or proxy caches.
        headers.CacheControl = "no-store";
    }
    else
    {
        // The hosted SPA (D17) loads only same-origin scripts, styles and API calls; no inline code.
        headers.ContentSecurityPolicy = StaticHosting.ContentSecurityPolicy;
    }

    await next(context);
});

if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

// Compiled SPA from wwwroot (container image). Served before authentication, so asset requests cause no membership
// lookups. No SPA fallback: the SPA uses hash navigation, so unknown paths (including /api/...) stay 404 ProblemDetails.
// Without a wwwroot (local development with Vite) these middlewares do nothing.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = StaticHosting.ApplyCacheHeaders });

app.UseAuthentication();
app.UseMiddleware<CurrentEmployeeMiddleware>();
app.UseAuthorization();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

var api = app.MapGroup("/api").AddEndpointFilter<AntiforgeryValidationFilter>();
api.MapAuthEndpoints();
api.MapAttendanceEndpoints();
api.MapEmployeeEndpoints();

await app.Services.InitializeDatabaseAsync(app.Configuration, app.Environment);

await app.RunAsync();

/// <summary>Entry point; partial declaration exposes it to WebApplicationFactory in integration tests.</summary>
public partial class Program;
