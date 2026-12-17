using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>Pure rules for the Ledger's Platform health tab: statuses, series and Azure portal links.</summary>
internal static class LedgerMonitoringAssessment
{
    public const string Pass = "Pass";
    public const string Warn = "Warn";
    public const string Fail = "Fail";
    public const string Unknown = "Unknown";

    public static DateTimeOffset HourCeiling(DateTimeOffset now)
    {
        var floor = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        return floor == now ? floor : floor.AddHours(1);
    }

    public static string Worst(IEnumerable<string> statuses)
    {
        var list = statuses.ToList();
        return list.Contains(Fail) ? Fail : list.Contains(Warn) ? Warn : Pass;
    }

    /// <summary>
    /// True when nothing has read the subscription for longer than <see cref="LedgerServiceBusOptions.AbandonedAfterDays"/>.
    /// A subscription never read at all counts only once it holds messages (a new one may simply be quiet).
    /// </summary>
    public static bool IsAbandoned(SubscriptionRuntime s, LedgerServiceBusOptions settings, DateTimeOffset now) =>
        settings.AbandonedAfterDays > 0
        && (s.AccessedAt is { } at ? now - at > TimeSpan.FromDays(settings.AbandonedAfterDays) : s.ActiveMessages > 0);

    public static string SubscriptionStatus(SubscriptionRuntime s, LedgerServiceBusOptions settings) =>
        s.ActiveMessages > settings.ActiveFailThreshold ? Fail
        : s.ActiveMessages > settings.ActiveWarnThreshold || s.DeadLetterMessages > 0 || s.TransferDeadLetterMessages > 0 ? Warn
        : Pass;

    /// <summary>
    /// True when a metric's <c>entityname</c> belongs to <paramref name="topic"/>: the topic itself, or one of its
    /// subscriptions (<c>topic/subscriptions/name</c>).
    /// </summary>
    public static bool IsEntityOf(string? entity, string topic) =>
        entity is not null
        && (string.Equals(entity, topic, StringComparison.OrdinalIgnoreCase)
            || entity.StartsWith(topic + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>24 hourly points ending at the current hour for one metric and topic, oldest first.</summary>
    public static IReadOnlyList<LedgerMetricPointDto> HourlySeries(
        IReadOnlyList<MetricSeries> metrics, string metric, string topic, DateTimeOffset now)
    {
        var end = HourCeiling(now);
        var buckets = new long[24];
        foreach (var series in metrics.Where(m => string.Equals(m.Metric, metric, StringComparison.OrdinalIgnoreCase)))
        {
            series.Dimensions.TryGetValue("entityname", out var entity);
            if (!IsEntityOf(entity, topic)) continue;
            foreach (var p in series.Points)
            {
                var index = 23 - (int)Math.Floor((end - p.TimestampUtc).TotalHours - 1e-9);
                if (index is >= 0 and < 24) buckets[index] += (long)Math.Round(p.Total);
            }
        }
        return Enumerable.Range(0, 24).Select(i => new LedgerMetricPointDto(end.AddHours(i - 24), buckets[i])).ToList();
    }

    public static LedgerTopicDto Topic(
        LedgerTopicOptions topic,
        TopicReading? reading,
        IReadOnlyList<MetricSeries> metrics,
        DateTimeOffset now,
        LedgerServiceBusOptions settings)
    {
        var subscriptions = (reading?.Subscriptions ?? [])
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new LedgerSubscriptionDto(
                s.Name, s.ActiveMessages, s.DeadLetterMessages, s.TransferDeadLetterMessages, s.TotalMessages, s.AccessedAt,
                // An abandoned subscription's backlog is a clean-up job, not an outage: cap it at Warn.
                IsAbandoned(s, settings, now) ? Warn : SubscriptionStatus(s, settings),
                IsAbandoned(s, settings, now)))
            .ToList();

        var hasMetrics = metrics.Count > 0;
        var published = hasMetrics ? HourlySeries(metrics, PlatformMessagingMonitor.PublishedMetric, topic.Name, now) : [];
        var delivered = hasMetrics ? HourlySeries(metrics, PlatformMessagingMonitor.DeliveredMetric, topic.Name, now) : [];

        // No reading at all means the queue read failed or is not set up: report Pass so the source state carries it.
        var exists = reading is null || reading.Topic is not null;
        var maxSize = reading?.Topic?.MaxSizeInBytes;
        var fullness = maxSize is > 0 ? (double)(reading!.Topic!.SizeInBytes) / maxSize.Value * 100 : 0;
        var sizeStatus = fullness >= settings.TopicSizeFailPercent ? Fail : fullness >= settings.TopicSizeWarnPercent ? Warn : Pass;
        var status = !exists ? Fail
            : Worst([sizeStatus, reading is not null && reading.Subscriptions.Count == 0 ? Warn : Worst(subscriptions.Select(s => s.Status))]);

        return new LedgerTopicDto(
            topic.Name,
            topic.Purpose,
            exists,
            reading?.Topic?.ScheduledMessages ?? 0,
            reading?.Topic?.SizeInBytes ?? 0,
            reading?.Topic?.AccessedAt,
            hasMetrics ? published[^1].Value : null,
            hasMetrics ? published.Sum(p => p.Value) : null,
            hasMetrics ? delivered[^1].Value : null,
            hasMetrics ? delivered.Sum(p => p.Value) : null,
            published,
            delivered,
            subscriptions,
            status,
            maxSize);
    }

    // ---------- Azure portal links ----------

    /// <summary>Subscription, resource group and name of an ARM resource id, or null when it is not one.</summary>
    public static (string Subscription, string ResourceGroup, string Name)? ParseResourceId(string resourceId)
    {
        var parts = resourceId.Trim('/').Split('/');
        string? Part(string key)
        {
            for (var i = 0; i < parts.Length - 1; i++)
                if (string.Equals(parts[i], key, StringComparison.OrdinalIgnoreCase)) return parts[i + 1];
            return null;
        }
        var sub = Part("subscriptions");
        var rg = Part("resourceGroups");
        var name = parts.Length > 0 ? parts[^1] : null;
        return sub is null || rg is null || string.IsNullOrEmpty(name) ? null : (sub, rg, name);
    }

    /// <summary>The end-to-end transaction view of one exception in the Application Insights blade.</summary>
    public static string? ExceptionDetailsUrl(string portal, string resourceId, string? itemId, DateTimeOffset timestamp)
    {
        if (string.IsNullOrWhiteSpace(itemId) || ParseResourceId(resourceId) is not { } r) return null;
        var model = JsonSerializer.Serialize(new { eventId = itemId, timestamp = timestamp.UtcDateTime.ToString("o"), cosmosEnabled = false });
        var component = JsonSerializer.Serialize(new { Name = r.Name, ResourceGroup = r.ResourceGroup, SubscriptionId = r.Subscription });
        return $"{portal.TrimEnd('/')}/#blade/AppInsightsExtension/DetailsV2Blade/DataModel/{Uri.EscapeDataString(model)}/ComponentId/{Uri.EscapeDataString(component)}";
    }

    /// <summary>A Logs blade link that opens <paramref name="query"/> on the resource for the given window.</summary>
    public static string LogsQueryUrl(string portal, string resourceId, string query, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(query);
            gzip.Write(bytes, 0, bytes.Length);
        }
        var encodedQuery = Uri.EscapeDataString(Convert.ToBase64String(buffer.ToArray()));
        var span = Uri.EscapeDataString($"{fromUtc.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}/{toUtc.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}");
        return $"{portal.TrimEnd('/')}/#blade/Microsoft_Azure_Monitoring_Logs/LogsBlade/resourceId/{Uri.EscapeDataString(AzureMonitorReader.NormaliseResourceId(resourceId))}" +
               $"/source/LogsBlade.AnalyticsShareLinkToQuery/q/{encodedQuery}/timespan/{span}";
    }

    /// <summary>Shortens a message for the dashboard, keeping the first line.</summary>
    public static string? Shorten(string? text, int max = 300)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }
}
