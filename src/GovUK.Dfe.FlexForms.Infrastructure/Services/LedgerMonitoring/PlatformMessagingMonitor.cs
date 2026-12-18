using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Service Bus panel of the Ledger: each FlexForms topic with its subscriptions' queue depths (management reads)
/// and, when the namespace's resource id is set, messages published and delivered per hour for 24 hours
/// (Azure Monitor <c>IncomingMessages</c> / <c>OutgoingMessages</c> split by <c>EntityName</c>).
/// Read-only; never peeks at or receives messages.
/// </summary>
public sealed partial class PlatformMessagingMonitor(
    IServiceBusQueueReader queues,
    IAzureMonitorReader monitor,
    IOptions<LedgerMonitoringOptions> options,
    ILogger<PlatformMessagingMonitor> logger) : IPlatformMessagingMonitor
{
    // The names match CoreLibs Messaging.Contracts TopicNames (not referenced by Infrastructure; a test pins them).
    internal static readonly IReadOnlyList<LedgerTopicOptions> DefaultTopics =
    [
        new() { Name = "file-scanner-requests", Purpose = "Files to scan. API publishes; the file scanner function reads." },
        new() { Name = "file-scanner-results", Purpose = "Scan results. The file scanner publishes; API and Web read." },
        new() { Name = "flexforms-prism", Purpose = "Prism nudges from the API outbox. Prism's projector reads." },
        new() { Name = "transfer-application-submitted", Purpose = "Event triggers bound by tenants. External RSD consumers read." },
    ];

    internal const string PublishedMetric = "IncomingMessages";
    internal const string DeliveredMetric = "OutgoingMessages";

    private readonly LedgerResultCache<LedgerMessagingDto> _cache = new(d => d.GeneratedAtUtc, 1);

    public Task<LedgerMessagingDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _cache.GetAsync("all", maxAge, ReadAsync, cancellationToken);

    internal async Task<LedgerMessagingDto> ReadAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value.ServiceBus;
        var topics = settings.Topics.Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList() is { Count: > 0 } configured
            ? configured
            : DefaultTopics.ToList();
        var now = DateTimeOffset.UtcNow;

        var queuesTask = ReadQueuesAsync(topics, cancellationToken);
        var metricsTask = ReadMetricsAsync(settings.ResourceId, now, cancellationToken);
        await Task.WhenAll(queuesTask, metricsTask);

        var (queueState, runtimes) = await queuesTask;
        var (metricsState, metrics) = await metricsTask;

        var rows = topics.Select(t =>
        {
            runtimes.TryGetValue(t.Name, out var runtime);
            return LedgerMonitoringAssessment.Topic(t, runtime, metrics, now, settings);
        }).ToList();

        return new LedgerMessagingDto(now, queues.Namespace, queueState, metricsState, rows);
    }

    private async Task<(LedgerSourceStateDto, Dictionary<string, TopicReading>)> ReadQueuesAsync(
        IReadOnlyList<LedgerTopicOptions> topics, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, TopicReading>(StringComparer.OrdinalIgnoreCase);
        if (queues.Namespace is null)
        {
            return (new LedgerSourceStateDto("Service Bus", "NotConfigured",
                "Set Ledger:Monitoring:ServiceBus:FullyQualifiedNamespace, or ConnectionStrings:ServiceBus with the Manage right."), result);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60) * 2));
        try
        {
            var reads = topics.Select(async t =>
            {
                var topic = await queues.GetTopicAsync(t.Name, timeout.Token);
                var subs = topic is null ? [] : await queues.GetSubscriptionsAsync(t.Name, timeout.Token);
                return (t.Name, new TopicReading(topic, subs));
            });
            foreach (var (name, reading) in await Task.WhenAll(reads))
                result[name] = reading;
            return (new LedgerSourceStateDto("Service Bus", "Ok", null), result);
        }
        catch (UnauthorizedAccessException ex)
        {
            LogQueuesFailed(ex);
            return (new LedgerSourceStateDto("Service Bus", "Forbidden",
                "Service Bus refused the management read. It needs the Manage right (connection string) or Azure Service Bus Data Owner (identity)."), result);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogQueuesFailed(ex);
            return (new LedgerSourceStateDto("Service Bus", "Unavailable",
                ex is OperationCanceledException ? "Service Bus did not answer in time." : "Service Bus could not be read."), result);
        }
    }

    private async Task<(LedgerSourceStateDto, IReadOnlyList<MetricSeries>)> ReadMetricsAsync(
        string? resourceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return (new LedgerSourceStateDto("Azure Monitor", "NotConfigured",
                "Set Ledger:Monitoring:ServiceBus:ResourceId to see messages published and delivered per hour."), []);
        }

        var to = LedgerMonitoringAssessment.HourCeiling(now);
        try
        {
            var series = await monitor.GetMetricsAsync(
                resourceId, [PublishedMetric, DeliveredMetric], to.AddHours(-24), to, TimeSpan.FromHours(1),
                "EntityName eq '*'", cancellationToken);
            return (new LedgerSourceStateDto("Azure Monitor", "Ok", null), series);
        }
        catch (LedgerSourceException ex)
        {
            if (!ex.IsOff) LogMetricsFailed(ex);
            return (new LedgerSourceStateDto("Azure Monitor", ex.State, ex.Message), []);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: Service Bus queue depths could not be read")]
    private partial void LogQueuesFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: Service Bus metrics could not be read")]
    private partial void LogMetricsFailed(Exception ex);
}

internal sealed record TopicReading(TopicRuntime? Topic, IReadOnlyList<SubscriptionRuntime> Subscriptions);
