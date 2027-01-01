using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using NLog;
using NLog.Web;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Quartz.Diagnostics;
using Scalar.AspNetCore;
using WingKitty.Api.Endpoints;
using WingKitty.Api.Endpoints.Downloads;
using WingKitty.Api.Endpoints.Management;
using WingKitty.Api.Endpoints.Management.Audit;
using WingKitty.Api.Endpoints.Management.Feeds;
using WingKitty.Api.Endpoints.Management.GitOps;
using WingKitty.Api.Endpoints.Management.Notifications;
using WingKitty.Api.Endpoints.Management.Packages;
using WingKitty.Api.Endpoints.Management.Rbac;
using WingKitty.Api.Endpoints.System;
using WingKitty.Api.Endpoints.Uploads;
using WingKitty.Api.Endpoints.Management.Upstream;
using WingKitty.Api.Endpoints.Management.Watchers;
using WingKitty.Api.Endpoints.WinGet;
using WingKitty.Api.Infrastructure;
using WingKitty.Api.Middleware;
using WingKitty.Core;
using WingKitty.Core.Data;
using WingKitty.Core.Features.Auth;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using IPNetwork = System.Net.IPNetwork;

var builder = WebApplication.CreateBuilder(args);

// Support mounted container/Kubernetes secrets via KeyPerFile (avoids plaintext ENV secrets)
var secretsDir = builder.Configuration["WingKitty:Security:SecretsDir"];
if (!string.IsNullOrWhiteSpace(secretsDir) && Directory.Exists(secretsDir))
    builder.Configuration.AddKeyPerFile(secretsDir, optional: true, reloadOnChange: true);

var isTesting = builder.Environment.IsEnvironment("Testing");
var useNLog = !isTesting && !string.Equals(
    builder.Configuration["WingKitty:Logging:DisableNLog"],
    "true",
    StringComparison.OrdinalIgnoreCase);

// Configure NLog 6 from appsettings.json (structured JSON in production, concise console in dev)
if (useNLog)
{
    builder.Logging.ClearProviders();
    builder.Host.UseNLog();
}

var options = builder.Configuration.GetSection(WingKittyOptions.SectionName).Get<WingKittyOptions>() ?? new();
var sentryDsn = options.Observability.Sentry.Dsn;
var sentryEnabled = !options.Network.AirGap && !string.IsNullOrWhiteSpace(sentryDsn);

if (sentryEnabled)
{
    builder.WebHost.UseSentry(sentry =>
    {
        sentry.Dsn = sentryDsn;
        sentry.Environment = options.Observability.Sentry.Environment ?? builder.Environment.EnvironmentName;
        sentry.TracesSampleRate = options.Observability.Sentry.TracesSampleRate;
        sentry.SendDefaultPii = options.Observability.Sentry.SendDefaultPii;
        sentry.DisableSentryHttpMessageHandler = true;
        sentry.UseOtlp();
    });
}

var enableBackgroundJobs = !isTesting && !string.Equals(
    builder.Configuration["WingKitty:BackgroundJobs:Enabled"],
    "false",
    StringComparison.OrdinalIgnoreCase);

builder.Services.AddWingKittyCore(
    builder.Configuration,
    persistDataProtectionKeys: !isTesting,
    enableBackgroundJobs);

// Management API JSON (camelCase + string enums); WinGet REST endpoints use isolated WinGetJsonContext.
builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddOpenApi("v1");
builder.Services.AddValidation();
builder.Services.AddSingleton<IProblemDetailsWriter, ManagementValidationProblemWriter>();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<WingKittyExceptionHandler>();

builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
{
    forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    forwarded.ForwardLimit = 2;
    foreach (var cidr in options.Network.KnownProxyNetworks.Where(c => !string.IsNullOrWhiteSpace(c)))
    {
        if (IPNetwork.TryParse(cidr.Trim(), out var network))
        {
            forwarded.KnownIPNetworks.Add(network);
        }
        else
        {
            LogManager.GetCurrentClassLogger().Warn(
                "Ignoring invalid CIDR entry '{Cidr}' in WingKitty:Network:KnownProxyNetworks.", cidr.Trim());
        }
    }
});

// Protect password verification (Argon2id 64 MiB/call) against brute-force and memory-exhaustion DoS
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.OnRejected = async (ctx, ct) =>
    {
        ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        var path = ctx.HttpContext.Request.Path;
        var message = path.StartsWithSegments("/api/v1/gitops/webhooks", StringComparison.OrdinalIgnoreCase)
            ? "Too many webhook requests. Please wait and try again."
            : path.StartsWithSegments("/api/v1/watchers/test-regex", StringComparison.OrdinalIgnoreCase)
                ? "Too many regex test requests. Please wait and try again."
                : path.StartsWithSegments("/api/v1/link-health", StringComparison.OrdinalIgnoreCase) ||
                  (path.Value?.EndsWith("/check-links", StringComparison.OrdinalIgnoreCase) ?? false)
                    ? "Too many link health check requests. Please wait and try again."
                    : "Too many authentication attempts. Please wait and try again.";
        await ctx.HttpContext.Response.WriteAsJsonAsync(
            new ApiErrorResponse(
                "rate_limited",
                message,
                null,
                ctx.HttpContext.TraceIdentifier),
            ct);
    };

    limiter.AddPolicy("auth", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 15,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });

    limiter.AddPolicy("webhook", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"wh:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 30,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });

    limiter.AddPolicy("watcher-test", httpContext =>
    {
        var key = httpContext.User.GetUserId()?.ToString("D")
                  ?? httpContext.Connection.RemoteIpAddress?.ToString()
                  ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"wt:{key}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });

    limiter.AddPolicy("link-health", httpContext =>
    {
        var userId = httpContext.User.GetUserId();
        var partitionKey = userId.HasValue
            ? $"lh:user:{userId.Value:N}"
            : $"lh:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});

// Authentication: DataProtection-backed Cookie + optional OIDC (Authentik / Keycloak)
var authBuilder = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(cookie =>
    {
        cookie.Cookie.Name = "wingkitty.session";
        cookie.Cookie.HttpOnly = true;
        cookie.Cookie.SameSite = SameSiteMode.Lax;
        cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        cookie.SlidingExpiration = true;
        cookie.ExpireTimeSpan = TimeSpan.FromHours(Math.Clamp(options.Auth.SessionCookieExpireHours, 1, 720));
        cookie.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return ctx.Response.WriteAsJsonAsync(
                    new ApiErrorResponse("unauthorized", "Authentication is required.", null,
                        ctx.HttpContext.TraceIdentifier));
            }

            ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    });

var oidc = options.Auth.Oidc;
if (oidc.Enabled && !string.IsNullOrWhiteSpace(oidc.Authority) && !string.IsNullOrWhiteSpace(oidc.ClientId))
{
    authBuilder.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, cfg =>
    {
        cfg.Authority = oidc.Authority;
        cfg.ClientId = oidc.ClientId;
        cfg.ClientSecret = oidc.ClientSecret;
        cfg.ResponseType = OpenIdConnectResponseType.Code;
        cfg.UsePkce = true;
        cfg.SaveTokens = false;
        cfg.GetClaimsFromUserInfoEndpoint = true;
        cfg.CallbackPath = "/api/v1/auth/oidc/callback";
        cfg.SignedOutCallbackPath = "/api/v1/auth/oidc/signout-callback";
        cfg.Scope.Add("openid");
        cfg.Scope.Add("profile");
        cfg.Scope.Add("email");

        cfg.Events = new OpenIdConnectEvents
        {
            OnTokenValidated = async ctx =>
            {
                var principal = ctx.Principal;
                if (principal is null)
                {
                    ctx.Fail("OIDC provider returned an empty principal.");
                    return;
                }

                var sub = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                          ?? principal.FindFirstValue("sub");
                if (string.IsNullOrWhiteSpace(sub))
                {
                    ctx.Fail("OIDC token is missing required 'sub' claim.");
                    return;
                }

                var username = principal.FindFirstValue(oidc.UsernameClaim)
                               ?? principal.FindFirstValue(ClaimTypes.Name)
                               ?? principal.FindFirstValue(ClaimTypes.Email)
                               ?? sub;
                var email = principal.FindFirstValue(ClaimTypes.Email) ?? principal.FindFirstValue("email");
                var displayName = principal.FindFirstValue("name") ?? username;
                var groups = ExtractGroupClaims(principal, oidc.GroupsClaim);

                var authService = ctx.HttpContext.RequestServices.GetRequiredService<AuthService>();
                var synced = await authService.SyncOidcUserAsync(
                    sub, username, email, displayName, groups, ctx.HttpContext.RequestAborted);

                ctx.Principal = AuthClaims.CreatePrincipal(synced);
            },
        };
    });
}

builder.Services.AddAuthorization();

builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddNpgSql(
        sp => sp.GetRequiredService<IConfiguration>().ResolveDatabaseConnectionString(),
        name: "postgresql",
        tags: ["ready"]);

var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
var otlpEnabled = !options.Network.AirGap && !string.IsNullOrWhiteSpace(otlpEndpoint);

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("WingKitty"))
    .WithMetrics(m =>
    {
        m.AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddMeter(QuartzInstrumentation.MeterName)
            .AddPrometheusExporter();

        if (otlpEnabled)
            m.AddOtlpExporter();
    })
    .WithTracing(t =>
    {
        t.AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddSource(QuartzInstrumentation.ActivitySourceName);

        if (sentryEnabled)
            t.AddSentryOtlpExporter(sentryDsn!);

        if (otlpEnabled)
            t.AddOtlpExporter();
    });

// Register vertical Minimal API endpoint modules
builder.Services.AddSingleton<IEndpointModule, SystemEndpoints>();
builder.Services.AddSingleton<IEndpointModule, AuthEndpoints>();
builder.Services.AddSingleton<IEndpointModule, RolesEndpoints>();
builder.Services.AddSingleton<IEndpointModule, GroupsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, UsersEndpoints>();
builder.Services.AddSingleton<IEndpointModule, RoleBindingsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, FeedsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, VirtualFeedsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, FeedTokensEndpoints>();
builder.Services.AddSingleton<IEndpointModule, FeedOnboardingEndpoints>();
builder.Services.AddSingleton<IEndpointModule, PackageCatalogEndpoints>();
builder.Services.AddSingleton<IEndpointModule, PackageLifecycleEndpoints>();
builder.Services.AddSingleton<IEndpointModule, OverlayEndpoints>();
builder.Services.AddSingleton<IEndpointModule, ApprovalsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, CiPushEndpoints>();
builder.Services.AddSingleton<IEndpointModule, DashboardEndpoints>();
builder.Services.AddSingleton<IEndpointModule, AuditEndpoints>();
builder.Services.AddSingleton<IEndpointModule, NotificationsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, UpstreamEndpoints>();
builder.Services.AddSingleton<IEndpointModule, WatchersEndpoints>();
builder.Services.AddSingleton<IEndpointModule, LinkHealthEndpoints>();
builder.Services.AddSingleton<IEndpointModule, GitOpsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, UploadsEndpoints>();
builder.Services.AddSingleton<IEndpointModule, DownloadEndpoints>();
builder.Services.AddSingleton<IEndpointModule, WinGetEndpoints>();

var app = builder.Build();

try
{
    // Support dedicated init-container migration mode: `wingkitty-server --migrate-only`
    var runtimeOptions = app.Services.GetRequiredService<IOptions<WingKittyOptions>>().Value;
    var migrateOnly = args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase);
    if (migrateOnly || runtimeOptions.Database.AutoMigrate)
    {
        var shouldMigrate = migrateOnly || !string.Equals(
            app.Configuration["WingKitty:Database:SkipStartupMigration"],
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (shouldMigrate && (migrateOnly || !app.Environment.IsEnvironment("Testing")))
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseMigrator");
            await DatabaseMigrator.MigrateAsync(db, logger);
        }

        if (migrateOnly)
            return;
    }

    if (!app.Environment.IsEnvironment("Testing"))
    {
        await using var scope = app.Services.CreateAsyncScope();
        var authService = scope.ServiceProvider.GetRequiredService<AuthService>();
        await authService.EnsureBootstrapAdminAsync();
    }

    app.UseForwardedHeaders();
    app.UseExceptionHandler();

    // Serve embedded Nuxt 4 SPA static files BEFORE UseRouting() so MapFallback("{*path}")
    // never pre-matches real files (/_nuxt/*, /favicon.ico) and causes StaticFileMiddleware to skip them.
    app.UseDefaultFiles();
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            var reqPath = ctx.Context.Request.Path.Value ?? string.Empty;
            if (reqPath.StartsWith("/_nuxt/", StringComparison.Ordinal))
                ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            else if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        },
    });

    app.UseRouting();
    app.UseRateLimiter();
    app.UseMiddleware<WinGetAuthMiddleware>();
    app.UseAuthentication();
    app.UseAuthorization();

    app.MapHealthChecks("/healthz", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("live"),
    });

    app.MapHealthChecks("/readyz", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready"),
    });

    app.MapPrometheusScrapingEndpoint("/metrics");

    var enableOpenApi = app.Environment.IsDevelopment() ||
                        app.Environment.IsEnvironment("Testing") ||
                        runtimeOptions.Observability.EnableOpenApi;
    if (enableOpenApi)
        app.MapOpenApi("/openapi/{documentName}.json");

    if (app.Environment.IsDevelopment())
        app.MapScalarApiReference("/scalar");

    foreach (var module in app.Services.GetServices<IEndpointModule>())
        module.MapEndpoints(app);

    // Use explicit "{*path}" instead of the default "{*path:nonfile}" constraint so deep links
    // containing dots (e.g. /feeds/{slug}/packages/Contoso.Agent) resolve to the SPA on hard refresh.
    app.MapFallback("{*path}", async context =>
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if ((!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)) ||
            path.StartsWith("/_nuxt/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/s/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/dl/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/openapi/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/healthz", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/readyz", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var webRoot = app.Environment.WebRootPath;
        var indexPath = string.IsNullOrEmpty(webRoot) ? string.Empty : Path.Combine(webRoot, "index.html");
        if (!File.Exists(indexPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsync("WingKitty SPA assets are not built yet. Run `yarn --cwd web generate`.");
            return;
        }

        context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(indexPath);
    });

    await app.RunAsync();
}
finally
{
    if (useNLog)
        LogManager.Shutdown();
}

static IReadOnlyCollection<string> ExtractGroupClaims(ClaimsPrincipal principal, string claimType)
{
    var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var claim in principal.FindAll(claimType))
    {
        var raw = claim.Value.Trim();
        if (string.IsNullOrEmpty(raw))
            continue;

        if (raw.StartsWith('[') && raw.EndsWith(']'))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<string[]>(raw);
                if (parsed is not null)
                {
                    results.UnionWith(parsed.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()));
                    continue;
                }
            }
            catch (JsonException)
            {
                // Fall through and treat as single literal group name
            }
        }

        results.Add(raw);
    }

    return results;
}

public partial class Program;
