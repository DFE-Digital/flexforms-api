using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure.Configurations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Reporting (Prism) freshness for the Ledger: Prism's <c>GET api/control/status</c> compared with the API's own
/// per-tenant counts. Read-only; the same caller and token as the reporting export settings.
/// </summary>
public sealed partial class PlatformPrismMonitor(
    HttpClient http,
    IPrismAccessTokenSource tokens,
    IPlatformLedgerSnapshotSource snapshots,
    ITenantConfigurationProvider tenants,
    IOptions<PrismControlApiOptions> prism,
    ILogger<PlatformPrismMonitor> logger) : IPlatformPrismMonitor
{
    internal const string StatusPath = "api/control/status";

    /// <summary>Reporting this far behind FlexForms warns; a day behind fails.</summary>
    public static readonly TimeSpan LagWarn = TimeSpan.FromHours(1);
    public static readonly TimeSpan LagFail = TimeSpan.FromDays(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly LedgerResultCache<LedgerPrismDto> _cache = new(d => d.GeneratedAtUtc, 1);

    public Task<LedgerPrismDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _cache.GetAsync("all", maxAge, ReadAsync, cancellationToken);

    internal async Task<LedgerPrismDto> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var snapshotTask = snapshots.GetAsync(LedgerAssessmentAges.Snapshot, cancellationToken);
        var (state, status) = await ReadStatusAsync(cancellationToken);
        var snapshot = await snapshotTask;
        return Combine(now, state, status, snapshot, tenants.GetAllTenants().Select(t => (t.Id, t.Name)).ToList());
    }

    internal static LedgerPrismDto Combine(
        DateTimeOffset now,
        LedgerSourceStateDto state,
        PrismStatus? status,
        PlatformLedgerSnapshot snapshot,
        IReadOnlyList<(Guid Id, string Name)> catalogue)
    {
        var names = catalogue.ToDictionary(t => t.Id, t => t.Name);
        var projected = status?.Tenants.ToDictionary(t => t.TenantId) ?? [];
        var excluded = status?.ExcludedTenantIds.ToHashSet() ?? [];

        var rows = catalogue.Select(t =>
        {
            snapshot.Tenants.TryGetValue(t.Id, out var stats);
            int? applications = stats is { DataAvailable: true } ? stats.ApplicationsByStatus.Values.Sum() : null;
            DateTimeOffset? lastChange = stats?.LastActivityUtc is { } a ? new DateTimeOffset(DateTime.SpecifyKind(a, DateTimeKind.Utc)) : null;
            projected.TryGetValue(t.Id, out var p);
            DateTimeOffset? lastProjected = p?.LatestSourceChangeAt is { } q ? new DateTimeOffset(DateTime.SpecifyKind(q, DateTimeKind.Utc)) : null;
            int? projectedCount = status is null ? null : p?.Applications ?? 0;

            // Minutes FlexForms' latest change is ahead of reporting's; 0 when reporting has caught up.
            int? lag = lastChange is { } c && lastProjected is { } l ? (int)Math.Max(0, Math.Round((c - l).TotalMinutes)) : null;

            var isExcluded = excluded.Contains(t.Id);
            var rowStatus = isExcluded || status is null || applications is null ? LedgerMonitoringAssessment.Pass
                : applications > 0 && p is null ? LedgerMonitoringAssessment.Fail
                : lag is { } m && TimeSpan.FromMinutes(m) >= LagFail ? LedgerMonitoringAssessment.Fail
                : lag is { } w && TimeSpan.FromMinutes(w) >= LagWarn ? LedgerMonitoringAssessment.Warn
                : (p?.OutdatedProjections ?? 0) > 0 || projectedCount < applications ? LedgerMonitoringAssessment.Warn
                : LedgerMonitoringAssessment.Pass;

            return new LedgerPrismTenantDto(t.Id, t.Name, applications, projectedCount, lastChange, lastProjected, lag,
                p?.OutdatedProjections ?? 0, isExcluded, rowStatus);
        })
        .OrderByDescending(r => r.Status == LedgerMonitoringAssessment.Fail)
        .ThenByDescending(r => r.Status == LedgerMonitoringAssessment.Warn)
        .ThenBy(r => r.TenantName, StringComparer.OrdinalIgnoreCase)
        .ToList();

        var operations = (status?.Operations ?? []).Select(o => new LedgerPrismOperationDto(
                o.OperationId, o.Kind, o.TenantId, o.TenantId is { } id && names.TryGetValue(id, out var n) ? n : null,
                o.Status, o.ApplicationsScanned, o.MessagesEnqueued,
                new DateTimeOffset(DateTime.SpecifyKind(o.CreatedAt, DateTimeKind.Utc)),
                o.CompletedAt is { } done ? new DateTimeOffset(DateTime.SpecifyKind(done, DateTimeKind.Utc)) : null,
                LedgerMonitoringAssessment.Shorten(o.Error, 300)))
            .ToList();

        return new LedgerPrismDto(now, state, status?.ProjectorVersion, status?.ContractVersion, rows, operations);
    }

    private async Task<(LedgerSourceStateDto, PrismStatus?)> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var settings = prism.Value;
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)
            || (string.IsNullOrEmpty(settings.DevelopmentKey) && string.IsNullOrWhiteSpace(settings.Scope)))
        {
            return (new LedgerSourceStateDto("Reporting", "NotConfigured", "Set Prism:ControlApi:BaseUrl and Scope to see reporting freshness."), null);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(settings.BaseUrl.TrimEnd('/') + "/"), StatusPath));
            if (!string.IsNullOrEmpty(settings.DevelopmentKey))
                request.Headers.Add(PrismReportingExportPolicyService.DevelopmentKeyHeader, settings.DevelopmentKey);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(settings.Scope!, timeout.Token));

            using var response = await http.SendAsync(request, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (new LedgerSourceStateDto("Reporting", "Forbidden", $"Reporting refused the API (HTTP {(int)response.StatusCode})."), null);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (new LedgerSourceStateDto("Reporting", "Unavailable", "Reporting has no status endpoint yet. Deploy a Prism build with api/control/status."), null);
            if (!response.IsSuccessStatusCode)
                return (new LedgerSourceStateDto("Reporting", "Unavailable", $"Reporting answered HTTP {(int)response.StatusCode}."), null);

            var body = await response.Content.ReadFromJsonAsync<PrismStatus>(Json, timeout.Token);
            return (new LedgerSourceStateDto("Reporting", "Ok", null), body);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogReadFailed(ex);
            return (new LedgerSourceStateDto("Reporting", "Unavailable",
                ex is OperationCanceledException ? "Reporting did not answer in time." : "Reporting could not be read."), null);
        }
    }

    // Prism's GET api/control/status response (flexforms-prism StatusApi).
    internal sealed record PrismStatus(
        int ProjectorVersion,
        int ContractVersion,
        IReadOnlyList<Guid> ExcludedTenantIds,
        IReadOnlyList<PrismTenantStatus> Tenants,
        IReadOnlyList<PrismOperationStatus> Operations);

    internal sealed record PrismTenantStatus(Guid TenantId, int Applications, DateTime? LatestSourceChangeAt, DateTime? LatestProjectedAt, int OutdatedProjections);

    internal sealed record PrismOperationStatus(
        Guid OperationId, string Kind, Guid? TenantId, string Status, int ApplicationsScanned, int MessagesEnqueued,
        DateTime CreatedAt, DateTime? CompletedAt, string? Error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: reporting status could not be read")]
    private partial void LogReadFailed(Exception ex);
}

/// <summary>How old a database snapshot the maintenance monitors accept (they share the overview's).</summary>
internal static class LedgerAssessmentAges
{
    public static readonly TimeSpan Snapshot = TimeSpan.FromMinutes(5);
}
