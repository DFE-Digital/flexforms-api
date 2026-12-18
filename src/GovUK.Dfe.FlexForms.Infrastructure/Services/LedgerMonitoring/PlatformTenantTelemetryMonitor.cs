using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Per-tenant request health and sign-in health for the Ledger, from the API's request telemetry (each request
/// carries a <c>TenantId</c> custom dimension once the tenant is resolved) and the Test Auth lock table.
/// Requests made before the tag existed, or before tenant resolution, count as untagged.
/// </summary>
public sealed partial class PlatformTenantTelemetryMonitor(
    IAzureMonitorReader monitor,
    ITenantConfigurationProvider tenants,
    IServiceScopeFactory scopes,
    IOptions<LedgerMonitoringOptions> options,
    ILogger<PlatformTenantTelemetryMonitor> logger) : IPlatformTenantTelemetryMonitor
{
    public const int SlowOperations = 10;
    public const int RecentLocks = 20;

    /// <summary>A tenant failing more than this share of requests warns; five times as much fails.</summary>
    public const double FailureWarnRate = 0.02;
    public const double FailureFailRate = 0.10;

    internal const string ErrorsQuery = """
        let reqs = requests | extend tenant = tostring(customDimensions["TenantId"]);
        let notify = dependencies
            | where success == false and (target contains "notifications.service.gov.uk" or name contains "notifications.service.gov.uk")
            | extend tenant = tostring(customDimensions["TenantId"])
            | summarize notifyFailures = count() by tenant;
        let errors = exceptions | extend tenant = tostring(customDimensions["TenantId"]) | summarize exceptions = count() by tenant;
        reqs
        | summarize requests = count(), failed = countif(success == false), p95 = percentile(duration, 95) by tenant
        | join kind=fullouter errors on tenant
        | join kind=fullouter notify on tenant
        | project tenant = coalesce(tenant, tenant1, tenant2), requests = coalesce(requests, 0), failed = coalesce(failed, 0), p95,
                  exceptions = coalesce(exceptions, 0), notifyFailures = coalesce(notifyFailures, 0)
        """;

    internal const string SlowQuery = """
        requests
        | where isnotempty(tostring(customDimensions["TenantId"]))
        | summarize requests = count(), failed = countif(success == false), p95 = percentile(duration, 95) by name
        | where requests >= 5
        | top 10 by p95 desc
        """;

    internal const string SignInQuery = """
        requests
        | where url contains "/tokens/exchange"
        | extend tenant = tostring(customDimensions["TenantId"])
        | summarize exchanges = count(), refused = countif(resultCode in ("401", "403")), failed = countif(toint(resultCode) >= 500) by tenant
        """;

    private static readonly Dictionary<string, TimeSpan> Ranges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1h"] = TimeSpan.FromHours(1),
        ["24h"] = TimeSpan.FromHours(24),
        ["7d"] = TimeSpan.FromDays(7),
    };

    private readonly LedgerResultCache<LedgerTenantErrorsDto> _errors = new(d => d.GeneratedAtUtc, 3);
    private readonly LedgerResultCache<LedgerSignInsDto> _signIns = new(d => d.GeneratedAtUtc, 1);

    public Task<LedgerTenantErrorsDto> GetErrorsAsync(string range, TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _errors.GetAsync(range, maxAge, ct => ReadErrorsAsync(range, ct), cancellationToken);

    public Task<LedgerSignInsDto> GetSignInsAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _signIns.GetAsync("24h", maxAge, ReadSignInsAsync, cancellationToken);

    /// <summary>The API's own Application Insights: the first configured resource (the documented order puts the API first).</summary>
    private LedgerApplicationInsightsResource? ApiResource() =>
        options.Value.ApplicationInsights.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ResourceId));

    internal async Task<LedgerTenantErrorsDto> ReadErrorsAsync(string range, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var resource = ApiResource();
        if (resource is null)
        {
            return new LedgerTenantErrorsDto(now, range, [new LedgerSourceStateDto("Application Insights", "NotConfigured",
                "Add the API's Application Insights resource (first) under Ledger:Monitoring:ApplicationInsights.")], [], [], 0);
        }

        var from = now - Ranges[range];
        try
        {
            var byTenant = monitor.QueryLogsAsync(resource.ResourceId, ErrorsQuery, from, now, cancellationToken);
            var slow = monitor.QueryLogsAsync(resource.ResourceId, SlowQuery, from, now, cancellationToken);
            await Task.WhenAll(byTenant, slow);
            var (rows, untagged) = TenantRows(await byTenant);
            var slowTable = await slow;
            var slowRows = slowTable.Rows.Select(r => new LedgerSlowOperationDto(
                    LedgerMonitoringAssessment.Shorten(slowTable.String(r, "name"), 200) ?? "(unnamed)",
                    slowTable.Long(r, "requests"), slowTable.Long(r, "failed"), Math.Round(slowTable.Double(r, "p95") ?? 0)))
                .ToList();
            return new LedgerTenantErrorsDto(now, range, [new LedgerSourceStateDto("Application Insights", "Ok", null)], rows, slowRows, untagged);
        }
        catch (LedgerSourceException ex)
        {
            if (!ex.IsOff) LogReadFailed(ex, "tenant errors");
            return new LedgerTenantErrorsDto(now, range, [new LedgerSourceStateDto("Application Insights", ex.State, ex.Message)], [], [], 0);
        }
    }

    internal (IReadOnlyList<LedgerTenantErrorsRowDto> Rows, long Untagged) TenantRows(LogTable table)
    {
        var names = tenants.GetAllTenants().ToDictionary(t => t.Id, t => t.Name);
        long untagged = 0;
        var rows = new List<LedgerTenantErrorsRowDto>();
        foreach (var r in table.Rows)
        {
            var requests = table.Long(r, "requests");
            if (!Guid.TryParse(table.String(r, "tenant"), out var id))
            {
                untagged += requests;
                continue;
            }

            var failed = table.Long(r, "failed");
            var rate = requests == 0 ? 0 : (double)failed / requests;
            var notify = table.Long(r, "notifyFailures");
            var status = requests >= 20 && rate >= FailureFailRate ? LedgerMonitoringAssessment.Fail
                : (requests >= 20 && rate >= FailureWarnRate) || notify > 0 ? LedgerMonitoringAssessment.Warn
                : LedgerMonitoringAssessment.Pass;
            rows.Add(new LedgerTenantErrorsRowDto(id, names.GetValueOrDefault(id, id.ToString()), requests, failed, Math.Round(rate, 4),
                table.Double(r, "p95") is { } p ? Math.Round(p) : null, table.Long(r, "exceptions"), notify, status));
        }

        return (rows.OrderByDescending(r => r.Status == LedgerMonitoringAssessment.Fail)
            .ThenByDescending(r => r.Status == LedgerMonitoringAssessment.Warn)
            .ThenByDescending(r => r.FailedRequests)
            .ThenBy(r => r.TenantName, StringComparer.OrdinalIgnoreCase)
            .ToList(), untagged);
    }

    internal async Task<LedgerSignInsDto> ReadSignInsAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var catalogue = tenants.GetAllTenants().ToDictionary(t => t.Id, t => t.Name);
        var locksTask = ReadLocksAsync(catalogue, cancellationToken);

        LedgerSourceStateDto telemetry;
        Dictionary<Guid, (long Exchanges, long Refused, long Failed)> counts = [];
        var resource = ApiResource();
        if (resource is null)
        {
            telemetry = new LedgerSourceStateDto("Application Insights", "NotConfigured",
                "Add the API's Application Insights resource (first) under Ledger:Monitoring:ApplicationInsights.");
        }
        else
        {
            try
            {
                var table = await monitor.QueryLogsAsync(resource.ResourceId, SignInQuery, now.AddHours(-24), now, cancellationToken);
                foreach (var r in table.Rows)
                    if (Guid.TryParse(table.String(r, "tenant"), out var id))
                        counts[id] = (table.Long(r, "exchanges"), table.Long(r, "refused"), table.Long(r, "failed"));
                telemetry = new LedgerSourceStateDto("Application Insights", "Ok", null);
            }
            catch (LedgerSourceException ex)
            {
                if (!ex.IsOff) LogReadFailed(ex, "sign-ins");
                telemetry = new LedgerSourceStateDto("Application Insights", ex.State, ex.Message);
            }
        }

        var (locksState, locks, lockCounts) = await locksTask;
        var haveCounts = telemetry.State == "Ok";
        var rows = catalogue.Select(t =>
            {
                counts.TryGetValue(t.Key, out var c);
                var locked = lockCounts.GetValueOrDefault(t.Key);
                var status = !haveCounts ? (locked > 0 ? LedgerMonitoringAssessment.Warn : LedgerMonitoringAssessment.Pass)
                    : c.Failed > 0 ? LedgerMonitoringAssessment.Fail
                    : (c.Exchanges >= 10 && (double)c.Refused / c.Exchanges >= 0.2) || locked > 0 ? LedgerMonitoringAssessment.Warn
                    : LedgerMonitoringAssessment.Pass;
                return new LedgerSignInTenantDto(t.Key, t.Value, haveCounts ? c.Exchanges : null, haveCounts ? c.Refused : null,
                    haveCounts ? c.Failed : null, locked, status);
            })
            .OrderByDescending(r => r.Status == LedgerMonitoringAssessment.Fail)
            .ThenByDescending(r => r.Status == LedgerMonitoringAssessment.Warn)
            .ThenByDescending(r => r.Refused ?? 0)
            .ThenBy(r => r.TenantName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new LedgerSignInsDto(now, telemetry, locksState, rows, locks);
    }

    private async Task<(LedgerSourceStateDto, IReadOnlyList<LedgerSignInLockDto>, IReadOnlyDictionary<Guid, int>)> ReadLocksAsync(
        IReadOnlyDictionary<Guid, string> catalogue, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TenantConfigDbContext>();
            var counts = await db.TestAuthSignInLocks.AsNoTracking()
                .GroupBy(l => l.TenantId).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
            var recent = await db.TestAuthSignInLocks.AsNoTracking()
                .OrderByDescending(l => l.LockedAtUtc).Take(RecentLocks)
                .Select(l => new { l.TenantId, l.NormalizedEmail, l.LockedAtUtc, l.LockedByEmail })
                .ToListAsync(cancellationToken);
            return (new LedgerSourceStateDto("Test Auth locks", "Ok", null),
                recent.Select(l => new LedgerSignInLockDto(l.TenantId, catalogue.GetValueOrDefault(l.TenantId, l.TenantId.ToString()),
                        MaskEmail(l.NormalizedEmail), new DateTimeOffset(DateTime.SpecifyKind(l.LockedAtUtc, DateTimeKind.Utc)),
                        string.IsNullOrWhiteSpace(l.LockedByEmail) ? null : MaskEmail(l.LockedByEmail)))
                    .ToList(),
                counts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogReadFailed(ex, "Test Auth locks");
            return (new LedgerSourceStateDto("Test Auth locks", "Unavailable", "The lock table could not be read."), [], new Dictionary<Guid, int>());
        }
    }

    /// <summary><c>jo***@ed***.gov.uk</c>: enough to recognise a colleague, not to harvest an address.</summary>
    internal static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0) return "***";
        var local = email[..at];
        var domain = email[(at + 1)..];
        var dot = domain.IndexOf('.');
        var host = dot > 0 ? domain[..dot] : domain;
        var rest = dot > 0 ? domain[dot..] : "";
        static string Keep(string s, int n) => s.Length <= n ? s[..Math.Min(1, s.Length)] + "***" : s[..n] + "***";
        return $"{Keep(local, 2)}@{Keep(host, 2)}{rest}".ToLowerInvariant();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: {Source} could not be read")]
    private partial void LogReadFailed(Exception ex, string source);
}
