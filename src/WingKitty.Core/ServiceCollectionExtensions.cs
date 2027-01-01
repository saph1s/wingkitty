using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Quartz;
using WingKitty.Analyzers;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Auth;
using WingKitty.Core.Features.Dashboard;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.GitOps;
using WingKitty.Core.Features.LinkHealth;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Overlays;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Features.Watchers;
using WingKitty.Core.Features.WinGetSearch;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using WingKitty.Core.Storage;

namespace WingKitty.Core;

public static class ServiceCollectionExtensions
{
    private const string DefaultLocalConnectionString =
        "Host=localhost;Port=5432;Database=wingkitty;Username=wingkitty";

    extension(IConfiguration configuration)
    {
        public string ResolveDatabaseConnectionString()
        {
            var configured = configuration["WingKitty:Database:ConnectionString"];
            if (!string.IsNullOrWhiteSpace(configured))
                return configured;

            return configuration.GetConnectionString("Default") ?? DefaultLocalConnectionString;
        }
    }

    extension(IServiceCollection services)
    {
        public IServiceCollection AddWingKittyCore(
            IConfiguration configuration,
            bool persistDataProtectionKeys = true,
            bool enableBackgroundJobs = true)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<IValidateOptions<WingKittyOptions>, WingKittyOptionsValidator>();
            services.AddOptionsWithValidateOnStart<WingKittyOptions>()
                .Bind(configuration.GetSection(WingKittyOptions.SectionName));

            services.AddHybridCache(cache =>
            {
                cache.MaximumPayloadBytes = 4 * 1024 * 1024;
                cache.DefaultEntryOptions = new HybridCacheEntryOptions
                {
                    Expiration = TimeSpan.FromMinutes(5),
                    LocalCacheExpiration = TimeSpan.FromMinutes(2),
                };
            });

            services.AddDbContext<AppDbContext>((sp, db) =>
            {
                var connectionString = sp.GetRequiredService<IConfiguration>().ResolveDatabaseConnectionString();
                db.UseNpgsql(connectionString, npgsql =>
                {
                    npgsql.SetPostgresVersion(18, 0);
                    npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                });
            });

            // Cryptography & security
            services.AddSingleton<MasterKekProvider>();
            services.AddSingleton<KekXmlEncryptor>();
            services.AddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
            services.AddSingleton<IEnvelopeEncryptor, EnvelopeEncryptor>();
            services.AddScoped<ISigningKeyProvider, PqcSigningKeyProvider>();

            var dataProtection = services.AddDataProtection()
                .SetApplicationName("WingKitty")
                .SetDefaultKeyLifetime(TimeSpan.FromDays(90));

            if (persistDataProtectionKeys)
            {
                dataProtection.PersistKeysToDbContext<AppDbContext>();
                services.AddOptions<KeyManagementOptions>()
                    .Configure<MasterKekProvider, KekXmlEncryptor>((km, kekProvider, xmlEncryptor) =>
                    {
                        if (kekProvider.HasExternalKek)
                            km.XmlEncryptor = xmlEncryptor;
                    });
            }
            else
            {
                dataProtection.UseEphemeralDataProtectionProvider();
            }

            // Storage CAS, delivery, analyzers & chunked uploads
            services.AddSingleton(sp =>
            {
                var secOpts = sp.GetRequiredService<IOptions<WingKittyOptions>>().Value.Security;
                return new BinaryAnalyzerRegistry(new AuthenticodeTrustOptions(
                    secOpts.TrustedAuthenticodeRootPaths,
                    secOpts.CheckAuthenticodeRevocation));
            });
            services.AddSingleton<LocalFsBlobStore>();
            services.AddSingleton<S3BlobStore>();
            services.AddSingleton<IBlobStore>(sp =>
            {
                var storageOptions = sp.GetRequiredService<IOptions<WingKittyOptions>>().Value.Storage;
                return storageOptions.Provider == BlobStorageProvider.S3
                    ? sp.GetRequiredService<S3BlobStore>()
                    : sp.GetRequiredService<LocalFsBlobStore>();
            });
            services.AddScoped<BlobRegistryService>();
            services.AddScoped<BlobAnalysisService>();
            services.AddScoped<MsiRepackageService>();
            services.AddScoped<IDownloadUrlGenerator, DownloadUrlGenerator>();
            services.AddScoped<DownloadStatsService>();
            services.AddScoped<UploadService>();

            // Auth, RBAC, Feeds, Packages, Governance, Audit, Notifications & WinGet Search
            services.AddScoped<IRbacService, RbacService>();
            services.AddScoped<RoleService>();
            services.AddScoped<GroupService>();
            services.AddScoped<UserService>();
            services.AddScoped<RoleBindingService>();
            services.AddScoped<AuthService>();
            services.AddScoped<FeedService>();
            services.AddScoped<VirtualFeedService>();
            services.AddScoped<FeedTokenService>();
            services.AddSingleton<GpoOnboardingService>();
            services.AddScoped<PackageQueryService>();
            services.AddScoped<PackagePublishService>();
            services.AddScoped<PackageLifecycleService>();
            services.AddScoped<PackagePromotionService>();
            services.AddScoped<ApprovalsQueryService>();
            services.AddScoped<CorporateOverlayService>();
            services.AddScoped<WinGetPkgsManifestFetcher>();
            services.AddScoped<UpstreamSyncService>();
            services.AddScoped<UpstreamMirrorService>();
            services.AddScoped<IReleaseProvider, GitHubReleaseProvider>();
            services.AddScoped<IReleaseProvider, GitLabReleaseProvider>();
            services.AddScoped<WatcherService>();
            services.AddScoped<LinkHealthMonitorService>();
            services.AddScoped<GitOpsSyncService>();
            services.AddScoped<DashboardService>();
            services.AddScoped<AuditService>();
            services.AddScoped<WinGetInformationService>();
            services.AddScoped<WinGetManifestSearchService>();
            services.AddScoped<WinGetPackageManifestService>();

            services.AddHttpClient(UpstreamHttpClientFactory.HttpClientName, (sp, client) =>
            {
                var timeoutSec = sp.GetRequiredService<IOptions<WingKittyOptions>>().Value.Upstream.HttpTimeoutSeconds;
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 5, 600));
                client.DefaultRequestHeaders.UserAgent.ParseAdd("WingKitty-Mirror/1.0");
            }).ConfigurePrimaryHttpMessageHandler(sp =>
                UpstreamHttpClientFactory.CreateSsrfProtectedHttpHandler(
                    sp.GetRequiredService<IOptions<WingKittyOptions>>()));

            services.AddHttpClient(NotificationChannelHelpers.HttpClientName, (sp, client) =>
            {
                var timeoutSec = sp.GetRequiredService<IOptions<WingKittyOptions>>().Value.Notifications
                    .HttpTimeoutSeconds;
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 2, 60));
                client.DefaultRequestHeaders.UserAgent.ParseAdd("WingKitty-Notifier/1.0");
            }).ConfigurePrimaryHttpMessageHandler(sp =>
                NotificationChannelHelpers.CreateSsrfProtectedHttpHandler(
                    sp.GetRequiredService<IOptions<WingKittyOptions>>()));
            services.AddScoped<INotificationChannel, GenericWebhookChannel>();
            services.AddScoped<INotificationChannel, DiscordNotificationChannel>();
            services.AddScoped<INotificationChannel, SlackCompatibleChannel>();
            services.AddScoped<INotificationChannel, SmtpNotificationChannel>();
            services.AddScoped<NotificationDispatcher>();
            services.AddScoped<NotificationRuleService>();
            services.AddSingleton<NotificationDispatchChannel>();
            services.AddSingleton<GitOpsWebhookChannel>();

            if (enableBackgroundJobs)
            {
                services.AddHostedService<NotificationBackgroundWorker>();
                services.AddHostedService<GitOpsWebhookWorker>();

                services.AddQuartz(q =>
                {
                    q.UseDefaultTimeZone(TimeZoneInfo.Utc);
                    q.AddJobLogScope();
                    q.AddJobTimeout(TimeSpan.FromMinutes(15));

                    var startupDelay = TimeProvider.System.GetUtcNow().AddMinutes(2);

                    q.AddJob<ExpiredUploadCleanupJob>(opts => opts.WithIdentity(ExpiredUploadCleanupJob.Key));
                    q.AddTrigger(opts => opts
                        .ForJob(ExpiredUploadCleanupJob.Key)
                        .WithIdentity("ExpiredUploadCleanup-trigger", "Storage")
                        .WithSimpleSchedule(s => s
                            .WithInterval(TimeSpan.FromMinutes(30))
                            .MeasureIntervalFromCompletion()
                            .RepeatForever()));

                    q.AddJob<AuditCheckpointJob>(opts => opts.WithIdentity(AuditCheckpointJob.Key));
                    q.AddTrigger(opts => opts
                        .ForJob(AuditCheckpointJob.Key)
                        .WithIdentity("AuditCheckpoint-trigger", "Security")
                        .WithSimpleSchedule(s => s
                            .WithInterval(TimeSpan.FromHours(6))
                            .MeasureIntervalFromCompletion()
                            .RepeatForever()));

                    var syncIntervalHours = Math.Clamp(
                        configuration.GetValue<int?>("WingKitty:Upstream:SyncIntervalHours") ?? 12,
                        1,
                        168);
                    q.AddJob<UpstreamIndexSyncJob>(opts => opts.WithIdentity(UpstreamIndexSyncJob.Key));
                    q.AddTrigger(opts => opts
                        .ForJob(UpstreamIndexSyncJob.Key)
                        .WithIdentity("UpstreamIndexSync-trigger", "Upstream")
                        .StartAt(startupDelay)
                        .WithSimpleSchedule(s => s
                            .WithInterval(TimeSpan.FromHours(syncIntervalHours))
                            .MeasureIntervalFromCompletion()
                            .RepeatForever()));

                    q.AddJob<WatcherPollingJob>(opts => opts.WithIdentity(WatcherPollingJob.Key));
                    q.AddTrigger(opts => opts
                        .ForJob(WatcherPollingJob.Key)
                        .WithIdentity("ReleaseWatcherPoll-trigger", "Upstream")
                        .StartAt(startupDelay)
                        .WithSimpleSchedule(s => s
                            .WithInterval(TimeSpan.FromMinutes(15))
                            .MeasureIntervalFromCompletion()
                            .RepeatForever()));

                    var linkCheckHours = Math.Clamp(
                        configuration.GetValue<int?>("WingKitty:LinkHealth:CheckIntervalHours") ?? 6,
                        1,
                        168);
                    q.AddJob<LinkHealthCheckJob>(opts => opts.WithIdentity(LinkHealthCheckJob.Key));
                    q.AddTrigger(opts => opts
                        .ForJob(LinkHealthCheckJob.Key)
                        .WithIdentity("LinkHealthCheck-trigger", "Upstream")
                        .StartAt(startupDelay)
                        .WithSimpleSchedule(s => s
                            .WithInterval(TimeSpan.FromHours(linkCheckHours))
                            .MeasureIntervalFromCompletion()
                            .RepeatForever()));
                });

                services.AddQuartzHostedService(opts => opts.WaitForJobsToComplete = true);
            }

            return services;
        }
    }
}
