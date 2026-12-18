using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Exceptions panel of the Ledger: one set of fixed queries per configured Application Insights resource
/// (no user text ever reaches a query), merged across resources. Each resource reports its own state.
/// </summary>
public sealed partial class PlatformExceptionsMonitor(
    IAzureMonitorReader monitor,
    ITenantConfigurationProvider tenants,
    IOptions<LedgerMonitoringOptions> options,
    ILogger<PlatformExceptionsMonitor> logger) : IPlatformExceptionsMonitor
{
    public const int RecentLimit = 50;
    public const int GroupLimit = 20;

    internal const string RecentQuery = """
        exceptions
        | project timestamp, itemId, problemId, type, outerMessage, cloud_RoleName, operation_Name, operation_Id,
                  tenantId = tostring(customDimensions["TenantId"])
        | order by timestamp desc
        | take 50
        """;

    internal const string GroupQuery = """
        exceptions
        | summarize total = count(), lastSeen = max(timestamp), type = take_any(type), message = take_any(outerMessage),
                    roles = make_set(cloud_RoleName, 5), tenants = make_set(tostring(customDimensions["TenantId"]), 10)
                    by problemId
        | top 20 by total desc
        """;

    internal static string SeriesQuery(string bin) => $"""
        exceptions
        | summarize total = count() by bucket = bin(timestamp, {bin})
        """;

    private readonly LedgerResultCache<LedgerExceptionsDto> _cache = new(d => d.GeneratedAtUtc, 3);

    public Task<LedgerExceptionsDto> GetAsync(string range, TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _cache.GetAsync(range, maxAge, ct => ReadAsync(range, ct), cancellationToken);

    internal static (TimeSpan Length, TimeSpan Bucket, string Bin) Window(string range) => range switch
    {
        "1h" => (TimeSpan.FromHours(1), TimeSpan.FromMinutes(5), "5m"),
        "7d" => (TimeSpan.FromDays(7), TimeSpan.FromDays(1), "1d"),
        _ => (TimeSpan.FromHours(24), TimeSpan.FromHours(1), "1h"),
    };

    internal async Task<LedgerExceptionsDto> ReadAsync(string range, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var (length, bucket, bin) = Window(range);
        var to = now;
        var from = now - length;
        var settings = options.Value;
        var resources = settings.ApplicationInsights
            .Where(r => !string.IsNullOrWhiteSpace(r.ResourceId))
            .ToList();

        if (resources.Count == 0)
        {
            return new LedgerExceptionsDto(now, range, from, to,
                [new LedgerSourceStateDto("Application Insights", "NotConfigured",
                    "Add Application Insights resources under Ledger:Monitoring:ApplicationInsights.")],
                0, [], [], []);
        }

        var tenantNames = tenants.GetAllTenants().ToDictionary(t => t.Id, t => t.Name);
        var reads = await Task.WhenAll(resources.Select(r => ReadResourceAsync(r, from, to, bin, cancellationToken)));

        var sources = reads.Select(r => r.State).ToList();
        var ok = reads.Where(r => r.State.State == "Ok").ToList();

        string? TenantName(Guid? id) => id is { } g && tenantNames.TryGetValue(g, out var n) ? n : null;

        var recent = ok.SelectMany(r => r.Recent.Rows.Select(row =>
            {
                var t = r.Recent;
                var at = t.Time(row, "timestamp") ?? now;
                var tenantId = Guid.TryParse(t.String(row, "tenantId"), out var g) ? g : (Guid?)null;
                return new LedgerExceptionDto(
                    at, r.Name, t.String(row, "cloud_RoleName"), t.String(row, "problemId"), t.String(row, "type"),
                    LedgerMonitoringAssessment.Shorten(t.String(row, "outerMessage")),
                    t.String(row, "operation_Name"), t.String(row, "operation_Id"), tenantId, TenantName(tenantId),
                    LedgerMonitoringAssessment.ExceptionDetailsUrl(settings.PortalBaseUrl, r.ResourceId, t.String(row, "itemId"), at));
            }))
            .OrderByDescending(e => e.TimestampUtc)
            .Take(RecentLimit)
            .ToList();

        var groups = ok.SelectMany(r => r.Groups.Rows.Select(row =>
            {
                var t = r.Groups;
                var problemId = t.String(row, "problemId");
                var names = t.Strings(row, "tenants")
                    .Select(s => Guid.TryParse(s, out var g) ? TenantName(g) ?? s : null)
                    .Where(s => s is not null).Select(s => s!).Distinct().ToList();
                return new LedgerExceptionGroupDto(
                    r.Name, problemId, t.String(row, "type"), LedgerMonitoringAssessment.Shorten(t.String(row, "message")),
                    t.Long(row, "total"), t.Strings(row, "roles"), names, t.Time(row, "lastSeen") ?? now,
                    problemId is null ? null : LedgerMonitoringAssessment.LogsQueryUrl(settings.PortalBaseUrl, r.ResourceId,
                        $"exceptions\n| where problemId == \"{problemId.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"\n| order by timestamp desc", from, to));
            }))
            .OrderByDescending(g => g.Count)
            .Take(GroupLimit)
            .ToList();

        var series = Buckets(ok.Select(r => r.Series), from, to, bucket);
        var total = ok.Sum(r => r.Series.Rows.Sum(row => r.Series.Long(row, "total")));

        return new LedgerExceptionsDto(now, range, from, to, sources, total, series, groups, recent);
    }

    internal static IReadOnlyList<LedgerMetricPointDto> Buckets(IEnumerable<LogTable> tables, DateTimeOffset from, DateTimeOffset to, TimeSpan bucket)
    {
        var start = new DateTimeOffset(from.UtcTicks - from.UtcTicks % bucket.Ticks, TimeSpan.Zero);
        var count = (int)Math.Ceiling((to - start) / bucket);
        var values = new long[Math.Max(count, 1)];
        foreach (var table in tables)
        {
            foreach (var row in table.Rows)
            {
                if (table.Time(row, "bucket") is not { } at) continue;
                var i = (int)((at - start) / bucket);
                if (i >= 0 && i < values.Length) values[i] += table.Long(row, "total");
            }
        }
        return values.Select((v, i) => new LedgerMetricPointDto(start + bucket * i, v)).ToList();
    }

    private async Task<ResourceRead> ReadResourceAsync(
        LedgerApplicationInsightsResource resource, DateTimeOffset from, DateTimeOffset to, string bin, CancellationToken cancellationToken)
    {
        var name = string.IsNullOrWhiteSpace(resource.Name) ? "Application Insights" : resource.Name;
        try
        {
            var recent = monitor.QueryLogsAsync(resource.ResourceId, RecentQuery, from, to, cancellationToken);
            var groups = monitor.QueryLogsAsync(resource.ResourceId, GroupQuery, from, to, cancellationToken);
            var series = monitor.QueryLogsAsync(resource.ResourceId, SeriesQuery(bin), from, to, cancellationToken);
            await Task.WhenAll(recent, groups, series);
            return new ResourceRead(name, resource.ResourceId, new LedgerSourceStateDto(name, "Ok", null), await recent, await groups, await series);
        }
        catch (LedgerSourceException ex)
        {
            if (!ex.IsOff) LogResourceFailed(ex, name);
            var empty = new LogTable([], []);
            return new ResourceRead(name, resource.ResourceId, new LedgerSourceStateDto(name, ex.State, ex.Message), empty, empty, empty);
        }
    }

    private sealed record ResourceRead(string Name, string ResourceId, LedgerSourceStateDto State, LogTable Recent, LogTable Groups, LogTable Series);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: exceptions could not be read from {Resource}")]
    private partial void LogResourceFailed(Exception ex, string resource);
}
