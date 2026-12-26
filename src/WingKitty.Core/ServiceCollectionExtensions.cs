using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WingKitty.Core.Data;
using WingKitty.Core.Options;
using WingKitty.Core.Security;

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
            bool persistDataProtectionKeys = true)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.Configure<WingKittyOptions>(configuration.GetSection(WingKittyOptions.SectionName));

            var connectionString = configuration.ResolveDatabaseConnectionString();

            services.AddDbContext<AppDbContext>(db =>
            {
                db.UseNpgsql(connectionString, npgsql =>
                {
                    npgsql.SetPostgresVersion(18, 0);
                    npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                });
            });

            var dataProtection = services.AddDataProtection()
                .SetApplicationName("WingKitty")
                .SetDefaultKeyLifetime(TimeSpan.FromDays(90));

            if (persistDataProtectionKeys)
                dataProtection.PersistKeysToDbContext<AppDbContext>();
            else
                dataProtection.UseEphemeralDataProtectionProvider();

            services.AddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
            services.AddSingleton<IEnvelopeEncryptor, EnvelopeEncryptor>();
            services.AddScoped<ISigningKeyProvider, PqcSigningKeyProvider>();

            return services;
        }
    }
}
