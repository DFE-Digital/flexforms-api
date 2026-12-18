using System.Text.Json;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// The file scanning pipeline for the Ledger. FlexForms keeps no scan state (an infected file is deleted), so this
/// reads the scan-result log lines both consumers write (ScanResultConsumer), the scan request backlog on
/// Service Bus, and the virus definitions ClamAV reports on <c>/healthz</c>.
/// </summary>
public sealed partial class PlatformScanningMonitor(
    HttpClient http,
    IAzureMonitorReader monitor,
    IPlatformMessagingMonitor messaging,
    ITenantConfigurationProvider tenants,
    IOptions<LedgerMonitoringOptions> options,
    ILogger<PlatformScanningMonitor> logger) : IPlatformScanningMonitor
{
    public const string RequestsTopic = "file-scanner-requests";
    public const int RecentLimit = 20;
    public static readonly TimeSpan DefinitionsWarn = TimeSpan.FromDays(1);
    public static readonly TimeSpan DefinitionsFail = TimeSpan.FromDays(3);

    // Both the API's and Web's ScanResultConsumer log each result, so files are counted once per resource by id.
    internal const string OutcomeQuery = """
        traces
        | where message startswith "File is clean" or message startswith "File is infected" or message startswith "File scan result unknown"
        | extend fileId = tostring(customDimensions["FileId"]),
                 outcome = case(message startswith "File is infected", "infected", message startswith "File is clean", "clean", "error")
        | summarize clean = dcountif(fileId, outcome == "clean"), infected = dcountif(fileId, outcome == "infected"),
                    errors = dcountif(fileId, outcome == "error")
        """;

    internal const string InfectedQuery = """
        traces
        | where message startswith "File is infected"
        | project timestamp, fileId = tostring(customDimensions["FileId"]), tenantId = tostring(customDimensions["TenantId"]),
                  malware = tostring(customDimensions["MalwareName"])
        | order by timestamp desc
        | take 20
        """;

    private readonly LedgerResultCache<LedgerScanningDto> _cache = new(d => d.GeneratedAtUtc, 1);

    public Task<LedgerScanningDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _cache.GetAsync("all", maxAge, ReadAsync, cancellationToken);

    internal async Task<LedgerScanningDto> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var telemetryTask = ReadTelemetryAsync(now, cancellationToken);
        var definitionsTask = ReadDefinitionsAsync(now, cancellationToken);
        var busTask = messaging.GetAsync(LedgerAssessmentAges.Snapshot, cancellationToken);
        await Task.WhenAll(telemetryTask, definitionsTask, busTask);

        var (telemetryState, clean, infected, errors, recent) = await telemetryTask;
        var (engineState, definitions) = await definitionsTask;
        var bus = await busTask;
        var requests = bus.Queues.State == "Ok"
            ? bus.Topics.Where(t => string.Equals(t.Name, RequestsTopic, StringComparison.OrdinalIgnoreCase))
                .Sum(t => t.Subscriptions.Sum(s => s.ActiveMessages))
            : (long?)null;

        return new LedgerScanningDto(now, telemetryState, engineState, clean, infected, errors, requests, definitions, recent);
    }

    private async Task<(LedgerSourceStateDto, long?, long?, long?, IReadOnlyList<LedgerInfectedFileDto>)> ReadTelemetryAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var resources = options.Value.ApplicationInsights.Where(r => !string.IsNullOrWhiteSpace(r.ResourceId)).ToList();
        if (resources.Count == 0)
        {
            return (new LedgerSourceStateDto("Application Insights", "NotConfigured",
                "Add Application Insights resources under Ledger:Monitoring:ApplicationInsights to count scan results."), null, null, null, []);
        }

        var from = now.AddHours(-24);
        var reads = await Task.WhenAll(resources.Select(async r =>
        {
            try
            {
                var outcomes = monitor.QueryLogsAsync(r.ResourceId, OutcomeQuery, from, now, cancellationToken);
                var infected = monitor.QueryLogsAsync(r.ResourceId, InfectedQuery, from, now, cancellationToken);
                await Task.WhenAll(outcomes, infected);
                return (r, outcomes: await outcomes, infected: await infected, error: (LedgerSourceException?)null);
            }
            catch (LedgerSourceException ex)
            {
                if (!ex.IsOff) LogReadFailed(ex, r.Name);
                return (r, outcomes: (LogTable?)null, infected: (LogTable?)null, error: ex);
            }
        }));

        var ok = reads.Where(x => x.error is null).ToList();
        var state = Combined(reads.Select(x => (x.r.Name, x.error)).ToList());
        if (ok.Count == 0) return (state, null, null, null, []);

        // The same result is logged in each consumer's resource: take the largest count, not the sum.
        long Max(string column) => ok.Max(x => x.outcomes!.Rows.Sum(row => x.outcomes.Long(row, column)));

        var names = tenants.GetAllTenants().ToDictionary(t => t.Id, t => t.Name);
        var recent = ok.SelectMany(x => x.infected!.Rows.Select(row =>
            {
                var t = x.infected;
                var tenantId = Guid.TryParse(t.String(row, "tenantId"), out var g) ? g : (Guid?)null;
                return (FileId: t.String(row, "fileId"), Dto: new LedgerInfectedFileDto(t.Time(row, "timestamp") ?? now, tenantId,
                    tenantId is { } id && names.TryGetValue(id, out var n) ? n : null, LedgerMonitoringAssessment.Shorten(t.String(row, "malware"), 120)));
            }))
            .GroupBy(x => x.FileId ?? Guid.NewGuid().ToString())
            .Select(g => g.OrderBy(x => x.Dto.TimestampUtc).First().Dto)
            .OrderByDescending(d => d.TimestampUtc)
            .Take(RecentLimit)
            .ToList();

        return (state, Max("clean"), Max("infected"), Max("errors"), recent);
    }

    private async Task<(LedgerSourceStateDto, LedgerVirusDefinitionsDto?)> ReadDefinitionsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var url = options.Value.Services
            .LastOrDefault(s => string.Equals(s.Key, "clamav", StringComparison.OrdinalIgnoreCase) && s.Enabled)?.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            return (new LedgerSourceStateDto("ClamAV", "NotConfigured",
                "Set the clamav service's Url (its /healthz) under Ledger:Monitoring:Services to see the virus definitions."), null);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60)));
        try
        {
            using var response = await http.GetAsync(url, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return (new LedgerSourceStateDto("ClamAV", "Unavailable", $"ClamAV health answered HTTP {(int)response.StatusCode}."), null);

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var definitions = ParseDefinitions(doc.RootElement, now);
            return definitions is null
                ? (new LedgerSourceStateDto("ClamAV", "Unavailable",
                    "ClamAV's health check does not report its definitions. Deploy an rsd-clamav-api build that does, or clamd did not answer."), null)
                : (new LedgerSourceStateDto("ClamAV", "Ok", null), definitions);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            LogReadFailed(ex, "ClamAV");
            return (new LedgerSourceStateDto("ClamAV", "Unavailable",
                ex is OperationCanceledException ? "ClamAV did not answer in time." : "ClamAV's health could not be read."), null);
        }
    }

    /// <summary>The <c>definitions</c> object of rsd-clamav-api's <c>/healthz</c>, with a status from its age.</summary>
    internal static LedgerVirusDefinitionsDto? ParseDefinitions(JsonElement health, DateTimeOffset now)
    {
        if (health.ValueKind != JsonValueKind.Object) return null;
        var definitions = health.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, "definitions", StringComparison.OrdinalIgnoreCase)).Value;
        if (definitions.ValueKind != JsonValueKind.Object) return null;

        string? Text(string name) => definitions.EnumerateObject()
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } v
            ? LedgerMonitoringAssessment.Shorten(v.GetString(), 40) : null;

        DateTimeOffset? published = DateTimeOffset.TryParse(Text("signatureDate"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime() : null;

        var status = published is null ? LedgerMonitoringAssessment.Warn
            : now - published > DefinitionsFail ? LedgerMonitoringAssessment.Fail
            : now - published > DefinitionsWarn ? LedgerMonitoringAssessment.Warn
            : LedgerMonitoringAssessment.Pass;
        return new LedgerVirusDefinitionsDto(Text("engineVersion"), Text("signatureVersion"), published, status);
    }

    internal static LedgerSourceStateDto Combined(IReadOnlyList<(string Name, LedgerSourceException? Error)> reads)
    {
        var failures = reads.Where(r => r.Error is not null).ToList();
        return failures.Count == 0
            ? new LedgerSourceStateDto("Application Insights", "Ok", null)
            : new LedgerSourceStateDto("Application Insights",
                failures.Count == reads.Count ? failures[0].Error!.State : "Ok",
                string.Join(" ", failures.Select(f => $"{f.Name}: {f.Error!.Message}")));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: scanning source {Source} could not be read")]
    private partial void LogReadFailed(Exception ex, string source);
}
