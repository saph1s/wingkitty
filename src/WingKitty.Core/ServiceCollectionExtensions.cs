using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Quartz;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Auth;
using WingKitty.Core.Features.Dashboard;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Features.WinGetSearch;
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
            services.Configure<WingKittyOptions>(configuration.GetSection(WingKittyOptions.SectionName));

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

            // Storage CAS, delivery & chunked uploads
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
            services.AddScoped<IDownloadUrlGenerator, DownloadUrlGenerator>();
            services.AddScoped<DownloadStatsService>();
            services.AddScoped<UploadService>();

            // Auth, RBAC, Feeds, Packages, Dashboard & WinGet Search
            services.AddScoped<IRbacService, RbacService>();
            services.AddScoped<RoleService>();
            services.AddScoped<GroupService>();
            services.AddScoped<UserService>();
            services.AddScoped<RoleBindingService>();
            services.AddScoped<AuthService>();
            services.AddScoped<FeedService>();
            services.AddScoped<FeedTokenService>();
            services.AddSingleton<GpoOnboardingService>();
            services.AddScoped<PackageQueryService>();
            services.AddScoped<PackagePublishService>();
            services.AddScoped<PackageLifecycleService>();
            services.AddScoped<DashboardService>();
            services.AddScoped<WinGetInformationService>();
            services.AddScoped<WinGetManifestSearchService>();
            services.AddScoped<WinGetPackageManifestService>();

            if (enableBackgroundJobs)
            {
                services.AddQuartz(q =>
                {
                    q.AddJob<ExpiredUploadCleanupJob>(opts => opts.WithIdentity(ExpiredUploadCleanupJob.Key));
                    q.AddTrigger(opts => opts
                        .ForJob(ExpiredUploadCleanupJob.Key)
                        .WithIdentity("ExpiredUploadCleanup-trigger", "Storage")
                        .WithSimpleSchedule(s => s.WithIntervalInMinutes(30).RepeatForever()));
                });

                services.AddQuartzHostedService(opts => opts.WaitForJobsToComplete = true);
            }

            return services;
        }
    }
}
