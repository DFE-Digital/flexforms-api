using Microsoft.Extensions.Options;
using GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;
using GovUK.Dfe.CoreLibs.Utilities.RateLimiting;
using GovUK.Dfe.FlexForms.Domain.Caching;
using GovUK.Dfe.FlexForms.Domain.Interfaces;
using GovUK.Dfe.FlexForms.Infrastructure.Caching;
using Microsoft.Extensions.DependencyInjection.Extensions;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using GovUK.Dfe.FlexForms.Infrastructure.Configurations;
using GovUK.Dfe.FlexForms.Infrastructure.Repositories;
using GovUK.Dfe.FlexForms.Infrastructure.Services;
using GovUK.Dfe.FlexForms.Utils.Caching;
using GovUK.Dfe.FlexForms.Utils.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class InfrastructureServiceCollectionExtensions
    {
        public static IServiceCollection AddInfrastructureDependencyGroup(
            this IServiceCollection services, 
            IConfiguration config,
            ITenantConfigurationProvider tenantConfigurationProvider)
        {
            // Host-shaped config for caching (GlobalConfiguration preferred; see CoreLibsHostConfiguration).
            var firstTenant = tenantConfigurationProvider.GetAllTenants().FirstOrDefault()
                ?? throw new InvalidOperationException("At least one tenant must be configured.");
            var tenantConfig = CoreLibsHostConfiguration.Resolve(config, firstTenant.Settings);
            
            // Store the first tenant's connection string for fallback in message consumers
            // Message consumers may not have HTTP context to resolve tenant
            var fallbackConnectionString = firstTenant.GetConnectionString("DefaultConnection")
                ?? config.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException(
                    "First tenant must have a DefaultConnection connection string (or set ConnectionStrings:DefaultConnection on the host).");

            //Repos
            services.AddScoped(typeof(IEaRepository<>), typeof(EaRepository<>));
            services.AddScoped<IApplicationRepository, ApplicationRepository>();
            services.AddScoped<IUnitOfWork, UnitOfWork>();

            // SuperAdmin Ledger dashboard: read-only cross-tenant counts, cached per replica (singleton).
            services.AddSingleton<IPlatformLedgerSnapshotSource, PlatformLedgerSnapshotSource>();

            // Ledger "Platform health" tab: Service Bus, linked services and exceptions. Read-only, cached per replica
            // (singletons). Every source is optional; one that is not set up shows as such on the page.
            services.Configure<LedgerMonitoringOptions>(config.GetSection(LedgerMonitoringOptions.SectionName));
            services.AddSingleton<ILedgerAzureCredential, LedgerAzureCredential>();
            services.AddSingleton<IServiceBusQueueReader, ServiceBusQueueReader>();
            services.AddHttpClient(LedgerMonitoringHttp.AzureMonitor);
            services.AddHttpClient(LedgerMonitoringHttp.Probes).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddSingleton<IAzureMonitorReader>(sp => new AzureMonitorReader(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(LedgerMonitoringHttp.AzureMonitor),
                sp.GetRequiredService<ILedgerAzureCredential>(),
                sp.GetRequiredService<IOptions<LedgerMonitoringOptions>>()));
            services.AddSingleton<IPlatformMessagingMonitor, PlatformMessagingMonitor>();
            services.AddSingleton<IPlatformExceptionsMonitor, PlatformExceptionsMonitor>();
            services.AddSingleton<IPlatformTenantExportMonitor, PlatformTenantExportMonitor>();
            services.AddSingleton<IPlatformServicesMonitor>(sp => ActivatorUtilities.CreateInstance<PlatformServicesMonitor>(sp,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(LedgerMonitoringHttp.Probes)));
            // Ledger maintenance views: dead-letter peek, reporting freshness, scanning, expiries, per-tenant telemetry.
            services.AddSingleton<IPlatformDeadLetterReader, DeadLetterReader>();
            services.AddSingleton<IPlatformTenantTelemetryMonitor, PlatformTenantTelemetryMonitor>();
            services.AddSingleton<IPlatformPrismMonitor>(sp => ActivatorUtilities.CreateInstance<PlatformPrismMonitor>(sp,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(LedgerMonitoringHttp.Probes)));
            services.AddSingleton<IPlatformScanningMonitor>(sp => ActivatorUtilities.CreateInstance<PlatformScanningMonitor>(sp,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(LedgerMonitoringHttp.Probes)));
            services.AddSingleton<IPlatformExpiriesMonitor>(sp => ActivatorUtilities.CreateInstance<PlatformExpiriesMonitor>(sp,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(LedgerMonitoringHttp.AzureMonitor)));

            //Cache service - use tenant config (Redis for everything + IDistributedCache)
            // tenantConfig is CoreLibsHostConfiguration.Resolve(...) which forces FlexForms:Cache:
            services.AddHybridCaching(tenantConfig);
            services.PostConfigure<GovUK.Dfe.CoreLibs.Caching.Settings.CacheSettings>(settings =>
            {
                settings.Redis ??= new GovUK.Dfe.CoreLibs.Caching.Settings.RedisCacheSettings();
                settings.Redis.KeyPrefix = FlexFormsCacheKeys.RedisKeyPrefix;
            });

            // Shared across replicas; replaces the per-process CoreLibs limiter registered by the Application layer.
            services.Replace(ServiceDescriptor.Singleton<IRateLimiterFactory<string>, RedisRateLimiterFactory>());
            services.AddSingleton<IAtomicCacheStore, RedisAtomicCacheStore>();

            services.AddTransient<IApplicationReferenceProvider, DefaultApplicationReferenceProvider>();
            services.AddTransient<IApplicationResponseAppender, ApplicationResponseAppender>();
            
            // Static HTML Generator Service
            services.AddScoped<IStaticHtmlGeneratorService, PlaywrightHtmlGeneratorService>();

            // SignalR Services
            services.AddScoped<INotificationSignalRService, NotificationSignalRService>();

            // Reporting export policy, held by Prism
            services.Configure<PrismControlApiOptions>(config.GetSection(PrismControlApiOptions.SectionName));
            services.AddSingleton<IPrismAccessTokenSource, AzurePrismAccessTokenSource>();
            services.AddHttpClient<IReportingExportPolicyService, PrismReportingExportPolicyService>();

            //Db - with fallback for message consumers that don't have tenant context yet
            services.AddDbContext<ExternalApplicationsContext>((serviceProvider, options) =>
            {
                var tenantAccessor = serviceProvider.GetRequiredService<ITenantContextAccessor>();
                var tenantProvider = serviceProvider.GetRequiredService<ITenantConfigurationProvider>();
                
                string connectionString;
                
                if (tenantAccessor.CurrentTenant != null)
                {
                    // Normal case: tenant context is available (HTTP request)
                    var tenant = tenantAccessor.CurrentTenant;
                    connectionString = tenant.GetConnectionString("DefaultConnection") 
                        ?? throw new InvalidOperationException($"Tenant '{tenant.Name}' is missing DefaultConnection connection string.");
                }
                else
                {
                    // Fallback case: no tenant context (message consumer)
                    // Use first tenant's connection string and log a warning
                    // The consumer should set tenant context from message headers before doing tenant-specific operations
                    var logger = serviceProvider.GetService<ILogger<ExternalApplicationsContext>>();
                    logger?.LogDebug(
                        "No tenant context available during DbContext creation. Using fallback connection (first tenant). " +
                        "This is expected for message consumers - tenant context will be set from message headers.");
                    
                    // Try to get first tenant's connection string from provider (in case it changed)
                    var defaultTenant = tenantProvider.GetAllTenants().FirstOrDefault();
                    connectionString = defaultTenant?.GetConnectionString("DefaultConnection") ?? fallbackConnectionString;
                }

                options.UseSqlServer(connectionString, sql =>
                {
                });
                options.AddInterceptors(RequestTimingCommandInterceptor.Instance);
            });

            return services;
        }
    }
}
