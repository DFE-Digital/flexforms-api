using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Infrastructure.Configurations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Services panel of the Ledger. Built-in entries (API, Web, Prism, file scanner, ClamAV, Redis, Service Bus) plus any
/// in <c>Ledger:Monitoring:Services</c>. Each is checked by what it has: a health URL (GET, 2xx is healthy), a ping
/// (Redis, Service Bus), and its last hour in Application Insights when its role name is set. URLs come only from
/// configuration, never from a request.
/// </summary>
public sealed partial class PlatformServicesMonitor(
    HttpClient http,
    IServiceProvider services,
    IServiceBusQueueReader serviceBus,
    IAzureMonitorReader monitor,
    IOptions<LedgerMonitoringOptions> options,
    IOptions<PrismControlApiOptions> prism,
    ILogger<PlatformServicesMonitor> logger) : IPlatformServicesMonitor
{
    internal const string TelemetryQuery = """
        union
            (requests | summarize requests = count(), failed = countif(success == false), lastSeen = max(timestamp) by cloud_RoleName),
            (exceptions | summarize exceptions = count(), lastSeen = max(timestamp) by cloud_RoleName)
        | summarize requests = sum(requests), failed = sum(failed), exceptions = sum(exceptions), lastSeen = max(lastSeen) by cloud_RoleName
        """;

    private const int MaxBodyBytes = 64 * 1024;

    private readonly LedgerResultCache<LedgerServicesDto> _cache = new(d => d.GeneratedAtUtc, 1);

    public Task<LedgerServicesDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _cache.GetAsync("all", maxAge, ReadAsync, cancellationToken);

    public LedgerMonitoringTargetsDto GetTargets()
    {
        var settings = options.Value;
        var topics = settings.ServiceBus.Topics.Where(t => !string.IsNullOrWhiteSpace(t.Name)).Select(t => t.Name).ToList() is { Count: > 0 } configured
            ? configured
            : PlatformMessagingMonitor.DefaultTopics.Select(t => t.Name).ToList();
        return new LedgerMonitoringTargetsDto(
            settings.ApplicationInsights
                .Where(r => !string.IsNullOrWhiteSpace(r.ResourceId))
                .Select(r => new LedgerTelemetryResourceDto(string.IsNullOrWhiteSpace(r.Name) ? "Application Insights" : r.Name, AzureMonitorReader.NormaliseResourceId(r.ResourceId)))
                .ToList(),
            string.IsNullOrWhiteSpace(settings.ServiceBus.ResourceId) ? null : AzureMonitorReader.NormaliseResourceId(settings.ServiceBus.ResourceId),
            Definitions().Select(d => new LedgerServiceRoleDto(d.Key, d.Name, d.RoleName)).ToList(),
            topics,
            settings.PortalBaseUrl);
    }

    internal sealed record Definition(string Key, string Name, string? Description, string? Url, string? RoleName, bool BuiltInCheck);

    /// <summary>The built-ins with configuration applied, then the extra configured services, in display order.</summary>
    internal IReadOnlyList<Definition> Definitions()
    {
        var prismHealth = string.IsNullOrWhiteSpace(prism.Value.BaseUrl)
            ? null
            : new Uri(new Uri(prism.Value.BaseUrl.TrimEnd('/') + "/"), "api/health").ToString();

        var builtIns = new List<Definition>
        {
            new("api", "FlexForms API", "System of record. This page's data comes from here.", null, null, true),
            new("web", "FlexForms Web", "Applicant and admin site.", null, null, false),
            new("prism", "Prism", "Reporting projection (Function App).", prismHealth, null, false),
            new("file-scanner", "File scanner function", "Reads scan requests and calls ClamAV.", null, null, false),
            new("clamav", "ClamAV API", "Virus scanning engine.", null, null, false),
            new("redis", "Redis", "Sessions, cache, handoff codes, rate limits.", null, null, true),
            new("service-bus", "Service Bus", "Messaging between the API, Web, Prism and the scanner.", null, null, true),
        };

        var configured = options.Value.Services.Where(s => !string.IsNullOrWhiteSpace(s.Key)).ToList();
        var result = new List<Definition>();
        foreach (var b in builtIns)
        {
            var c = configured.LastOrDefault(s => string.Equals(s.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            if (c is { Enabled: false }) continue;
            result.Add(c is null ? b : b with
            {
                Name = string.IsNullOrWhiteSpace(c.Name) ? b.Name : c.Name,
                Description = c.Description ?? b.Description,
                Url = string.IsNullOrWhiteSpace(c.Url) ? b.Url : c.Url,
                RoleName = string.IsNullOrWhiteSpace(c.RoleName) ? b.RoleName : c.RoleName,
            });
        }

        foreach (var c in configured.Where(c => c.Enabled
                     && !builtIns.Any(b => string.Equals(b.Key, c.Key, StringComparison.OrdinalIgnoreCase)))
                 .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()))
        {
            result.Add(new Definition(c.Key, string.IsNullOrWhiteSpace(c.Name) ? c.Key : c.Name, c.Description, c.Url, c.RoleName, false));
        }
        return result;
    }

    internal async Task<LedgerServicesDto> ReadAsync(CancellationToken cancellationToken)
    {
        var definitions = Definitions();
        var telemetryTask = ReadTelemetryAsync(cancellationToken);
        var checks = definitions.Select(d => CheckAsync(d, cancellationToken)).ToList();
        await Task.WhenAll(checks.Cast<Task>().Append(telemetryTask));

        var (telemetryState, telemetry) = await telemetryTask;
        var rows = new List<LedgerServiceDto>();
        for (var i = 0; i < definitions.Count; i++)
        {
            var d = definitions[i];
            var check = await checks[i];
            LedgerServiceTelemetryDto? t = null;
            if (d.RoleName is { } role && telemetry.TryGetValue(role, out var found)) t = found;
            else if (d.RoleName is not null && telemetryState.State == "Ok") t = new LedgerServiceTelemetryDto(0, 0, 0, null);
            rows.Add(Combine(d, check, t));
        }

        return new LedgerServicesDto(DateTimeOffset.UtcNow, rows, telemetryState);
    }

    internal sealed record CheckResult(string Status, string? Detail, int? LatencyMs, int? HttpStatus, string? Version, DateTimeOffset CheckedAt);

    internal static LedgerServiceDto Combine(Definition d, CheckResult? check, LedgerServiceTelemetryDto? telemetry)
    {
        var status = check?.Status;
        var detail = check?.Detail;

        if (telemetry is not null)
        {
            var busy = telemetry.FailedRequests >= 5 && telemetry.FailedRequests * 20 > telemetry.Requests;
            var quiet = telemetry.LastSeenUtc is null;
            var telemetryStatus = busy ? LedgerMonitoringAssessment.Warn : LedgerMonitoringAssessment.Pass;
            if (status is null)
            {
                status = quiet ? LedgerMonitoringAssessment.Unknown : telemetryStatus;
                detail = quiet ? "No telemetry in the last hour." : busy ? "Many failed requests in the last hour." : "Reporting to Application Insights.";
            }
            else if (busy && status == LedgerMonitoringAssessment.Pass)
            {
                status = LedgerMonitoringAssessment.Warn;
                detail = (detail is null ? "" : detail + " · ") + "many failed requests in the last hour";
            }
        }

        status ??= LedgerMonitoringAssessment.Unknown;
        detail ??= "Nothing to check it with. Set a health URL or Application Insights role name in Ledger:Monitoring:Services.";

        return new LedgerServiceDto(d.Key, d.Name, d.Description, status, detail, check?.LatencyMs, check?.HttpStatus, check?.Version,
            check?.CheckedAt ?? DateTimeOffset.UtcNow, telemetry);
    }

    private async Task<CheckResult?> CheckAsync(Definition d, CancellationToken cancellationToken)
    {
        if (d.Key == "api" && d.Url is null)
        {
            return new CheckResult(LedgerMonitoringAssessment.Pass, "Answering this request.", null, null, ApiVersion(), DateTimeOffset.UtcNow);
        }
        if (d.Key == "redis" && d.Url is null) return await PingRedisAsync(cancellationToken);
        if (d.Key == "service-bus" && d.Url is null) return await PingServiceBusAsync(cancellationToken);
        return d.Url is null ? null : await ProbeAsync(d.Key, d.Url, cancellationToken);
    }

    internal async Task<CheckResult> ProbeAsync(string key, string url, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60)));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var ms = (int)started.ElapsedMilliseconds;
            var code = (int)response.StatusCode;
            var version = await ReadVersionAsync(response, timeout.Token);

            var status = response.IsSuccessStatusCode ? LedgerMonitoringAssessment.Pass
                : code >= 500 ? LedgerMonitoringAssessment.Fail
                : LedgerMonitoringAssessment.Warn;
            var slow = status == LedgerMonitoringAssessment.Pass && ms > 3000;
            return new CheckResult(slow ? LedgerMonitoringAssessment.Warn : status,
                $"HTTP {code}" + (slow ? " · slow" : ""), ms, code, version, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogProbeFailed(ex, key);
            return new CheckResult(LedgerMonitoringAssessment.Fail,
                ex is OperationCanceledException ? "Did not answer in time." : "Could not connect.",
                (int)started.ElapsedMilliseconds, null, null, DateTimeOffset.UtcNow);
        }
    }

    private static async Task<string?> ReadVersionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true) return null;
        if (response.Content.Headers.ContentLength is > MaxBodyBytes) return null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxBodyBytes];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken)) > 0) read += n;
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read));
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, "version", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return LedgerMonitoringAssessment.Shorten(p.Value.GetString(), 40);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return null;
    }

    private async Task<CheckResult?> PingRedisAsync(CancellationToken cancellationToken)
    {
        var redis = services.GetService<IConnectionMultiplexer>();
        if (redis is null) return null;
        var started = Stopwatch.StartNew();
        try
        {
            var latency = await redis.GetDatabase().PingAsync().WaitAsync(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60)), cancellationToken);
            var ms = (int)Math.Round(latency.TotalMilliseconds);
            return new CheckResult(ms > 500 ? LedgerMonitoringAssessment.Warn : LedgerMonitoringAssessment.Pass,
                $"Ping {ms} ms", ms, null, null, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException && !cancellationToken.IsCancellationRequested)
        {
            LogPingFailed(ex, "Redis");
            return new CheckResult(LedgerMonitoringAssessment.Fail, "Ping failed.", (int)started.ElapsedMilliseconds, null, null, DateTimeOffset.UtcNow);
        }
    }

    private async Task<CheckResult?> PingServiceBusAsync(CancellationToken cancellationToken)
    {
        if (serviceBus.Namespace is null) return null;
        var started = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60)));
        try
        {
            await serviceBus.PingAsync(timeout.Token);
            var ms = (int)started.ElapsedMilliseconds;
            return new CheckResult(LedgerMonitoringAssessment.Pass, serviceBus.Namespace, ms, null, null, DateTimeOffset.UtcNow);
        }
        catch (UnauthorizedAccessException ex)
        {
            // The namespace answered; only the management read was refused.
            LogPingFailed(ex, "Service Bus");
            return new CheckResult(LedgerMonitoringAssessment.Pass, serviceBus.Namespace + " (answering; management read not allowed)",
                (int)started.ElapsedMilliseconds, null, null, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogPingFailed(ex, "Service Bus");
            return new CheckResult(LedgerMonitoringAssessment.Fail,
                ex is OperationCanceledException ? "Did not answer in time." : "Could not be reached.",
                (int)started.ElapsedMilliseconds, null, null, DateTimeOffset.UtcNow);
        }
    }

    private async Task<(LedgerSourceStateDto, Dictionary<string, LedgerServiceTelemetryDto>)> ReadTelemetryAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, LedgerServiceTelemetryDto>(StringComparer.OrdinalIgnoreCase);
        var resources = options.Value.ApplicationInsights.Where(r => !string.IsNullOrWhiteSpace(r.ResourceId)).ToList();
        if (resources.Count == 0)
        {
            return (new LedgerSourceStateDto("Application Insights", "NotConfigured",
                "Add Application Insights resources under Ledger:Monitoring:ApplicationInsights to see each service's last hour."), result);
        }

        var to = DateTimeOffset.UtcNow;
        var reads = await Task.WhenAll(resources.Select(async r =>
        {
            try
            {
                return (r, table: await monitor.QueryLogsAsync(r.ResourceId, TelemetryQuery, to.AddHours(-1), to, cancellationToken), error: (LedgerSourceException?)null);
            }
            catch (LedgerSourceException ex)
            {
                if (!ex.IsOff) LogPingFailed(ex, r.Name);
                return (r, table: (LogTable?)null, error: ex);
            }
        }));

        foreach (var (_, table, _) in reads)
        {
            if (table is null) continue;
            foreach (var row in table.Rows)
            {
                var role = table.String(row, "cloud_RoleName");
                if (role is null) continue;
                var t = new LedgerServiceTelemetryDto(table.Long(row, "requests"), table.Long(row, "failed"), table.Long(row, "exceptions"), table.Time(row, "lastSeen"));
                result[role] = result.TryGetValue(role, out var prev)
                    ? new LedgerServiceTelemetryDto(prev.Requests + t.Requests, prev.FailedRequests + t.FailedRequests, prev.Exceptions + t.Exceptions,
                        new[] { prev.LastSeenUtc, t.LastSeenUtc }.Max())
                    : t;
            }
        }

        var failures = reads.Where(r => r.error is not null).ToList();
        var state = failures.Count == 0
            ? new LedgerSourceStateDto("Application Insights", "Ok", null)
            : new LedgerSourceStateDto("Application Insights",
                failures.Count == reads.Length ? failures[0].error!.State : "Ok",
                string.Join(" ", failures.Select(f => $"{f.r.Name}: {f.error!.Message}")));
        return (state, result);
    }

    private static string? ApiVersion() =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];

    // Logs the service key, not the URL: a configured URL may carry a function key.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: health check of service {Service} failed")]
    private partial void LogProbeFailed(Exception ex, string service);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: {Source} check failed")]
    private partial void LogPingFailed(Exception ex, string source);
}
