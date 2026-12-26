using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NLog;
using NLog.Web;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;
using WingKitty.Api.Endpoints;
using WingKitty.Api.Endpoints.System;
using WingKitty.Core;
using WingKitty.Core.Data;
using WingKitty.Core.Options;

var builder = WebApplication.CreateBuilder(args);

// Support mounted container/Kubernetes secrets via KeyPerFile (avoids plaintext ENV secrets)
var secretsDir = builder.Configuration["WingKitty:Security:SecretsDir"];
if (!string.IsNullOrWhiteSpace(secretsDir) && Directory.Exists(secretsDir))
    builder.Configuration.AddKeyPerFile(secretsDir, optional: true, reloadOnChange: true);

// Configure NLog 6 from appsettings.json (structured JSON in production, concise console in dev)
builder.Logging.ClearProviders();
builder.Host.UseNLog();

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

builder.Services.AddWingKittyCore(
    builder.Configuration,
    persistDataProtectionKeys: !builder.Environment.IsEnvironment("Testing"));
builder.Services.AddOpenApi("v1");
builder.Services.AddProblemDetails();

var dbConnectionString = builder.Configuration.ResolveDatabaseConnectionString();

builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddNpgSql(dbConnectionString, name: "postgresql", tags: ["ready"]);

var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
var otlpEnabled = !options.Network.AirGap && !string.IsNullOrWhiteSpace(otlpEndpoint);

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("WingKitty"))
    .WithMetrics(m =>
    {
        m.AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddPrometheusExporter();

        if (otlpEnabled)
            m.AddOtlpExporter();
    })
    .WithTracing(t =>
    {
        t.AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();

        if (sentryEnabled)
            t.AddSentryOtlpExporter(sentryDsn!);

        if (otlpEnabled)
            t.AddOtlpExporter();
    });

// Register vertical Minimal API endpoint modules
builder.Services.AddSingleton<IEndpointModule, SystemEndpoints>();

var app = builder.Build();

try
{
    // Support dedicated init-container migration mode: `wingkitty-server --migrate-only`
    var migrateOnly = args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase);
    if (migrateOnly || options.Database.AutoMigrate)
    {
        var shouldMigrate = migrateOnly || !string.Equals(
            builder.Configuration["WingKitty:Database:SkipStartupMigration"],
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

    app.UseExceptionHandler();

    app.MapHealthChecks("/healthz", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("live"),
    });

    app.MapHealthChecks("/readyz", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready"),
    });

    app.MapPrometheusScrapingEndpoint("/metrics");

    app.MapOpenApi("/openapi/{documentName}.json");
    if (app.Environment.IsDevelopment())
        app.MapScalarApiReference("/scalar");

    foreach (var module in app.Services.GetServices<IEndpointModule>())
        module.MapEndpoints(app);

    // Serve embedded Nuxt 4 SPA from wwwroot without intercepting API, WinGet, or ops paths
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapFallback(async context =>
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/s/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/dl/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/openapi/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/healthz", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/readyz", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var indexPath = Path.Combine(app.Environment.WebRootPath ?? string.Empty, "index.html");
        if (!File.Exists(indexPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsync("WingKitty SPA assets are not built yet. Run `yarn --cwd web generate`.");
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(indexPath);
    });

    await app.RunAsync();
}
finally
{
    LogManager.Shutdown();
}

public partial class Program;
