using System.Net.Http;
using GovUK.Dfe.CoreLibs.Testing.AutoFixture.Attributes;
using GovUK.Dfe.CoreLibs.Testing.Mocks.WebApplicationFactory;
using GovUK.Dfe.FlexForms.Api.Client.Contracts;
using GovUK.Dfe.FlexForms.Tests.Common.Customizations;

using static GovUK.Dfe.FlexForms.Api.Tests.Integration.Controllers.TenantAdminHttpTestKit;

namespace GovUK.Dfe.FlexForms.Api.Tests.Integration.Controllers;

/// <summary>
/// The SuperAdmin Ledger endpoints over HTTP against the seeded EA database. The snapshot source reports a
/// database it cannot query as unreachable instead of failing, so these tests assert that real counts load:
/// a query EF cannot translate would otherwise only show up as "data unavailable".
/// </summary>
public class PlatformLedgerControllerTests
{
    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Ledger_IsRefusedToATenantAdmin(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, Admin());

        Assert.Equal(403, (await ApiErrorAsync(() => client.GetLedgerOverviewAsync("7d"))).Status);
        Assert.Equal(403, (await ApiErrorAsync(() => client.GetLedgerTenantsAsync())).Status);
        Assert.Equal(403, (await ApiErrorAsync(() => client.GetLedgerTenantDetailAsync(TenantId))).Status);
        Assert.Equal(403, (await ApiErrorAsync(() => client.GetLedgerPlatformHealthAsync())).Status);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Tenants_SuperAdminSeesTheSeededCounts(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());

        var result = await client.GetLedgerTenantsAsync(refresh: true);

        var tenant = Assert.Single(result.Tenants, t => t.TenantId == TenantId);
        Assert.True(tenant.DataAvailable);
        Assert.Equal(2, tenant.ActiveMemberCount);
        Assert.Equal(1, tenant.TenantAdminCount);
        Assert.Equal(1, tenant.TemplateCount);
        Assert.Equal(1, tenant.LiveTemplateCount);
        Assert.Equal(14, tenant.DailyApplicationsLast14Days.Count);
        Assert.True(tenant.DailyApplicationsLast14Days[^1] >= 1);
        Assert.True(tenant.ApplicationsLast30Days >= 1);
        Assert.NotNull(tenant.LastActivityUtc);
        Assert.DoesNotContain(tenant.Issues, i => i.Code is "database" or "tenant-admin" or "live-template");
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Overview_CountsTodaysApplicationsInEveryRange(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());

        var day = await client.GetLedgerOverviewAsync("24h", refresh: true);
        var week = await client.GetLedgerOverviewAsync("7d");
        var month = await client.GetLedgerOverviewAsync("30d");

        Assert.Equal(24, day.Series.Count);
        Assert.Equal(7, week.Series.Count);
        Assert.Equal(30, month.Series.Count);
        Assert.All([day, week, month], o => Assert.True(o.ApplicationsCreated >= 1));
        Assert.True(week.Series[^1].Created >= 1);
        Assert.Empty(week.UnavailableTenants);
        Assert.True(week.TenantAdminCount >= 1);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Overview_RejectsAnUnknownRange(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());

        Assert.Equal(400, (await ApiErrorAsync(() => client.GetLedgerOverviewAsync("1y"))).Status);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Overview_CustomRange_ReturnsOnePointPerDay(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());
        var today = DateTime.UtcNow.Date;

        var overview = await client.GetLedgerOverviewAsync(from: today.AddDays(-89), to: today, refresh: true);

        Assert.Equal("custom", overview.Range);
        Assert.Equal(90, overview.Series.Count);
        Assert.Equal(today, overview.Series[^1].BucketStartUtc.UtcDateTime.Date);
        Assert.True(overview.Series[^1].Created >= 1);
        Assert.True(overview.ApplicationsCreated >= 1);
        Assert.Empty(overview.UnavailableTenants);
        Assert.True(overview.TenantAdminCount >= 1);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Overview_CustomRange_LeavesOutApplicationsAfterTheRange(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());
        var today = DateTime.UtcNow.Date;

        var overview = await client.GetLedgerOverviewAsync(from: today.AddDays(-30), to: today.AddDays(-1));

        Assert.Equal(30, overview.Series.Count);
        Assert.Equal(0, overview.ApplicationsCreated);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Overview_CustomRange_RejectsBadDates(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());
        var today = DateTime.UtcNow.Date;

        Assert.Equal(400, (await ApiErrorAsync(() => client.GetLedgerOverviewAsync(from: today, to: today.AddDays(-1)))).Status);
        Assert.Equal(400, (await ApiErrorAsync(() => client.GetLedgerOverviewAsync(from: today.AddDays(-400), to: today))).Status);
        Assert.Equal(400, (await ApiErrorAsync(() => client.GetLedgerOverviewAsync(from: today))).Status);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task TenantDetail_ShowsTemplatesStatusesAndChecks(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());

        var detail = await client.GetLedgerTenantDetailAsync(TenantId, refresh: true);

        Assert.True(detail.DataAvailable);
        var template = Assert.Single(detail.Templates);
        Assert.Equal("Employee Onboarding", template.Name);
        Assert.Equal("1.0.0", template.LatestVersion);
        Assert.True(template.OpenApplications >= 1);
        Assert.Contains(detail.ApplicationsByStatus, s => s.Label == "In progress" && s.Count >= 1);
        Assert.Contains(detail.MembersByRole, r => r.Label == "Admin" && r.Count == 1);
        Assert.Contains(detail.Checks, c => c.Code == "database" && c.Status == "Pass");
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task TenantDetail_UnknownTenantIsNotFound(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());

        Assert.Equal(404, (await ApiErrorAsync(() => client.GetLedgerTenantDetailAsync(Guid.NewGuid()))).Status);
    }

    [Theory]
    [CustomAutoData(typeof(CustomWebApplicationDbContextFactoryCustomization))]
    public async Task Health_ReportsEachDatabaseWithoutServerNames(
        CustomWebApplicationDbContextFactory<Program> factory, IPlatformLedgerClient client, HttpClient httpClient)
    {
        CallAs(factory, httpClient, SuperAdmin());

        var health = await client.GetLedgerPlatformHealthAsync(refresh: true);

        var database = Assert.Single(health.Databases);
        Assert.True(database.Reachable);
        Assert.Equal("Database 1", database.Label);
        Assert.Null(database.Error);
        Assert.True(health.TenantCount >= 1);
    }
}
