using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Application.PlatformLedger;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure.Services;
using Microsoft.Extensions.Configuration;

namespace GovUK.Dfe.FlexForms.Application.Tests.PlatformLedger;

public class LedgerAssessmentTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 13, 40, 0, DateTimeKind.Utc);
    private static readonly Guid TenantId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    private static TenantConfiguration Tenant(Dictionary<string, string?>? settings = null) =>
        new(TenantId, "Visits",
            new ConfigurationBuilder().AddInMemoryCollection(settings ?? HealthySettings()).Build(),
            []);

    private static Dictionary<string, string?> HealthySettings() => new()
    {
        ["AzureAd:TenantId"] = "entra-tenant",
        ["AzureAd:ClientId"] = "api-client",
        ["Authentication:Scheme"] = "DfESignIn",
    };

    private static LedgerTenantStats Stats(
        int admins = 1,
        bool live = true,
        int stuckFiles = 0,
        LedgerTokenRefreshState tokenRefresh = LedgerTokenRefreshState.Configured,
        IReadOnlyList<LedgerBucketCount>? createdByDay = null,
        IReadOnlyList<LedgerBucketCount>? createdByHour = null) =>
        new(
            TenantId,
            DataAvailable: true,
            [new("Admin", true, admins), new("User", true, 5), new("Admin", false, 3)],
            [new(Guid.NewGuid(), "Visit request", live, 2, "2.0.0", 4)],
            new Dictionary<ApplicationStatus, int> { [ApplicationStatus.InProgress] = 4, [ApplicationStatus.Submitted] = 2 },
            createdByDay ?? [],
            [],
            createdByHour ?? [],
            [],
            Now,
            new Dictionary<FileValidationStatus, int> { [FileValidationStatus.Pending] = stuckFiles },
            stuckFiles,
            1024,
            tokenRefresh);

    [Fact]
    public void HealthyTenant_PassesEveryCheck()
    {
        var checks = LedgerAssessment.Checks(Tenant(), ["visits.dev"], Stats());

        Assert.All(checks, c => Assert.Equal(LedgerAssessment.Pass, c.Status));
        Assert.Equal(LedgerAssessment.Pass, LedgerAssessment.Overall(checks));
        Assert.Empty(LedgerAssessment.Issues(checks));
    }

    [Fact]
    public void ActiveAdminsOnly_AreCountedAsTenantAdmins()
    {
        Assert.Equal(1, LedgerAssessment.TenantAdmins(Stats()));
        Assert.Equal(6, LedgerAssessment.ActiveMembers(Stats()));
    }

    [Fact]
    public void NoAdmin_IsAFailListedFirst()
    {
        var checks = LedgerAssessment.Checks(Tenant(), ["visits.dev"], Stats(admins: 0, live: false));
        var issues = LedgerAssessment.Issues(checks);

        Assert.Equal(LedgerAssessment.Fail, LedgerAssessment.Overall(checks));
        Assert.Equal("tenant-admin", issues[0].Code);
        Assert.Equal("live-template", issues[1].Code);
        Assert.Equal(LedgerAssessment.Warn, issues[1].Severity);
    }

    [Fact]
    public void MissingAzureAdAudience_Fails()
    {
        var settings = HealthySettings();
        settings.Remove("AzureAd:ClientId");

        var checks = LedgerAssessment.Checks(Tenant(settings), ["visits.dev"], Stats());

        Assert.Contains(checks, c => c.Code == "azuread" && c.Status == LedgerAssessment.Fail);
    }

    [Theory]
    [InlineData(LedgerTokenRefreshState.Blank, LedgerAssessment.Fail)]
    [InlineData(LedgerTokenRefreshState.NotInTenantSettings, LedgerAssessment.Warn)]
    [InlineData(LedgerTokenRefreshState.Unknown, LedgerAssessment.Warn)]
    [InlineData(LedgerTokenRefreshState.Configured, LedgerAssessment.Pass)]
    public void TokenRefresh_MapsToSeverity(LedgerTokenRefreshState state, string expected)
    {
        var checks = LedgerAssessment.Checks(Tenant(), ["visits.dev"], Stats(tokenRefresh: state));

        Assert.Equal(expected, checks.Single(c => c.Code == "token-refresh").Status);
    }

    [Fact]
    public void NoHostnameAndStuckFiles_AreReported()
    {
        var checks = LedgerAssessment.Checks(Tenant(), [], Stats(stuckFiles: 3));

        Assert.Contains(checks, c => c.Code == "hostname" && c.Status == LedgerAssessment.Fail);
        Assert.Contains(checks, c => c.Code == "file-scans" && c.Status == LedgerAssessment.Warn && c.Detail.StartsWith("3 file"));
    }

    [Fact]
    public void UnreadableDatabase_FailsAndSkipsDataChecks()
    {
        var checks = LedgerAssessment.Checks(Tenant(), ["visits.dev"],
            LedgerTenantStats.Unavailable(TenantId, LedgerTokenRefreshState.Configured));

        Assert.Contains(checks, c => c.Code == "database" && c.Status == LedgerAssessment.Fail);
        Assert.DoesNotContain(checks, c => c.Code is "tenant-admin" or "live-template" or "file-scans");
    }

    [Theory]
    [InlineData("24h", 24)]
    [InlineData("7d", 7)]
    [InlineData("30d", 30)]
    public void Buckets_EndAtTheCurrentHourOrDay(string range, int count)
    {
        var buckets = LedgerAssessment.Buckets(range, Now);
        var previous = LedgerAssessment.Buckets(range, Now, previous: true);

        Assert.Equal(count, buckets.Count);
        Assert.Equal(range == "24h" ? new DateTime(2026, 12, 15, 13, 0, 0) : new DateTime(2026, 12, 15), buckets[^1]);
        Assert.True(previous[^1] < buckets[0]);
        Assert.Equal(count, previous.Count);
    }

    [Fact]
    public void Overview_SumsTheRangeAndThePreviousWindow()
    {
        var today = Now.Date;
        var stats = Stats(createdByDay:
        [
            new(today, 3),
            new(today.AddDays(-6), 2),
            new(today.AddDays(-7), 5), // previous 7-day window
            new(today.AddDays(-20), 9) // outside both
        ]);
        var snapshot = new PlatformLedgerSnapshot(Now, [], new Dictionary<Guid, LedgerTenantStats> { [TenantId] = stats });

        var overview = LedgerAssessment.Overview("7d", snapshot, [Tenant()], Now);

        Assert.Equal(5, overview.ApplicationsCreated);
        Assert.Equal(5, overview.PreviousApplicationsCreated);
        Assert.Equal(3, overview.Series[^1].Created);
        Assert.Equal(1, overview.TenantAdminCount);
        Assert.Equal(1, overview.LiveTemplateCount);
        Assert.Empty(overview.UnavailableTenants);
    }

    [Theory]
    [InlineData("2026-12-01", "2026-12-15", null)]
    [InlineData("2026-12-15", "2026-12-15", null)]
    [InlineData("2025-12-15", "2026-12-15", null)] // 366 days
    [InlineData("2025-12-14", "2026-12-15", "A custom range can be at most 366 days.")]
    [InlineData("2026-12-10", "2026-12-01", "The from date must be on or before the to date.")]
    [InlineData("2026-12-10", "2026-12-16", "The to date cannot be in the future.")]
    [InlineData("2026-12-10", null, "A custom range needs both a from and a to date.")]
    [InlineData(null, "2026-12-10", "A custom range needs both a from and a to date.")]
    public void ValidateCustomRange_ChecksOrderFutureAndLength(string? from, string? to, string? expected)
    {
        var error = LedgerAssessment.ValidateCustomRange(
            from is null ? null : DateOnly.Parse(from), to is null ? null : DateOnly.Parse(to), DateOnly.FromDateTime(Now));

        Assert.Equal(expected, error);
    }

    [Fact]
    public void CustomReadWindow_CoversTheRangeAndTheSameLengthBefore()
    {
        var (from, to) = LedgerAssessment.CustomReadWindow(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 10));

        Assert.Equal(new DateTime(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc), from);
        Assert.Equal(new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc), to);
    }

    [Fact]
    public void CustomOverview_SumsEachDayAndTheWindowBefore()
    {
        var day = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var activity = new LedgerActivity(Now, day.AddDays(-10), day.AddDays(10),
            new Dictionary<Guid, LedgerTenantActivity>
            {
                [TenantId] = new(TenantId,
                    [new(day, 4), new(day.AddDays(9), 1), new(day.AddDays(-1), 7), new(day.AddDays(10), 99)],
                    [new(day.AddDays(2), 2)])
            },
            []);
        var snapshot = new PlatformLedgerSnapshot(Now, [], new Dictionary<Guid, LedgerTenantStats> { [TenantId] = Stats() });

        var overview = LedgerAssessment.CustomOverview(
            DateOnly.FromDateTime(day), DateOnly.FromDateTime(day.AddDays(9)), activity, snapshot, [Tenant()]);

        Assert.Equal(LedgerAssessment.CustomRange, overview.Range);
        Assert.Equal(10, overview.Series.Count);
        Assert.Equal(day, overview.Series[0].BucketStartUtc.UtcDateTime);
        Assert.Equal(5, overview.ApplicationsCreated);
        Assert.Equal(2, overview.ApplicationsSubmitted);
        Assert.Equal(7, overview.PreviousApplicationsCreated);
        Assert.Equal(1, overview.TenantAdminCount);
        Assert.Empty(overview.UnavailableTenants);
    }

    [Fact]
    public void CustomOverview_NamesTenantsWhoseRangeCouldNotBeRead()
    {
        var activity = new LedgerActivity(Now, Now, Now, new Dictionary<Guid, LedgerTenantActivity>(), [TenantId]);
        var snapshot = new PlatformLedgerSnapshot(Now, [], new Dictionary<Guid, LedgerTenantStats> { [TenantId] = Stats() });

        var overview = LedgerAssessment.CustomOverview(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2), activity, snapshot, [Tenant()]);

        Assert.Equal(["Visits"], overview.UnavailableTenants);
    }

    [Fact]
    public void Overview_NamesTenantsWhoseDataIsMissing()
    {
        var snapshot = new PlatformLedgerSnapshot(Now, [], new Dictionary<Guid, LedgerTenantStats>
        {
            [TenantId] = LedgerTenantStats.Unavailable(TenantId, LedgerTokenRefreshState.Unknown)
        });

        var overview = LedgerAssessment.Overview("24h", snapshot, [Tenant()], Now);

        Assert.Equal(["Visits"], overview.UnavailableTenants);
        Assert.Equal(0, overview.ApplicationsCreated);
    }

    [Fact]
    public void DailyLast14_IsOldestFirstWithZerosForQuietDays()
    {
        var stats = Stats(createdByDay: [new(Now.Date, 4), new(Now.Date.AddDays(-13), 1), new(Now.Date.AddDays(-14), 7)]);

        var line = LedgerAssessment.DailyLast14(stats, Now);

        Assert.Equal(14, line.Count);
        Assert.Equal(1, line[0]);
        Assert.Equal(4, line[^1]);
        Assert.Equal(5, line.Sum());
    }

    [Theory]
    [InlineData("https://idp/token", null, LedgerTokenRefreshState.Configured)]
    [InlineData(null, "https://dsi", LedgerTokenRefreshState.Configured)]
    [InlineData("", "https://dsi", LedgerTokenRefreshState.Blank)]
    [InlineData(null, null, LedgerTokenRefreshState.NotInTenantSettings)]
    public void ClassifyTokenRefresh_MirrorsWeb(string? endpoint, string? authority, LedgerTokenRefreshState expected)
    {
        var settings = new Dictionary<string, string?>();
        if (endpoint is not null) settings["TokenRefresh:TokenEndpoint"] = endpoint;
        if (authority is not null) settings["DfESignIn:Authority"] = authority;

        Assert.Equal(expected, PlatformLedgerSnapshotSource.ClassifyTokenRefresh(settings));
    }
}
