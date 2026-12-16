using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.PlatformLedger.Queries;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.Tenancy.Entities;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace GovUK.Dfe.FlexForms.Application.Tests.PlatformLedger;

public class LedgerMonitoringQueryTests
{
    private readonly IPermissionCheckerService _permissions = Substitute.For<IPermissionCheckerService>();
    private readonly ITenantConfigurationProvider _tenants = Substitute.For<ITenantConfigurationProvider>();
    private static readonly Guid TenantA = Guid.NewGuid();

    public LedgerMonitoringQueryTests()
    {
        _permissions.IsInteractivePlatformAdmin().Returns(true);
        _tenants.GetAllTenants().Returns([new TenantConfiguration(TenantA, "Transfers", new ConfigurationBuilder().Build(), [])]);
    }

    [Fact]
    public async Task Every_monitoring_query_is_forbidden_to_non_superadmins()
    {
        _permissions.IsInteractivePlatformAdmin().Returns(false);

        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerMessagingQueryHandler(_permissions, Substitute.For<IPlatformMessagingMonitor>())
            .Handle(new(false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerServicesQueryHandler(_permissions, Substitute.For<IPlatformServicesMonitor>())
            .Handle(new(false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerExceptionsQueryHandler(_permissions, Substitute.For<IPlatformExceptionsMonitor>())
            .Handle(new("24h", false), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerConfigChangesQueryHandler(_permissions, _tenants, Substitute.For<IPlatformConfigChangeQuery>())
            .Handle(new(null, null, null, null), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Forbidden, (await new GetLedgerTenantExportQueryHandler(_permissions, _tenants,
                Substitute.For<IPlatformLedgerSnapshotSource>(), Substitute.For<IPlatformTenantExportMonitor>())
            .Handle(new(TenantA, false), default)).ErrorCode);
    }

    [Theory]
    [InlineData(null, "24h")]
    [InlineData("1H", "1h")]
    [InlineData("7d", "7d")]
    public async Task Exceptions_range_defaults_and_normalises(string? given, string expected)
    {
        var monitor = Substitute.For<IPlatformExceptionsMonitor>();
        await new GetLedgerExceptionsQueryHandler(_permissions, monitor).Handle(new(given, false), default);
        await monitor.Received(1).GetAsync(expected, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Exceptions_reject_other_ranges()
    {
        var result = await new GetLedgerExceptionsQueryHandler(_permissions, Substitute.For<IPlatformExceptionsMonitor>()).Handle(new("30d", false), default);
        Assert.False(result.IsSuccess);
        Assert.Equal(DomainErrorCode.Validation, result.ErrorCode);
    }

    [Fact]
    public async Task Config_changes_validate_input_and_pass_utc_day_bounds()
    {
        var query = Substitute.For<IPlatformConfigChangeQuery>();
        var handler = new GetLedgerConfigChangesQueryHandler(_permissions, _tenants, query);

        Assert.Equal(DomainErrorCode.Validation, (await handler.Handle(new(null, null, null, 0), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Validation, (await handler.Handle(new(null, null, null, 501), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Validation, (await handler.Handle(new(null, new DateOnly(2026, 2, 1), new DateOnly(2026, 1, 1), null), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.Validation, (await handler.Handle(new(null, new DateOnly(2025, 1, 1), new DateOnly(2026, 6, 1), null), default)).ErrorCode);
        Assert.Equal(DomainErrorCode.NotFound, (await handler.Handle(new(Guid.NewGuid(), null, null, null), default)).ErrorCode);

        await handler.Handle(new(TenantA, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), null), default);
        await query.Received(1).ListAsync(TenantA,
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc), 100, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Config_change_query_lists_newest_first_across_tenants_with_names()
    {
        await using var db = new TenantConfigDbContext(new DbContextOptionsBuilder<TenantConfigDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var tenantB = Guid.NewGuid();
        db.Tenants.AddRange(
            new TenantEntity { Id = TenantA, Name = "Transfers" },
            new TenantEntity { Id = tenantB, Name = "Visits" });
        var t0 = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 5; i++)
        {
            db.TenantSettingAudits.Add(new TenantSettingAuditEntity
            {
                Id = Guid.NewGuid(), TenantId = i % 2 == 0 ? TenantA : tenantB, Category = "AzureAd", Target = "Web",
                Action = "Updated", ActorEmail = $"admin{i}@example.test", ChangedAtUtc = t0.AddHours(i), WasSecret = i == 4,
            });
        }
        await db.SaveChangesAsync();
        var query = new PlatformConfigChangeQuery(db);

        var all = await query.ListAsync(null, null, null, 3);
        Assert.Equal(["admin4@example.test", "admin3@example.test", "admin2@example.test"], all.Changes.Select(c => c.ActorEmail));
        Assert.True(all.HasMore);
        Assert.Equal("Transfers", all.Changes[0].TenantName);
        Assert.True(all.Changes[0].WasSecret);

        var onlyB = await query.ListAsync(tenantB, t0, t0.AddHours(3), 100);
        Assert.Equal(["admin1@example.test"], onlyB.Changes.Select(c => c.ActorEmail));
        Assert.False(onlyB.HasMore);
    }

    [Fact]
    public async Task Tenant_export_passes_snapshot_templates_and_rejects_unknown_tenants()
    {
        var snapshots = Substitute.For<IPlatformLedgerSnapshotSource>();
        var templateId = Guid.NewGuid();
        var stats = LedgerTenantStats.Unavailable(TenantA, LedgerTokenRefreshState.Unknown) with
        {
            Templates = [new LedgerTemplateStats(templateId, "Apply", true, 1, "1.0", 0)],
        };
        snapshots.GetAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformLedgerSnapshot(DateTimeOffset.UtcNow, [], new Dictionary<Guid, LedgerTenantStats> { [TenantA] = stats }));
        var monitor = Substitute.For<IPlatformTenantExportMonitor>();
        var handler = new GetLedgerTenantExportQueryHandler(_permissions, _tenants, snapshots, monitor);

        Assert.Equal(DomainErrorCode.NotFound, (await handler.Handle(new(Guid.NewGuid(), false), default)).ErrorCode);

        await handler.Handle(new(TenantA, true), default);
        await monitor.Received(1).GetAsync(TenantA,
            Arg.Is<IReadOnlyList<(Guid TemplateId, string Name)>>(l => l.Count == 1 && l[0].TemplateId == templateId && l[0].Name == "Apply"),
            TimeSpan.FromSeconds(10), Arg.Any<CancellationToken>());
    }
}
