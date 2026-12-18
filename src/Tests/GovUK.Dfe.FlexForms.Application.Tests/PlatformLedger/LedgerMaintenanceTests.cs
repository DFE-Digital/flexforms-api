using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.PlatformLedger.Queries;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace GovUK.Dfe.FlexForms.Application.Tests.PlatformLedger;

public class LedgerMaintenanceTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    // ---------- Service Bus hygiene ----------

    [Fact]
    public void Subscription_unread_for_longer_than_the_limit_is_abandoned_and_capped_at_warn()
    {
        var settings = new LedgerServiceBusOptions { AbandonedAfterDays = 30 };
        var old = new SubscriptionRuntime("extweb", 5000, 0, 0, 5000, Now.AddDays(-45));
        var fresh = new SubscriptionRuntime("extapi", 5000, 0, 0, 5000, Now.AddMinutes(-1));
        var neverButEmpty = new SubscriptionRuntime("new-one", 0, 0, 0, 0, null);

        Assert.True(LedgerMonitoringAssessment.IsAbandoned(old, settings, Now));
        Assert.False(LedgerMonitoringAssessment.IsAbandoned(fresh, settings, Now));
        Assert.False(LedgerMonitoringAssessment.IsAbandoned(neverButEmpty, settings, Now));
        Assert.False(LedgerMonitoringAssessment.IsAbandoned(old, new LedgerServiceBusOptions { AbandonedAfterDays = 0 }, Now));

        var topic = LedgerMonitoringAssessment.Topic(new LedgerTopicOptions { Name = "file-scanner-results" },
            new TopicReading(new TopicRuntime(0, 0, null), [old, fresh]), [], Now, settings);
        var abandoned = topic.Subscriptions.Single(s => s.Name == "extweb");
        Assert.True(abandoned.Abandoned);
        Assert.Equal("Warn", abandoned.Status);
        Assert.Equal("Fail", topic.Subscriptions.Single(s => s.Name == "extapi").Status);
    }

    [Theory]
    [InlineData(10, "Pass")]
    [InlineData(75, "Warn")]
    [InlineData(95, "Fail")]
    public void Topic_size_against_its_limit_sets_the_status(int percent, string expected)
    {
        const long max = 1024L * 1024 * 1024;
        var reading = new TopicReading(new TopicRuntime(0, max * percent / 100, null, max),
            [new SubscriptionRuntime("s", 0, 0, 0, 0, Now)]);
        var topic = LedgerMonitoringAssessment.Topic(new LedgerTopicOptions { Name = "t" }, reading, [], Now, new LedgerServiceBusOptions());
        Assert.Equal(expected, topic.Status);
        Assert.Equal(max, topic.MaxSizeInBytes);
    }

    // ---------- Dead-letter peek ----------

    [Fact]
    public void Scrub_hides_emails_tokens_and_signatures()
    {
        var text = "user jo.bloggs@education.gov.uk sent Bearer abc.def-123 to https://x.blob.core.windows.net/f?sv=1&sig=SECRETSIG&se=2 "
                   + "with eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTYifQ.c2lnbmF0dXJl";
        var scrubbed = DeadLetterReader.Scrub(text)!;

        Assert.DoesNotContain("jo.bloggs", scrubbed);
        Assert.DoesNotContain("SECRETSIG", scrubbed);
        Assert.DoesNotContain("abc.def-123", scrubbed);
        Assert.DoesNotContain("eyJhbGci", scrubbed);
        Assert.Contains("[email]", scrubbed);
        Assert.Contains("sig=[redacted]", scrubbed);
    }

    [Fact]
    public void Map_reads_the_envelope_and_redacts_secret_properties()
    {
        var body = JsonSerializer.Serialize(new
        {
            messageType = new[] { "urn:message:GovUK.Dfe.CoreLibs.Messaging.Contracts:ScanResultEvent" },
            headers = new Dictionary<string, string> { ["TenantId"] = TenantA.ToString() },
            message = new { fileUri = "https://x/f?sig=abc", uploadedBy = "someone@example.com" },
        });
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(body),
            messageId: "m-1",
            properties: new Dictionary<string, object>
            {
                ["MT-Fault-Message"] = "Timeout calling someone@example.com",
                ["SasToken"] = "should-not-appear",
                ["DeadLetterReason"] = "MaxDeliveryCountExceeded",
            },
            sequenceNumber: 42,
            deliveryCount: 10,
            enqueuedTime: Now);

        var dto = DeadLetterReader.Map(message, new Dictionary<Guid, string> { [TenantA] = "Transfers" });

        Assert.Equal(42, dto.SequenceNumber);
        Assert.Equal("ScanResultEvent", dto.MessageType);
        Assert.Equal(TenantA, dto.TenantId);
        Assert.Equal("Transfers", dto.TenantName);
        Assert.Equal("[redacted]", dto.Properties["SasToken"]);
        Assert.False(dto.Properties.ContainsKey("DeadLetterReason"));
        Assert.DoesNotContain("someone@example.com", dto.Properties["MT-Fault-Message"]);
        Assert.DoesNotContain("someone@example.com", dto.BodyPreview);
        Assert.DoesNotContain("sig=abc", dto.BodyPreview);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), dto.BodyBytes);
    }

    [Fact]
    public async Task Dead_letters_can_only_be_peeked_for_a_monitored_subscription()
    {
        var permissions = Substitute.For<IPermissionCheckerService>();
        permissions.IsInteractivePlatformAdmin().Returns(true);
        var messaging = Substitute.For<IPlatformMessagingMonitor>();
        messaging.GetAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(new LedgerMessagingDto(Now, "ns",
            new LedgerSourceStateDto("Service Bus", "Ok", null), new LedgerSourceStateDto("Azure Monitor", "Ok", null),
            [new LedgerTopicDto("flexforms-prism", null, true, 0, 0, null, null, null, null, null, [], [],
                [new LedgerSubscriptionDto("prism-projector", 0, 9921, 0, 9921, Now, "Warn")], "Warn")]));
        var reader = Substitute.For<IPlatformDeadLetterReader>();
        var handler = new GetLedgerDeadLettersQueryHandler(permissions, messaging, reader);

        var unknown = await handler.Handle(new("flexforms-prism", "someone-else", null), default);
        Assert.Equal(DomainErrorCode.NotFound, unknown.ErrorCode);
        Assert.Equal(DomainErrorCode.Validation, (await handler.Handle(new("flexforms-prism", "prism-projector", 500), default)).ErrorCode);
        await reader.DidNotReceiveWithAnyArgs().PeekAsync(default!, default!, default, default, default);

        await handler.Handle(new("FLEXFORMS-PRISM", "prism-projector", null), default);
        await reader.Received(1).PeekAsync("flexforms-prism", "prism-projector", 9921, 10, Arg.Any<CancellationToken>());
    }

    // ---------- Reporting freshness ----------

    [Fact]
    public void Reporting_lag_and_missing_tenants_set_the_status()
    {
        var tenantB = Guid.NewGuid();
        var excluded = Guid.NewGuid();
        var snapshot = new PlatformLedgerSnapshot(Now, [], new Dictionary<Guid, LedgerTenantStats>
        {
            [TenantA] = Stats(TenantA, 10, Now.UtcDateTime.AddHours(-3)),
            [tenantB] = Stats(tenantB, 4, Now.UtcDateTime.AddMinutes(-5)),
            [excluded] = Stats(excluded, 2, Now.UtcDateTime),
        });
        var status = new PlatformPrismMonitor.PrismStatus(4, 1, [excluded],
            [new PlatformPrismMonitor.PrismTenantStatus(tenantB, 4, Now.UtcDateTime.AddMinutes(-5), Now.UtcDateTime, 0)], []);

        var dto = PlatformPrismMonitor.Combine(Now, new LedgerSourceStateDto("Reporting", "Ok", null), status, snapshot,
            [(TenantA, "Transfers"), (tenantB, "Visits"), (excluded, "Playwright")]);

        Assert.Equal("Fail", dto.Tenants.Single(t => t.TenantId == TenantA).Status); // applications but nothing in reporting
        var visits = dto.Tenants.Single(t => t.TenantId == tenantB);
        Assert.Equal("Pass", visits.Status);
        Assert.Equal(0, visits.LagMinutes);
        Assert.True(dto.Tenants.Single(t => t.TenantId == excluded).Excluded);
        Assert.Equal(4, dto.ProjectorVersion);
    }

    private static LedgerTenantStats Stats(Guid id, int applications, DateTime lastActivity) =>
        LedgerTenantStats.Unavailable(id, LedgerTokenRefreshState.Configured) with
        {
            DataAvailable = true,
            ApplicationsByStatus = new Dictionary<ApplicationStatus, int> { [ApplicationStatus.InProgress] = applications },
            LastActivityUtc = lastActivity,
        };

    // ---------- Scanning ----------

    [Theory]
    [InlineData(2, "Pass")]
    [InlineData(30, "Warn")]
    [InlineData(100, "Fail")]
    public void Virus_definitions_age_sets_the_status(int hoursOld, string expected)
    {
        var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            status = "ok",
            definitions = new { engineVersion = "1.4.1", signatureVersion = "27500", signatureDate = Now.AddHours(-hoursOld) },
        })).RootElement;

        var dto = PlatformScanningMonitor.ParseDefinitions(json, Now)!;
        Assert.Equal(expected, dto.Status);
        Assert.Equal("27500", dto.SignatureVersion);
        Assert.Null(PlatformScanningMonitor.ParseDefinitions(JsonDocument.Parse("""{"status":"ok"}""").RootElement, Now));
    }

    // ---------- Expiries ----------

    [Fact]
    public void Expiries_warn_and_fail_by_days_left_and_never_return_secrets()
    {
        var monitor = new PlatformExpiriesMonitor(new HttpClient(), Substitute.For<ILedgerAzureCredential>(),
            Substitute.For<ITenantConfigurationProvider>(), Substitute.For<IServiceProvider>(),
            Microsoft.Extensions.Options.Options.Create(new LedgerMonitoringOptions()), NullLogger<PlatformExpiriesMonitor>.Instance);

        var app = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            displayName = "FlexForms Transfers",
            passwordCredentials = new object[]
            {
                new { displayName = "web", hint = "Ab1", endDateTime = Now.AddDays(5), secretText = (string?)null },
                new { displayName = "old", hint = "Zz9", endDateTime = Now.AddDays(200) },
            },
            keyCredentials = new object[] { new { displayName = "cert", endDateTime = Now.AddDays(20) } },
        })).RootElement;

        var items = monitor.Credentials(app, "Transfers", Now).ToList();
        Assert.Equal(["Fail", "Pass", "Warn"], items.Select(i => i.Status));
        Assert.Equal("ClientSecret", items[0].Kind);
        Assert.Equal("Certificate", items[2].Kind);
        Assert.Contains("Ab1…", items[0].Detail);
        Assert.Equal("FlexForms Transfers (Transfers)", items[0].Name);
    }

    [Fact]
    public void Tls_hostnames_come_from_https_tenant_origins_only()
    {
        var tenants = Substitute.For<ITenantConfigurationProvider>();
        tenants.GetAllTenants().Returns([
            new TenantConfiguration(TenantA, "Transfers", new ConfigurationBuilder().Build(),
                ["https://transfers.example.gov.uk", "http://insecure.example.gov.uk", "https://localhost:7001", "https://Transfers.example.gov.uk/x"]),
        ]);
        var monitor = new PlatformExpiriesMonitor(new HttpClient(), Substitute.For<ILedgerAzureCredential>(), tenants,
            Substitute.For<IServiceProvider>(),
            Microsoft.Extensions.Options.Options.Create(new LedgerMonitoringOptions { Expiries = new LedgerExpiryOptions { Hostnames = ["api.example.gov.uk"] } }),
            NullLogger<PlatformExpiriesMonitor>.Instance);

        Assert.Equal(["api.example.gov.uk", "transfers.example.gov.uk"], monitor.Hostnames());
    }

    // ---------- Sign-ins and per-tenant errors ----------

    [Theory]
    [InlineData("jo.bloggs@education.gov.uk", "jo***@ed***.gov.uk")]
    [InlineData("a@b.com", "a***@b***.com")]
    [InlineData("not-an-email", "***")]
    public void Emails_are_masked(string email, string expected) =>
        Assert.Equal(expected, PlatformTenantTelemetryMonitor.MaskEmail(email));

    [Fact]
    public void Tenant_rows_rate_failures_and_count_untagged_requests()
    {
        var tenants = Substitute.For<ITenantConfigurationProvider>();
        tenants.GetAllTenants().Returns([new TenantConfiguration(TenantA, "Transfers", new ConfigurationBuilder().Build(), [])]);
        var monitor = new PlatformTenantTelemetryMonitor(Substitute.For<IAzureMonitorReader>(), tenants,
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new LedgerMonitoringOptions()), NullLogger<PlatformTenantTelemetryMonitor>.Instance);

        string[] columns = ["tenant", "requests", "failed", "p95", "exceptions", "notifyFailures"];
        JsonElement[] Row(params object?[] values) => values.Select(v => JsonSerializer.SerializeToElement(v)).ToArray();
        var table = new LogTable(columns, [Row(TenantA.ToString(), 100, 20, 812.4, 3, 0), Row("", 50, 0, 10.0, 0, 0)]);

        var (rows, untagged) = monitor.TenantRows(table);
        var row = Assert.Single(rows);
        Assert.Equal("Fail", row.Status);
        Assert.Equal(0.2, row.FailureRate);
        Assert.Equal(812, row.P95Ms);
        Assert.Equal(50, untagged);
    }

    [Fact]
    public async Task Maintenance_queries_are_forbidden_to_non_superadmins_and_validate_the_range()
    {
        var permissions = Substitute.For<IPermissionCheckerService>();
        permissions.IsInteractivePlatformAdmin().Returns(false);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerPrismQueryHandler(permissions, Substitute.For<IPlatformPrismMonitor>()).Handle(new(false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerScanningQueryHandler(permissions, Substitute.For<IPlatformScanningMonitor>()).Handle(new(false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerExpiriesQueryHandler(permissions, Substitute.For<IPlatformExpiriesMonitor>()).Handle(new(false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerSignInsQueryHandler(permissions, Substitute.For<IPlatformTenantTelemetryMonitor>()).Handle(new(false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerDeadLettersQueryHandler(permissions, Substitute.For<IPlatformMessagingMonitor>(),
            Substitute.For<IPlatformDeadLetterReader>()).Handle(new("t", "s", null), default)).ErrorCode);

        permissions.IsInteractivePlatformAdmin().Returns(true);
        Assert.Equal(DomainErrorCode.Validation, (await new GetLedgerTenantErrorsQueryHandler(permissions,
            Substitute.For<IPlatformTenantTelemetryMonitor>()).Handle(new("30d", false), default)).ErrorCode);
    }

    [Fact]
    public async Task Monitoring_targets_are_for_platform_admins_only()
    {
        var permissions = Substitute.For<IPermissionCheckerService>();
        var monitor = Substitute.For<IPlatformServicesMonitor>();
        var dto = new LedgerMonitoringTargetsDto([], null, [], [], "https://portal.azure.com");
        monitor.GetTargets().Returns(dto);
        var handler = new GetLedgerMonitoringTargetsQueryHandler(permissions, monitor);

        permissions.IsInteractivePlatformAdmin().Returns(false);
        Assert.False((await handler.Handle(new GetLedgerMonitoringTargetsQuery(), CancellationToken.None)).IsSuccess);

        permissions.IsInteractivePlatformAdmin().Returns(true);
        Assert.Same(dto, (await handler.Handle(new GetLedgerMonitoringTargetsQuery(), CancellationToken.None)).Value);
    }

    [Fact]
    public void Certificate_failures_say_why_the_connection_failed()
    {
        Assert.Equal("Name not found in DNS.", PlatformExpiriesMonitor.ConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)));
        Assert.Equal("Connection refused.", PlatformExpiriesMonitor.ConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)));
        Assert.Equal("Did not answer in time.", PlatformExpiriesMonitor.ConnectFailure(new OperationCanceledException()));
        Assert.Equal("TLS handshake failed.", PlatformExpiriesMonitor.ConnectFailure(new System.Security.Authentication.AuthenticationException()));
        Assert.Equal("Could not connect.", PlatformExpiriesMonitor.ConnectFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AccessDenied)));
    }
}
