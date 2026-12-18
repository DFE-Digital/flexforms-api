using System.IO.Compression;
using System.Net;
using System.Text;
using Azure.Core;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.CoreLibs.Messaging.Contracts.Entities.Topics;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure.Configurations;
using GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace GovUK.Dfe.FlexForms.Application.Tests.PlatformLedger;

public class LedgerMonitoringTests
{
    private const string AiResource = "/subscriptions/sub-1/resourceGroups/rg-ff/providers/microsoft.insights/components/ai-dev";
    private const string SbResource = "/subscriptions/sub-1/resourceGroups/rg-ff/providers/Microsoft.ServiceBus/namespaces/sb-dev";

    // ---------- Assessment ----------

    [Fact]
    public void Default_topics_match_corelibs_topic_names()
    {
        Assert.Equal(
            new[] { TopicNames.ScanRequests, TopicNames.ScanResult, TopicNames.FlexFormsPrism, TopicNames.TransferApplicationSubmitted },
            PlatformMessagingMonitor.DefaultTopics.Select(t => t.Name));
    }

    [Theory]
    [InlineData(0, 0, "Pass")]
    [InlineData(101, 0, "Warn")]
    [InlineData(0, 1, "Warn")]
    [InlineData(1001, 0, "Fail")]
    public void Subscription_status_follows_thresholds(long active, long deadLetter, string expected)
    {
        var s = new SubscriptionRuntime("sub", active, deadLetter, 0, active + deadLetter, null);
        Assert.Equal(expected, LedgerMonitoringAssessment.SubscriptionStatus(s, new LedgerServiceBusOptions()));
    }

    [Fact]
    public void Hourly_series_sums_topic_and_its_subscriptions_into_24_hour_buckets()
    {
        var now = new DateTimeOffset(2026, 12, 16, 10, 20, 0, TimeSpan.Zero);
        var end = LedgerMonitoringAssessment.HourCeiling(now);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero), end);

        var metrics = new List<MetricSeries>
        {
            new("IncomingMessages", new Dictionary<string, string> { ["entityname"] = "FLEXFORMS-PRISM" },
                [new(end.AddHours(-1), 3), new(end.AddHours(-24), 1)]),
            new("IncomingMessages", new Dictionary<string, string> { ["entityname"] = "flexforms-prism/subscriptions/prism-projector" },
                [new(end.AddHours(-1), 2)]),
            new("IncomingMessages", new Dictionary<string, string> { ["entityname"] = "flexforms-prism-other" }, [new(end.AddHours(-1), 50)]),
            new("OutgoingMessages", new Dictionary<string, string> { ["entityname"] = "flexforms-prism" }, [new(end.AddHours(-1), 9)]),
        };

        var series = LedgerMonitoringAssessment.HourlySeries(metrics, "IncomingMessages", "flexforms-prism", now);

        Assert.Equal(24, series.Count);
        Assert.Equal(5, series[^1].Value);
        Assert.Equal(1, series[0].Value);
        Assert.Equal(end.AddHours(-1), series[^1].BucketStartUtc);
    }

    [Fact]
    public void Missing_topic_fails_and_unread_topic_defers_to_source_state()
    {
        var topic = new LedgerTopicOptions { Name = "file-scanner-requests" };
        var settings = new LedgerServiceBusOptions();
        var now = DateTimeOffset.UtcNow;

        var missing = LedgerMonitoringAssessment.Topic(topic, new TopicReading(null, []), [], now, settings);
        Assert.False(missing.Exists);
        Assert.Equal("Fail", missing.Status);

        var unread = LedgerMonitoringAssessment.Topic(topic, null, [], now, settings);
        Assert.True(unread.Exists);
        Assert.Equal("Pass", unread.Status);
        Assert.Null(unread.Published24h);
        Assert.Empty(unread.PublishedSeries);

        var noSubs = LedgerMonitoringAssessment.Topic(topic, new TopicReading(new TopicRuntime(0, 0, null), []), [], now, settings);
        Assert.Equal("Warn", noSubs.Status);
    }

    [Fact]
    public void Portal_links_name_the_component_and_round_trip_the_query()
    {
        var at = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
        var details = LedgerMonitoringAssessment.ExceptionDetailsUrl("https://portal.azure.com/", AiResource, "item-1", at)!;
        Assert.StartsWith("https://portal.azure.com/#blade/AppInsightsExtension/DetailsV2Blade/DataModel/", details);
        var decoded = Uri.UnescapeDataString(details);
        Assert.Contains("\"eventId\":\"item-1\"", decoded);
        Assert.Contains("\"Name\":\"ai-dev\"", decoded);
        Assert.Contains("\"ResourceGroup\":\"rg-ff\"", decoded);
        Assert.Contains("\"SubscriptionId\":\"sub-1\"", decoded);
        Assert.Null(LedgerMonitoringAssessment.ExceptionDetailsUrl("https://portal.azure.com", "not-a-resource-id", "item-1", at));

        var logs = LedgerMonitoringAssessment.LogsQueryUrl("https://portal.azure.com", AiResource, "exceptions | take 1", at.AddHours(-1), at);
        var q = Uri.UnescapeDataString(logs.Split("/q/")[1].Split('/')[0]);
        using var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(q)), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        Assert.Equal("exceptions | take 1", reader.ReadToEnd());
        Assert.Contains("LogsBlade/resourceId/" + Uri.EscapeDataString(AiResource), logs);
    }

    [Fact]
    public void Shorten_keeps_the_first_line_within_the_limit()
    {
        Assert.Null(LedgerMonitoringAssessment.Shorten("  "));
        Assert.Equal("first", LedgerMonitoringAssessment.Shorten("first\nsecond"));
        var longText = new string('x', 400);
        Assert.Equal(300, LedgerMonitoringAssessment.Shorten(longText)!.Length);
    }

    // ---------- Cache ----------

    [Fact]
    public async Task Cache_shares_one_read_between_concurrent_callers_and_reuses_it()
    {
        var cache = new LedgerResultCache<LedgerConfigChangesDto>(d => d.GeneratedAtUtc);
        var reads = 0;
        var gate = new TaskCompletionSource();
        async Task<LedgerConfigChangesDto> Read(CancellationToken _)
        {
            Interlocked.Increment(ref reads);
            await gate.Task;
            return new LedgerConfigChangesDto(DateTimeOffset.UtcNow, [], false);
        }

        var a = cache.GetAsync("k", TimeSpan.FromMinutes(1), Read, CancellationToken.None);
        var b = cache.GetAsync("k", TimeSpan.FromMinutes(1), Read, CancellationToken.None);
        gate.SetResult();
        await Task.WhenAll(a, b);
        await cache.GetAsync("k", TimeSpan.FromMinutes(1), Read, CancellationToken.None);
        Assert.Equal(1, reads);

        await cache.GetAsync("k", TimeSpan.Zero, Read, CancellationToken.None);
        Assert.Equal(2, reads);
    }

    // ---------- Azure Monitor reader ----------

    [Fact]
    public async Task Logs_query_posts_to_the_resource_and_reads_the_table()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """
            {"tables":[{"name":"PrimaryResult","columns":[{"name":"cloud_RoleName","type":"string"},{"name":"total","type":"long"},{"name":"roles","type":"dynamic"},{"name":"lastSeen","type":"datetime"}],
              "rows":[["flexforms-api",12,"[\"a\",\"b\"]","2026-12-16T09:00:00Z"]]}]}
            """);
        var reader = Reader(handler);

        var table = await reader.QueryLogsAsync(AiResource, "exceptions", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Last!.Method);
        Assert.Equal("https://api.loganalytics.io/v1" + AiResource + "/query", handler.Last.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Last.Headers.Authorization!.Scheme);
        var row = Assert.Single(table.Rows);
        Assert.Equal("flexforms-api", table.String(row, "cloud_RoleName"));
        Assert.Equal(12, table.Long(row, "total"));
        Assert.Equal(["a", "b"], table.Strings(row, "roles"));
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero), table.Time(row, "lastSeen"));
    }

    [Fact]
    public async Task Metrics_read_splits_by_entity_name()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """
            {"value":[{"name":{"value":"IncomingMessages"},"timeseries":[
              {"metadatavalues":[{"name":{"value":"entityname"},"value":"flexforms-prism"}],
               "data":[{"timeStamp":"2026-12-16T09:00:00Z","total":4.0},{"timeStamp":"2026-12-16T10:00:00Z"}]}]}]}
            """);

        var series = await Reader(handler).GetMetricsAsync(SbResource, ["IncomingMessages"], DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow, TimeSpan.FromHours(1), "EntityName eq '*'", CancellationToken.None);

        var uri = handler.Last!.RequestUri!.ToString();
        Assert.StartsWith("https://management.azure.com" + SbResource + "/providers/Microsoft.Insights/metrics?", uri);
        Assert.Contains("interval=PT1H", uri);
        Assert.Contains("$filter=EntityName eq '*'", Uri.UnescapeDataString(handler.Last.RequestUri.AbsoluteUri));
        var s = Assert.Single(series);
        Assert.Equal("flexforms-prism", s.Dimensions["entityname"]);
        Assert.Equal([4.0, 0.0], s.Points.Select(p => p.Total));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Forbidden")]
    [InlineData(HttpStatusCode.Unauthorized, "Forbidden")]
    [InlineData(HttpStatusCode.NotFound, "Unavailable")]
    [InlineData(HttpStatusCode.InternalServerError, "Unavailable")]
    public async Task Reader_turns_failures_into_source_states(HttpStatusCode code, string state)
    {
        var ex = await Assert.ThrowsAsync<LedgerSourceException>(() =>
            Reader(new StubHandler(code, "{}")).QueryLogsAsync(AiResource, "exceptions", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(state, ex.State);
    }

    // ---------- Messaging monitor ----------

    [Fact]
    public async Task Messaging_without_service_bus_reports_not_configured()
    {
        var queues = Substitute.For<IServiceBusQueueReader>();
        queues.Namespace.Returns((string?)null);

        var result = await Messaging(queues, Substitute.For<IAzureMonitorReader>(), new LedgerMonitoringOptions()).ReadAsync(CancellationToken.None);

        Assert.Equal("NotConfigured", result.Queues.State);
        Assert.Equal("NotConfigured", result.Metrics.State);
        Assert.Equal(4, result.Topics.Count);
    }

    [Fact]
    public async Task Messaging_reads_depths_and_metrics_and_reports_refusal_as_forbidden()
    {
        var queues = Substitute.For<IServiceBusQueueReader>();
        queues.Namespace.Returns("sb-dev.servicebus.windows.net");
        queues.GetTopicAsync("flexforms-prism", Arg.Any<CancellationToken>()).Returns(new TopicRuntime(1, 2048, null));
        queues.GetSubscriptionsAsync("flexforms-prism", Arg.Any<CancellationToken>())
            .Returns([new SubscriptionRuntime("prism-projector", 3, 2, 0, 5, null)]);
        var monitor = Substitute.For<IAzureMonitorReader>();
        monitor.GetMetricsAsync(SbResource, Arg.Any<IReadOnlyList<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(),
                TimeSpan.FromHours(1), "EntityName eq '*'", Arg.Any<CancellationToken>())
            .Throws(new LedgerSourceException(LedgerSourceException.Forbidden, "no role"));
        var options = new LedgerMonitoringOptions
        {
            ServiceBus = { ResourceId = SbResource, Topics = [new LedgerTopicOptions { Name = "flexforms-prism", Purpose = "Prism" }] },
        };

        var result = await Messaging(queues, monitor, options).ReadAsync(CancellationToken.None);

        Assert.Equal("Ok", result.Queues.State);
        Assert.Equal("Forbidden", result.Metrics.State);
        var topic = Assert.Single(result.Topics);
        Assert.Equal("Warn", topic.Status);
        var sub = Assert.Single(topic.Subscriptions);
        Assert.Equal((3L, 2L), (sub.ActiveMessages, sub.DeadLetterMessages));

        queues.GetTopicAsync("flexforms-prism", Arg.Any<CancellationToken>()).Throws(new UnauthorizedAccessException("nope"));
        var refused = await Messaging(queues, monitor, options).ReadAsync(CancellationToken.None);
        Assert.Equal("Forbidden", refused.Queues.State);
    }

    // ---------- Exceptions monitor ----------

    [Fact]
    public async Task Exceptions_without_resources_report_not_configured()
    {
        var result = await Exceptions(Substitute.For<IAzureMonitorReader>(), new LedgerMonitoringOptions()).ReadAsync("24h", CancellationToken.None);
        var source = Assert.Single(result.Sources);
        Assert.Equal("NotConfigured", source.State);
        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task Exceptions_merge_resources_name_tenants_and_keep_a_failed_source()
    {
        var tenantId = Guid.NewGuid();
        var monitor = Substitute.For<IAzureMonitorReader>();
        var now = DateTimeOffset.UtcNow;
        monitor.QueryLogsAsync(AiResource, PlatformExceptionsMonitor.RecentQuery, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new LogTable(["timestamp", "itemId", "problemId", "type", "outerMessage", "cloud_RoleName", "operation_Name", "operation_Id", "tenantId"],
                [Row(now.AddMinutes(-5).ToString("o"), "item-1", "p1", "System.Exception", "Boom\nstack", "flexforms-api", "GET /x", "op-1", tenantId.ToString())]));
        monitor.QueryLogsAsync(AiResource, PlatformExceptionsMonitor.GroupQuery, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new LogTable(["problemId", "total", "lastSeen", "type", "message", "roles", "tenants"],
                [Row("p1", 7, now.ToString("o"), "System.Exception", "Boom", "[\"flexforms-api\"]", $"[\"{tenantId}\",\"\"]")]));
        monitor.QueryLogsAsync(AiResource, PlatformExceptionsMonitor.SeriesQuery("1h"), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new LogTable(["bucket", "total"], [Row(now.AddMinutes(-30).ToString("o"), 7)]));
        const string other = "/subscriptions/sub-1/resourceGroups/rg-ff/providers/microsoft.insights/components/ai-web";
        monitor.QueryLogsAsync(other, Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Throws(new LedgerSourceException(LedgerSourceException.Forbidden, "no role"));
        var options = new LedgerMonitoringOptions
        {
            ApplicationInsights = [new() { Name = "api", ResourceId = AiResource }, new() { Name = "web", ResourceId = other }],
        };

        var result = await Exceptions(monitor, options, (tenantId, "Visits")).ReadAsync("24h", CancellationToken.None);

        Assert.Equal(["Ok", "Forbidden"], result.Sources.Select(s => s.State));
        Assert.Equal(7, result.Total);
        Assert.Equal(7, result.Series.Sum(p => p.Value));
        var recent = Assert.Single(result.Recent);
        Assert.Equal("Boom", recent.Message);
        Assert.Equal("Visits", recent.TenantName);
        Assert.NotNull(recent.DetailsUrl);
        var group = Assert.Single(result.Groups);
        Assert.Equal(7, group.Count);
        Assert.Equal(["Visits"], group.TenantNames);
        Assert.Contains("LogsBlade", group.DetailsUrl);
    }

    [Fact]
    public void Exception_buckets_cover_the_whole_window()
    {
        var to = new DateTimeOffset(2026, 12, 16, 10, 30, 0, TimeSpan.Zero);
        var buckets = PlatformExceptionsMonitor.Buckets([], to.AddHours(-24), to, TimeSpan.FromHours(1));
        Assert.Equal(25, buckets.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero), buckets[0].BucketStartUtc);
    }

    // ---------- Services monitor ----------

    [Fact]
    public void Service_definitions_apply_overrides_hide_disabled_and_add_extras()
    {
        var options = new LedgerMonitoringOptions
        {
            Services =
            [
                new() { Key = "clamav", Url = "https://clamav.example/health", RoleName = "clamav-api" },
                new() { Key = "web", Enabled = false },
                new() { Key = "notify", Name = "GOV.UK Notify", Url = "https://status.example/" },
            ],
        };

        var defs = Services(options, new PrismControlApiOptions { BaseUrl = "https://prism.example" }).Definitions();

        Assert.DoesNotContain(defs, d => d.Key == "web");
        Assert.Equal("https://prism.example/api/health", defs.Single(d => d.Key == "prism").Url);
        Assert.Equal("clamav-api", defs.Single(d => d.Key == "clamav").RoleName);
        Assert.Equal("GOV.UK Notify", defs[^1].Name);
    }

    [Fact]
    public async Task Probe_reads_version_and_flags_server_errors()
    {
        var ok = new StubHandler(HttpStatusCode.OK, "{\"status\":\"ok\",\"version\":\"1.4.2\"}", "application/json");
        var result = await Services(new LedgerMonitoringOptions(), new PrismControlApiOptions(), ok).ProbeAsync("prism", "https://prism.example/api/health", CancellationToken.None);
        Assert.Equal(("Pass", "1.4.2", 200), (result.Status, result.Version, result.HttpStatus));

        var down = new StubHandler(HttpStatusCode.ServiceUnavailable, "down");
        var failed = await Services(new LedgerMonitoringOptions(), new PrismControlApiOptions(), down).ProbeAsync("prism", "https://prism.example/api/health", CancellationToken.None);
        Assert.Equal("Fail", failed.Status);
    }

    [Fact]
    public void Combine_uses_telemetry_when_there_is_no_check_and_warns_on_failures()
    {
        var def = new PlatformServicesMonitor.Definition("file-scanner", "Scanner", null, null, "scanner-func", false);

        var none = PlatformServicesMonitor.Combine(def, null, null);
        Assert.Equal("Unknown", none.Status);

        var quiet = PlatformServicesMonitor.Combine(def, null, new LedgerServiceTelemetryDto(0, 0, 0, null));
        Assert.Equal("Unknown", quiet.Status);

        var healthy = PlatformServicesMonitor.Combine(def, null, new LedgerServiceTelemetryDto(100, 1, 0, DateTimeOffset.UtcNow));
        Assert.Equal("Pass", healthy.Status);

        var failing = PlatformServicesMonitor.Combine(def,
            new PlatformServicesMonitor.CheckResult("Pass", "HTTP 200", 20, 200, null, DateTimeOffset.UtcNow),
            new LedgerServiceTelemetryDto(50, 10, 3, DateTimeOffset.UtcNow));
        Assert.Equal("Warn", failing.Status);
    }

    // ---------- Tenant export ----------

    [Fact]
    public void Export_summary_counts_fields_by_status()
    {
        var policy = new ReportingExportPolicyDto(Guid.NewGuid(), 3, ReportingExportMode.ApproveFirst, ReportingExportDefaultSource.Tenant,
        [
            Field(ReportingExportStatus.Allowed, "a@x", new DateTime(2026, 12, 1)),
            Field(ReportingExportStatus.Allowed, "b@x", new DateTime(2026, 12, 5)),
            Field(ReportingExportStatus.Denied, null, null),
            Field(ReportingExportStatus.Unclassified, null, null),
            Field(ReportingExportStatus.AllowedByDefault, null, null),
        ]);

        var row = PlatformTenantExportMonitor.Summarise(policy.TemplateId, "Form", policy, null);

        Assert.True(row.InReporting);
        Assert.Equal((2, 1, 1, 1), (row.AllowedFields, row.DeniedFields, row.UnclassifiedFields, row.AllowedByDefaultFields));
        Assert.Equal(("ApproveFirst", "Tenant", "b@x"), (row.DefaultMode, row.DefaultSource, row.LastDecidedBy));
        Assert.False(PlatformTenantExportMonitor.Summarise(Guid.NewGuid(), "New", null, null).InReporting);
    }

    [Fact]
    public async Task Export_without_prism_reports_not_configured()
    {
        var monitor = new PlatformTenantExportMonitor(Substitute.For<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new PrismControlApiOptions()), NullLogger<PlatformTenantExportMonitor>.Instance);
        var result = await monitor.ReadAsync(Guid.NewGuid(), [], CancellationToken.None);
        Assert.Equal("NotConfigured", result.State.State);
    }

    // ---------- Helpers ----------

    private static ReportingExportFieldDto Field(ReportingExportStatus status, string? by, DateTime? at) =>
        new("", Guid.NewGuid().ToString("N"), null, null, false, null, null, null, status, null, by, at);

    private static System.Text.Json.JsonElement[] Row(params object[] values) =>
        values.Select(v => System.Text.Json.JsonSerializer.SerializeToElement(v)).ToArray();

    [Fact]
    public async Task Reader_makes_no_azure_call_while_the_api_identity_is_off()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");
        var credential = Substitute.For<ILedgerAzureCredential>();
        var reader = Reader(handler, credential, useApiIdentity: false);

        var ex = await Assert.ThrowsAsync<LedgerSourceException>(() =>
            reader.QueryLogsAsync("/subscriptions/s/resourceGroups/g/providers/microsoft.insights/components/a", "requests", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(LedgerSourceException.NotConfigured, ex.State);
        Assert.True(ex.IsOff);
        Assert.Null(handler.Last);
        _ = credential.DidNotReceive().Credential;
        Assert.False(new LedgerMonitoringOptions().UseApiIdentity);
    }

    private static AzureMonitorReader Reader(HttpMessageHandler handler, ILedgerAzureCredential? credential = null, bool useApiIdentity = true)
    {
        if (credential is null)
        {
            credential = Substitute.For<ILedgerAzureCredential>();
            credential.Credential.Returns(new FixedCredential());
        }
        return new AzureMonitorReader(new HttpClient(handler), credential,
            Microsoft.Extensions.Options.Options.Create(new LedgerMonitoringOptions { UseApiIdentity = useApiIdentity }));
    }

    private static PlatformMessagingMonitor Messaging(IServiceBusQueueReader queues, IAzureMonitorReader monitor, LedgerMonitoringOptions options) =>
        new(queues, monitor, Microsoft.Extensions.Options.Options.Create(options), NullLogger<PlatformMessagingMonitor>.Instance);

    private static PlatformExceptionsMonitor Exceptions(IAzureMonitorReader monitor, LedgerMonitoringOptions options, params (Guid Id, string Name)[] tenants)
    {
        var provider = Substitute.For<ITenantConfigurationProvider>();
        provider.GetAllTenants().Returns(tenants.Select(t => new TenantConfiguration(t.Id, t.Name, new ConfigurationBuilder().Build(), [])).ToList());
        return new PlatformExceptionsMonitor(monitor, provider, Microsoft.Extensions.Options.Options.Create(options), NullLogger<PlatformExceptionsMonitor>.Instance);
    }

    [Fact]
    public void Monitoring_targets_list_resource_ids_roles_and_topics_but_no_urls()
    {
        var options = new LedgerMonitoringOptions
        {
            ApplicationInsights =
            [
                new() { Name = "flexforms-api", ResourceId = "subscriptions/s/resourceGroups/g/providers/microsoft.insights/components/api/" },
                new() { Name = "", ResourceId = "" },
            ],
            ServiceBus = { ResourceId = "/subscriptions/s/resourceGroups/g/providers/Microsoft.ServiceBus/namespaces/sb" },
            Services = [new() { Key = "clamav", Url = "https://clamav.example/healthz?code=secret", RoleName = "clamav-api" }],
        };

        var targets = Services(options, new PrismControlApiOptions()).GetTargets();

        Assert.Equal("/subscriptions/s/resourceGroups/g/providers/microsoft.insights/components/api", Assert.Single(targets.ApplicationInsights).ResourceId);
        Assert.Equal("/subscriptions/s/resourceGroups/g/providers/Microsoft.ServiceBus/namespaces/sb", targets.ServiceBusResourceId);
        Assert.Equal("clamav-api", targets.Services.Single(s => s.Key == "clamav").RoleName);
        Assert.Contains("flexforms-prism", targets.Topics);
        Assert.Equal("https://portal.azure.com", targets.PortalBaseUrl);
        // Health URLs can carry function keys: they must never reach the browser.
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(targets));
    }

    private static PlatformServicesMonitor Services(LedgerMonitoringOptions options, PrismControlApiOptions prism, HttpMessageHandler? handler = null)
    {
        var queues = Substitute.For<IServiceBusQueueReader>();
        queues.Namespace.Returns((string?)null);
        return new PlatformServicesMonitor(new HttpClient(handler ?? new StubHandler(HttpStatusCode.OK, "")), new ServiceCollection().BuildServiceProvider(),
            queues, Substitute.For<IAzureMonitorReader>(), Microsoft.Extensions.Options.Options.Create(options), Microsoft.Extensions.Options.Options.Create(prism), NullLogger<PlatformServicesMonitor>.Instance);
    }

    private sealed class FixedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class StubHandler(HttpStatusCode code, string body, string mediaType = "application/json") : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
        }
    }
}
