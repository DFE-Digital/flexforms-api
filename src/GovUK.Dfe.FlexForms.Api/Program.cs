using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using GovUK.Dfe.FlexForms.Api.ExceptionHandlers;
using GovUK.Dfe.FlexForms.Api.Filters;
using GovUK.Dfe.FlexForms.Api.Middleware;
using GovUK.Dfe.FlexForms.Api.Security;
using GovUK.Dfe.FlexForms.Api.Swagger;
using GovUK.Dfe.CoreLibs.Http.Extensions;
using GovUK.Dfe.CoreLibs.Http.Interfaces;
using GovUK.Dfe.CoreLibs.Messaging.Contracts.Messages.Events;
using GovUK.Dfe.CoreLibs.Messaging.MassTransit.Extensions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using Microsoft.FeatureManagement;
using NetEscapades.AspNetCore.SecurityHeaders;
using Serilog;
using Swashbuckle.AspNetCore.SwaggerUI;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;
using GovUK.Dfe.FlexForms.Api.Tenancy;
using GovUK.Dfe.FlexForms.Api.Telemetry;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.ApplicationInsights.Channel;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using GovUK.Dfe.FlexForms.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using TelemetryConfiguration = Microsoft.ApplicationInsights.Extensibility.TelemetryConfiguration;

namespace GovUK.Dfe.FlexForms.Api
{
    public class Program
    {
        public static async Task Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Initial Serilog config with console only
            // App Insights sink is added AFTER builder.Build() when TelemetryConfiguration is available
            builder.Host.UseSerilog((context, services, loggerConfiguration) =>
            {
                loggerConfiguration
                    .ReadFrom.Configuration(context.Configuration)
                    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
                    .MinimumLevel.Override("Microsoft.AspNetCore.DataProtection", LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .WriteTo.Console(GovUK.Dfe.FlexForms.Api.Telemetry.PiiMaskingTextFormatter.Create(
                        context.Configuration, context.HostingEnvironment));
            });

            builder.Services.AddResponseCompression(options =>
            {
                // Applied only to Bearer-authenticated /v1/* paths below (never cookie-authenticated /hubs/*)
                // so BREACH does not apply while large template schemas and application payloads compress.
                options.EnableForHttps = true;
                options.Providers.Add<BrotliCompressionProvider>();
                options.Providers.Add<GzipCompressionProvider>();
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
                    ["application/json", "application/problem+json"]);
            });
            builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
                options.Level = CompressionLevel.Fastest);
            builder.Services.Configure<GzipCompressionProviderOptions>(options =>
                options.Level = CompressionLevel.Fastest);

            builder.Services.AddControllers(opts =>
                {
                    opts.Filters.Add<ResultToExceptionFilter>();
                })
                .AddJsonOptions(c =>
                {
                    c.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                    c.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                    c.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                })
                .ConfigureApiBehaviorOptions(options =>
                {
                    // Disable automatic model validation to let MediatR ValidationBehaviour handle it
                    options.SuppressModelStateInvalidFilter = true;
                });

            builder.Services.AddApiVersioning(config =>
            {
                config.DefaultApiVersion = new ApiVersion(1, 0);
                config.AssumeDefaultVersionWhenUnspecified = true;
                config.ReportApiVersions = true;

            }).AddApiExplorer(options =>
            {
                options.GroupNameFormat = "'v'VVV";
                options.SubstituteApiVersionInUrl = true;
            });

            builder.Services.AddSwaggerGen(c =>
            {
                string xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
                string xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
                if (File.Exists(xmlPath)) c.IncludeXmlComments(xmlPath);
                c.EnableAnnotations();
            });

            // ITenantAwareDistributedCache is not registered: production cache isolation is
            // TenantCacheKeyHelper on ICacheService, which throws when no tenant is present.
            builder.Services.ConfigureOptions<SwaggerOptions>();
            builder.Services.AddFeatureManagement();
            builder.Services.AddHttpContextAccessor();

            // Always register TenantConfigDbContext and encryptor (needed for seeding even in AppSettings mode)
            builder.Services.AddDbContext<TenantConfigDbContext>(options =>
                options.UseSqlServer(builder.Configuration.GetConnectionString("TenantConfigDatabase")));

            // Shared Data Protection key ring for secret TenantSettings.
            // Local keys when UseAzure=false (or Local without UseStorageSas).
            // Azure Blob + Key Vault when UseAzure=true; set UseStorageSas=true to auth blob via SAS URL
            // while Key Vault still uses DefaultAzureCredential / managed identity.
            builder.Services.AddTenantSettingsDataProtection(builder.Configuration, builder.Environment);
            var encryptor = BuildTenantSettingsEncryptor(builder.Configuration, builder.Environment);
            builder.Services.AddSingleton<ITenantSettingsEncryptor>(encryptor);
            builder.Services.AddScoped<ITenantConfigSeeder, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantConfigSeederService>();
            builder.Services.AddScoped<ITenantSettingsWriter, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantSettingsWriterService>();
            builder.Services.AddScoped<ITenantCreator, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantCreatorService>();
            builder.Services.AddScoped<ITenantSettingsQuery, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantSettingsQueryService>();
            builder.Services.AddScoped<ITenantPrincipalResolver, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantPrincipalResolver>();
            builder.Services.AddScoped<ITenantSettingsReader, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantSettingsReader>();
            builder.Services.AddScoped<ITenantHostnameResolver, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantHostnameResolver>();
            builder.Services.AddSingleton<IHostConfigurationReader, GovUK.Dfe.FlexForms.Infrastructure.Services.HostConfigurationReader>();
            builder.Services.AddScoped<ITenantSettingAuditWriter, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantSettingAuditWriter>();
            builder.Services.AddSingleton<ITestAuthAuthenticatorSecretProtector, GovUK.Dfe.FlexForms.Infrastructure.Services.DataProtectionTestAuthAuthenticatorSecretProtector>();
            builder.Services.AddSingleton<IPlatformHandoffAssertionProtector, GovUK.Dfe.FlexForms.Infrastructure.Services.DataProtectionPlatformHandoffAssertionProtector>();
            builder.Services.AddScoped<ITestAuthAuthenticatorStore, GovUK.Dfe.FlexForms.Infrastructure.Services.TestAuthAuthenticatorStore>();
            builder.Services.AddScoped<ITestAuthSignInLockStore, GovUK.Dfe.FlexForms.Infrastructure.Services.TestAuthSignInLockStore>();
            builder.Services.AddScoped<ITenantSettingAuditQuery, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantSettingAuditQueryService>();
            builder.Services.AddScoped<GovUK.Dfe.FlexForms.Domain.Services.IPlatformConfigChangeQuery, GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring.PlatformConfigChangeQuery>();
            builder.Services.AddScoped<ITenantAccessAuditWriter, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantAccessAuditWriter>();
            builder.Services.AddScoped<ITenantAccessAuditQuery, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantAccessAuditQueryService>();
            builder.Services.AddScoped<ITenantConfigurationPromotion, GovUK.Dfe.FlexForms.Infrastructure.Services.TenantConfigurationPromotionService>();

            builder.Services.AddHealthChecks()
                .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy())
                .AddDbContextCheck<TenantConfigDbContext>("tenantconfig-database", tags: ["ready"])
                .AddDbContextCheck<ExternalApplicationsContext>("application-database", tags: ["ready"]);

            // SaaS hot-reload pub/sub: the configuration provider broadcasts refresh events; the
            // auth-provider registry subscribes and rebuilds its indexes in-place.
            // Instantiated directly here so the singleton instance can be wired into the
            // DatabaseTenantConfigurationProvider (which is built before app.Build()).
            var tenantConfigChangedNotifier = new GovUK.Dfe.FlexForms.Infrastructure.Services.TenantConfigurationChangedNotifier(
                CreateBootstrapLoggerFactory()
                    .CreateLogger<GovUK.Dfe.FlexForms.Infrastructure.Services.TenantConfigurationChangedNotifier>());
            builder.Services.AddSingleton<ITenantConfigurationChangedNotifier>(tenantConfigChangedNotifier);

            // Tenant configuration provider: Database or AppSettings based on config toggle
            // Path 3: TenantConfig DB is the runtime source of truth; AppSettings remains for tests/codegen.
            var tenantConfigSource = builder.Configuration["TenantConfigSource"] ?? "Database";
            ITenantConfigurationProvider tenantConfigurationProvider;

            if (string.Equals(tenantConfigSource, "Database", StringComparison.OrdinalIgnoreCase))
            {
                var tempScopeFactory = BuildServiceScopeFactory(builder.Services, builder.Configuration);

                var dbProvider = new DatabaseTenantConfigurationProvider(
                    tempScopeFactory,
                    CreateBootstrapLoggerFactory()
                        .CreateLogger<DatabaseTenantConfigurationProvider>(),
                    encryptor: encryptor,
                    targetApplication: "Api",
                    changeNotifier: tenantConfigChangedNotifier);

                dbProvider.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();

                tenantConfigurationProvider = dbProvider;
                builder.Services.AddSingleton(sp => new GovUK.Dfe.FlexForms.Infrastructure.Services.ReplicatedTenantConfigurationProvider(
                    dbProvider,
                    sp,
                    sp.GetRequiredService<ILogger<GovUK.Dfe.FlexForms.Infrastructure.Services.ReplicatedTenantConfigurationProvider>>()));
                builder.Services.AddSingleton<ITenantConfigurationProvider>(sp =>
                    sp.GetRequiredService<GovUK.Dfe.FlexForms.Infrastructure.Services.ReplicatedTenantConfigurationProvider>());
                builder.Services.AddSingleton<ITenantConfigurationRefreshState>(dbProvider);
                builder.Services.AddSingleton<IHostedService>(dbProvider);
                builder.Services.AddHostedService(sp =>
                    sp.GetRequiredService<GovUK.Dfe.FlexForms.Infrastructure.Services.ReplicatedTenantConfigurationProvider>());
            }
            else
            {
                var optionsProvider = new OptionsTenantConfigurationProvider(builder.Configuration);
                tenantConfigurationProvider = optionsProvider;
                builder.Services.AddSingleton<ITenantConfigurationProvider>(optionsProvider);
            }

            var allTenants = tenantConfigurationProvider.GetAllTenants();

            if (!allTenants.Any())
            {
                throw new InvalidOperationException(
                    "At least one tenant must be configured.");
            }
            builder.Services.AddScoped<ITenantContextAccessor, TenantContextAccessor>();
            builder.Services.AddCorrelationId();
            builder.Services.AddScoped<IFlexFormsRequestScope, FlexFormsRequestScope>();

            builder.Services.AddCustomExceptionHandler<ValidationExceptionHandler>();
            builder.Services.AddCustomExceptionHandler<JsonExceptionHandler>();
            builder.Services.AddCustomExceptionHandler<ApplicationExceptionHandler>();

            // Named policy is Development localhost only. TenantCorsPolicyProvider supplies
            // per-tenant origins (and resolves preflights from Origin). Never union every tenant.
            builder.Services.AddCors(o => o.AddPolicy("Frontend", p =>
            {
                if (builder.Environment.IsDevelopment())
                {
                    p.WithOrigins("https://localhost:7020")
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials();
                }
            }));

            builder.Services.AddSingleton<ICorsPolicyProvider, TenantCorsPolicyProvider>();

            // Configure SignalR using the shared host configuration (single Azure SignalR Service for all tenants)
            var usingAzureSignalR = ConfigureSignalR(builder.Services, builder.Configuration, builder.Environment);

            builder.Services.AddApplicationDependencyGroup(
                builder.Configuration,
                tenantConfigurationProvider,
                configureBusRegistration: bus => bus.AddFlexFormsTransactionalOutbox(builder.Configuration));
            builder.Services.AddInfrastructureDependencyGroup(builder.Configuration, tenantConfigurationProvider);

            // SaaS auth: hot-reloadable registry of per-tenant auth providers. Singleton; subscribes
            // to ITenantConfigurationChangedNotifier and rebuilds its indexes when the tenant
            // configuration is refreshed (no restart required).
            builder.Services.AddHttpClient();
            builder.Services.AddSingleton<ITenantAuthProviderRegistry, GovUK.Dfe.FlexForms.Infrastructure.Services.DatabaseTenantAuthProviderRegistry>();

            builder.Services.AddCustomAuthorization(builder.Configuration, tenantConfigurationProvider);

            builder.Services.AddOptions<SwaggerUIOptions>()
                .Configure<IHttpContextAccessor>((swaggerUiOptions, httpContextAccessor) =>
                {
                    var originalIndexStreamFactory = swaggerUiOptions.IndexStream;
                    swaggerUiOptions.IndexStream = () =>
                    {
                        using var originalStream = originalIndexStreamFactory();
                        using var originalStreamReader = new StreamReader(originalStream);
                        var originalIndexHtmlContents = originalStreamReader.ReadToEnd();
                        var requestSpecificNonce = httpContextAccessor?.HttpContext?.GetNonce();
                        var nonceEnabledIndexHtmlContents = originalIndexHtmlContents
                            .Replace("<script", $"<script nonce=\"{requestSpecificNonce}\" ",
                                StringComparison.OrdinalIgnoreCase)
                            .Replace("<style", $"<style nonce=\"{requestSpecificNonce}\" ",
                                StringComparison.OrdinalIgnoreCase);
                        return new MemoryStream(Encoding.UTF8.GetBytes(nonceEnabledIndexHtmlContents));
                    };
                });

            // Host GlobalConfiguration:ApplicationInsights boots the SDK (same pattern as Email).
            // Per-request telemetry is routed to TenantConfig ApplicationInsights:ConnectionString.
            builder.Services.AddSingleton<ITelemetryChannel, TenantAwareTelemetryChannel>();
            var appInsightsCnnStr = builder.Configuration["GlobalConfiguration:ApplicationInsights:ConnectionString"];
            
            if (!string.IsNullOrWhiteSpace(appInsightsCnnStr))
            {
                builder.Services.AddApplicationInsightsTelemetry(opt =>
                {
                    opt.ConnectionString = appInsightsCnnStr;
                });
                builder.Services.AddApplicationInsightsTelemetryProcessor<GovUK.Dfe.FlexForms.Api.Telemetry.ClientAbortedRequestTelemetryProcessor>();
                // Replaces SDK adaptive sampling so failures and anything with an ErrorId are never sampled out. Appended
                // after the SDK's metrics and Live Metrics processors (not with AddApplicationInsightsTelemetryProcessor).
                ErrorPreservingSamplingTelemetryProcessor.Register(builder.Services, builder.Configuration);
            }
            
            // Disable the App Insights ILogger provider completely
            // All logs/exceptions should go through Serilog with our custom converter (includes ErrorId)
            builder.Logging.AddFilter<Microsoft.Extensions.Logging.ApplicationInsights.ApplicationInsightsLoggerProvider>(
                (category, level) => false);

            builder.Services.AddHsts(options =>
            {
                options.Preload = true;
                options.IncludeSubDomains = true;
                options.MaxAge = TimeSpan.FromDays(365);
            });

            builder.Services.AddOpenApiDocument(configure => { configure.Title = "Api"; });


            var app = builder.Build();

            // Reconfigure Serilog to add Application Insights sink now that TelemetryConfiguration is available
            var telemetryConfig = app.Services.GetService<TelemetryConfiguration>();
            if (telemetryConfig != null)
            {
                Log.Logger = new Serilog.LoggerConfiguration()
                    .ReadFrom.Configuration(builder.Configuration)
                    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
                    .MinimumLevel.Override("Microsoft.AspNetCore.DataProtection", LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .WriteTo.Console(GovUK.Dfe.FlexForms.Api.Telemetry.PiiMaskingTextFormatter.Create(
                        builder.Configuration, builder.Environment))
                    .WriteTo.ApplicationInsights(
                        telemetryConfig,
                        new GovUK.Dfe.FlexForms.Api.Telemetry.ExceptionTrackingTelemetryConverter())
                    .CreateLogger();
            }

            var forwardOptions = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor
                    | ForwardedHeaders.XForwardedProto
                    | ForwardedHeaders.XForwardedHost,
                RequireHeaderSymmetry = false
            };
            var knownProxies = app.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
            if (knownProxies.Length == 0)
            {
                // Ingress (App Gateway / Container Apps) must be the only path to this container.
                forwardOptions.KnownNetworks.Clear();
                forwardOptions.KnownProxies.Clear();
            }
            else
            {
                foreach (var proxy in knownProxies)
                {
                    if (System.Net.IPAddress.TryParse(proxy, out var ip))
                        forwardOptions.KnownProxies.Add(ip);
                }
            }
            app.UseForwardedHeaders(forwardOptions);

            app.UseMiddleware<TenantResolutionMiddleware>();

            // CORS must be early in the pipeline to ensure headers are added to all responses (including errors)
            app.UseCors("Frontend");

            // Swagger UI + aspnetcore hot-reload + VS Browser Link serve HTML/JS that does not always
            // line up with CSP nonces generated for API responses. Applying the strict CSP below to
            // those paths leaves the browser blocking inline bootstrapping scripts and Swagger appears
            // stuck on "Loading..." even though /swagger/index.html returned 200.
            app.UseWhen(
                static ctx => !IsSwaggerOrDevToolingPath(ctx.Request.Path),
                static branch => branch.UseSecurityHeaders(options =>
                {
                    options.AddFrameOptionsDeny()
                        .AddXssProtectionDisabled()
                        .AddContentTypeOptionsNoSniff()
                        .AddReferrerPolicyStrictOriginWhenCrossOrigin()
                        .RemoveServerHeader()
                        .AddContentSecurityPolicy(builder =>
                        {
                            builder.AddDefaultSrc().Self();
                            builder.AddStyleSrc().Self().WithNonce();
                            builder.AddScriptSrc().Self().WithNonce();
                            builder.AddObjectSrc().None();
                            builder.AddBaseUri().Self();
                            builder.AddFrameAncestors().None();
                        })
                        .AddPermissionsPolicy(builder =>
                        {
                            builder.AddAccelerometer().None();
                            builder.AddAutoplay().None();
                            builder.AddCamera().None();
                            builder.AddEncryptedMedia().None();
                            builder.AddFullscreen().None();
                            builder.AddGeolocation().None();
                            builder.AddGyroscope().None();
                            builder.AddMagnetometer().None();
                            builder.AddMicrophone().None();
                            builder.AddMidi().None();
                            builder.AddPayment().None();
                            builder.AddPictureInPicture().None();
                            builder.AddSyncXHR().None();
                            builder.AddUsb().None();
                        });
                }));

            app.UseHsts();
            app.UseHttpsRedirection();

            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                var provider = app.Services.GetRequiredService<IApiVersionDescriptionProvider>();
                foreach (var desc in provider.ApiVersionDescriptions)
                {
                    c.SwaggerEndpoint($"/swagger/{desc.GroupName}/swagger.json", desc.GroupName.ToUpperInvariant());
                }

                c.SupportedSubmitMethods(SubmitMethod.Get, SubmitMethod.Post, SubmitMethod.Put, SubmitMethod.Delete);
            });

            app.UseCorrelationId();
            app.UseMiddleware<RequestTimingMiddleware>();
            app.UseWhen(
                static ctx => ctx.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase),
                static branch => branch.UseResponseCompression());
            app.UseGlobalExceptionHandler(options =>
            {
                options.IncludeDetails = builder.Environment.IsDevelopment();
                options.LogExceptions = true;
                // 4xx outcomes (unknown hostname, not found, forbidden, validation) are expected:
                // log them as single-line errors, not exceptions with stack traces.
                options.ClientErrorLogLevel = LogLevel.Error;
                options.DefaultErrorMessage = "Something went wrong";
                options.SharedPostProcessingAction = (exception, response) =>
                {
                    var httpContext = app.Services.GetRequiredService<IHttpContextAccessor>().HttpContext;
                    var flexFormsScope = httpContext?.RequestServices.GetService<IFlexFormsRequestScope>();
                    if (flexFormsScope is not null)
                    {
                        response.Context ??= new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(flexFormsScope.TemplateId)
                            && !response.Context.ContainsKey(FlexFormsLogContextKeys.TemplateId))
                            response.Context[FlexFormsLogContextKeys.TemplateId] = flexFormsScope.TemplateId;
                        if (!string.IsNullOrWhiteSpace(flexFormsScope.ApplicationId)
                            && !response.Context.ContainsKey(FlexFormsLogContextKeys.ApplicationId))
                            response.Context[FlexFormsLogContextKeys.ApplicationId] = flexFormsScope.ApplicationId;
                        if (!string.IsNullOrWhiteSpace(flexFormsScope.ApplicationReference)
                            && !response.Context.ContainsKey(FlexFormsLogContextKeys.ApplicationReference))
                            response.Context[FlexFormsLogContextKeys.ApplicationReference] = flexFormsScope.ApplicationReference;
                    }

                    if (exception is GovUK.Dfe.FlexForms.Application.Common.Exceptions.ValidationException validationException)
                    {
                        response.Details = string.Join("; ",
                            validationException.Errors
                                .SelectMany(kvp => kvp.Value.Select(error => $"{kvp.Key}: {error}")));
                    }
                    else if (exception is JsonException jsonException)
                    {
                        response.Details = jsonException.Message;
                    }
                };
            });


            app.UseMiddleware<UrlDecoderMiddleware>();

            app.UseRouting();

            app.UseCors("Frontend");

            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<RequestTelemetryEnrichmentMiddleware>();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();

                endpoints.MapHealthChecks("/health");
                endpoints.MapHealthChecks("/healthz");
                endpoints.MapHealthChecks("/liveness", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
                {
                    Predicate = check => check.Name == "self"
                });
                endpoints.MapHealthChecks("/readiness", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
                {
                    Predicate = check => check.Tags.Contains("ready")
                });

                endpoints.MapHub<Hubs.NotificationHub>("/hubs/notifications")
                    .RequireAuthorization("Cookies.CanReadNotifications")
                    .RequireCors("Frontend");
            });

            ILogger<Program> logger = app.Services.GetRequiredService<ILogger<Program>>();
            logger.LogInformation("Logger is working...");

            if (usingAzureSignalR)
            {
                logger.LogInformation("SignalR: using Azure SignalR Service");
            }
            else
            {
                logger.LogWarning(
                    "SignalR: Azure SignalR Service is not configured (Azure:SignalR:ConnectionString / ConnectionStrings:AzureSignalR); " +
                    "using in-process SignalR, which only works with a single API replica");
            }

            try
            {
                await app.RunAsync();
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        /// <summary>
        /// Paths that must not receive the API's strict CSP-with-nonce headers. Swagger UI and several
        /// IDE/browser dev tools inject or bootstrap scripts in ways that break when nonce generation
        /// and HTML rewriting are even slightly out of sync.
        /// </summary>
        private static bool IsSwaggerOrDevToolingPath(PathString path)
        {
            return path.StartsWithSegments("/swagger")
                || path.StartsWithSegments("/_framework")
                || path.StartsWithSegments("/_vs");
        }

        /// <summary>
        /// Configures SignalR for the SaaS model: ONE shared Azure SignalR Service for ALL tenants.
        /// Tenant isolation is logical, enforced by group-naming convention - NOT by separate
        /// Azure SignalR resources. The connection string is sourced from root host configuration
        /// (NOT from per-tenant config).
        /// <para>
        /// Group naming contract: <c>tenant:{tenantId}:user:{userEmail}</c>
        /// (or <c>tenant:{tenantId}:...</c> for any future broadcast scopes).
        /// </para>
        /// <para>
        /// NEW HUBS must:
        /// </para>
        /// <list type="number">
        /// <item><description>Resolve the tenant from the <c>TenantAuthClaimTypes.TenantId</c> claim at connect time
        /// (not from <c>HttpContext.RequestServices</c>, which is unavailable under Azure SignalR Service).</description></item>
        /// <item><description>Prefix every group name with <c>tenant:{currentTenantId}:</c>.</description></item>
        /// <item><description>Always publish via <c>IHubContext</c> to a <c>tenant:{currentTenantId}:...</c> group.</description></item>
        /// </list>
        /// </summary>
        /// <returns><c>true</c> when Azure SignalR Service is configured; <c>false</c> for in-process SignalR.</returns>
        private static bool ConfigureSignalR(
            IServiceCollection services,
            IConfiguration config,
            IWebHostEnvironment environment)
        {
            // Connection string sources (root host config, in priority order):
            //   1. Azure:SignalR:ConnectionString  (Microsoft.Azure.SignalR SDK convention)
            //   2. ConnectionStrings:AzureSignalR  (.NET-standard fallback)
            // Either populated wins. If neither is set, the API falls back to in-process SignalR,
            // which only works with a single replica: connections and groups live in process memory,
            // so negotiate/connect and IHubContext sends break as soon as the container scales out.
            var azureSignalRConn = new[]
                {
                    config["Azure:SignalR:ConnectionString"],
                    config.GetConnectionString("AzureSignalR"),
                }
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

            var signalRBuilder = services.AddSignalR();

            services.AddScoped<GovUK.Dfe.FlexForms.Domain.Services.INotificationHubContext, GovUK.Dfe.FlexForms.Api.Services.NotificationHubContext>();

            if (azureSignalRConn is null)
            {
                if (!AllowsInProcessSignalR(config, environment))
                {
                    throw new InvalidOperationException(
                        "Azure SignalR Service is not configured (Azure:SignalR:ConnectionString / ConnectionStrings:AzureSignalR). " +
                        "In-process SignalR only works with a single API replica: users connected to one replica miss notifications sent from another. " +
                        "Configure Azure SignalR, or set SignalR:AllowInProcess=true for an environment that will only ever run one replica.");
                }

                return false;
            }

            signalRBuilder.AddAzureSignalR(options =>
            {
                options.ConnectionString = azureSignalRConn;

                // Hub names are prefixed with this value inside the service, so several environments or
                // apps can share one Azure SignalR resource without receiving each other's messages.
                options.ApplicationName = config["Azure:SignalR:ApplicationName"] is { Length: > 0 } applicationName
                    ? applicationName
                    : "flexforms";

                // On scale-in / redeploy, move clients to another replica instead of dropping them.
                options.GracefulShutdown.Mode = Microsoft.Azure.SignalR.GracefulShutdownMode.MigrateClients;
                options.GracefulShutdown.Timeout = TimeSpan.FromSeconds(30);
            });

            return true;
        }

        /// <summary>
        /// In-process SignalR is allowed by default only where one process is the whole deployment
        /// (Development, Local, NSwag code generation); <c>SignalR:AllowInProcess</c> overrides either way.
        /// </summary>
        internal static bool AllowsInProcessSignalR(IConfiguration config, IWebHostEnvironment environment)
            => config.GetValue<bool?>("SignalR:AllowInProcess")
               ?? (environment.IsDevelopment()
                   || environment.IsEnvironment("Local")
                   || environment.EnvironmentName.Contains("CodeGeneration", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Builds a temporary IServiceScopeFactory so the DatabaseTenantConfigurationProvider
        /// can load tenants before the full application DI container is built.
        /// </summary>
        private static IServiceScopeFactory BuildServiceScopeFactory(
            IServiceCollection services,
            IConfiguration configuration)
        {
            var tempServices = new ServiceCollection();
            tempServices.AddDbContext<TenantConfigDbContext>(options =>
                options.UseSqlServer(configuration.GetConnectionString("TenantConfigDatabase")));
            tempServices.AddLogging(ConfigureConsoleLogging);
            return tempServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }

        /// <summary>
        /// Console logging for bootstrap/temporary service providers (tenant config load before
        /// the main Serilog pipeline is fully wired). Suppresses noisy EF SQL command output.
        /// </summary>
        private static void ConfigureConsoleLogging(ILoggingBuilder logging)
        {
            logging.AddConsole();
            logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
            logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
            logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Warning);
        }

        private static ILoggerFactory CreateBootstrapLoggerFactory()
            => LoggerFactory.Create(ConfigureConsoleLogging);

        /// <summary>
        /// Builds a DataProtection-backed ITenantSettingsEncryptor for encrypting/decrypting
        /// secret tenant settings before the main host DI container is built.
        /// Uses the same Local vs Azure key-ring rules as <see cref="TenantSettingsDataProtectionExtensions"/>.
        /// </summary>
        private static ITenantSettingsEncryptor BuildTenantSettingsEncryptor(
            IConfiguration configuration,
            IHostEnvironment environment)
        {
            var tempServices = new ServiceCollection();
            tempServices.AddTenantSettingsDataProtection(configuration, environment);
            tempServices.AddLogging(ConfigureConsoleLogging);
            var tempProvider = tempServices.BuildServiceProvider();
            return new DataProtectionTenantSettingsEncryptor(
                tempProvider.GetRequiredService<IDataProtectionProvider>());
        }
    }
}
