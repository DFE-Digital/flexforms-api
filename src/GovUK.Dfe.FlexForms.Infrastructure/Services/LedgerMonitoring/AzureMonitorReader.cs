using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>Why a monitoring source could not be read. The message is fit to show a SuperAdmin.</summary>
public sealed class LedgerSourceException(string state, string message, Exception? inner = null) : Exception(message, inner)
{
    public const string Forbidden = "Forbidden";
    public const string Unavailable = "Unavailable";
    public const string NotConfigured = "NotConfigured";

    /// <summary>The read was not attempted on purpose (the API's identity is off), so there is nothing to log.</summary>
    public bool IsOff => State == NotConfigured;

    /// <summary><see cref="Forbidden"/> or <see cref="Unavailable"/>.</summary>
    public string State { get; } = state;
}

/// <summary>The Azure credential every Ledger monitor uses (managed identity in Azure, the developer's sign-in locally).</summary>
public interface ILedgerAzureCredential
{
    TokenCredential Credential { get; }
}

public sealed class LedgerAzureCredential(IOptions<LedgerMonitoringOptions> options) : ILedgerAzureCredential
{
    private readonly Lazy<TokenCredential> _credential = new(() => new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        ManagedIdentityClientId = string.IsNullOrWhiteSpace(options.Value.ManagedIdentityClientId) ? null : options.Value.ManagedIdentityClientId,
    }));

    public TokenCredential Credential => _credential.Value;
}

/// <summary>One result table of a Log Analytics query.</summary>
public sealed class LogTable(IReadOnlyList<string> columns, IReadOnlyList<JsonElement[]> rows)
{
    public IReadOnlyList<string> Columns { get; } = columns;
    public IReadOnlyList<JsonElement[]> Rows { get; } = rows;

    private int Index(string column)
    {
        for (var i = 0; i < Columns.Count; i++)
            if (string.Equals(Columns[i], column, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public string? String(JsonElement[] row, string column)
    {
        var i = Index(column);
        if (i < 0 || i >= row.Length) return null;
        var v = row[i];
        return v.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrEmpty(v.GetString()) ? null : v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.GetRawText(),
        };
    }

    public long Long(JsonElement[] row, string column)
    {
        var i = Index(column);
        if (i < 0 || i >= row.Length) return 0;
        var v = row[i];
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt64(out var n) ? n : (long)v.GetDouble(),
            JsonValueKind.String => long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0,
            _ => 0,
        };
    }

    /// <summary>A number column, or null when empty (for example a percentile over no rows).</summary>
    public double? Double(JsonElement[] row, string column)
    {
        var i = Index(column);
        if (i < 0 || i >= row.Length) return null;
        var v = row[i];
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String => double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null,
            _ => null,
        };
    }

    public DateTimeOffset? Time(JsonElement[] row, string column) =>
        DateTimeOffset.TryParse(String(row, column), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t
            : null;

    /// <summary>A dynamic array column (for example from <c>make_set</c>) as strings.</summary>
    public IReadOnlyList<string> Strings(JsonElement[] row, string column)
    {
        var raw = String(row, column);
        if (raw is null) return [];
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>One metric time series, split by dimensions (for example <c>entityname</c>).</summary>
public sealed record MetricSeries(
    string Metric,
    IReadOnlyDictionary<string, string> Dimensions,
    IReadOnlyList<MetricValue> Points);

public sealed record MetricValue(DateTimeOffset TimestampUtc, double Total);

/// <summary>Reads Log Analytics queries and Azure Monitor metrics over REST with the Ledger's Azure credential.</summary>
public interface IAzureMonitorReader
{
    /// <summary>A resource-centric query (an Application Insights component's id gives the classic schema: <c>exceptions</c>, <c>requests</c>).</summary>
    Task<LogTable> QueryLogsAsync(string resourceId, string query, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken);

    /// <summary>Total aggregation of <paramref name="metrics"/> per <paramref name="interval"/>, optionally split by a dimension filter.</summary>
    Task<IReadOnlyList<MetricSeries>> GetMetricsAsync(
        string resourceId,
        IReadOnlyList<string> metrics,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        TimeSpan interval,
        string? filter,
        CancellationToken cancellationToken);
}

public sealed class AzureMonitorReader(
    HttpClient http,
    ILedgerAzureCredential credential,
    IOptions<LedgerMonitoringOptions> options) : IAzureMonitorReader
{
    internal const string LogsEndpoint = "https://api.loganalytics.io";
    internal const string LogsScope = "https://api.loganalytics.io/.default";
    internal const string ArmEndpoint = "https://management.azure.com";
    internal const string ArmScope = "https://management.azure.com/.default";
    internal const string MetricsApiVersion = "2023-10-01";

    internal const string ApiIdentityOff =
        "Not read by the API. Sign in to Azure at the top of the page to read it with your own account.";

    public async Task<LogTable> QueryLogsAsync(string resourceId, string query, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{LogsEndpoint}/v1{NormaliseResourceId(resourceId)}/query")
        {
            Content = JsonContent.Create(new { query, timespan = $"{Iso(fromUtc)}/{Iso(toUtc)}" }),
        };

        using var doc = await SendAsync(request, LogsScope, "Application Insights", cancellationToken);
        if (!doc.RootElement.TryGetProperty("tables", out var tables) || tables.GetArrayLength() == 0)
            return new LogTable([], []);

        var table = tables[0];
        var columns = table.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString() ?? string.Empty).ToList();
        var rows = table.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select(v => v.Clone()).ToArray()).ToList();
        return new LogTable(columns, rows);
    }

    public async Task<IReadOnlyList<MetricSeries>> GetMetricsAsync(
        string resourceId,
        IReadOnlyList<string> metrics,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        TimeSpan interval,
        string? filter,
        CancellationToken cancellationToken)
    {
        var query = new List<string>
        {
            $"api-version={MetricsApiVersion}",
            $"metricnames={Uri.EscapeDataString(string.Join(',', metrics))}",
            "aggregation=Total",
            $"interval={System.Xml.XmlConvert.ToString(interval)}",
            $"timespan={Uri.EscapeDataString($"{Iso(fromUtc)}/{Iso(toUtc)}")}",
            "top=200",
        };
        if (!string.IsNullOrWhiteSpace(filter))
            query.Add($"$filter={Uri.EscapeDataString(filter)}");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{ArmEndpoint}{NormaliseResourceId(resourceId)}/providers/Microsoft.Insights/metrics?{string.Join('&', query)}");

        using var doc = await SendAsync(request, ArmScope, "Azure Monitor", cancellationToken);
        var result = new List<MetricSeries>();
        if (!doc.RootElement.TryGetProperty("value", out var values)) return result;

        foreach (var metric in values.EnumerateArray())
        {
            var name = metric.GetProperty("name").GetProperty("value").GetString() ?? string.Empty;
            if (!metric.TryGetProperty("timeseries", out var series)) continue;
            foreach (var ts in series.EnumerateArray())
            {
                var dims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (ts.TryGetProperty("metadatavalues", out var meta))
                {
                    foreach (var m in meta.EnumerateArray())
                        dims[m.GetProperty("name").GetProperty("value").GetString() ?? string.Empty] = m.GetProperty("value").GetString() ?? string.Empty;
                }

                var points = new List<MetricValue>();
                if (ts.TryGetProperty("data", out var data))
                {
                    foreach (var p in data.EnumerateArray())
                    {
                        if (!DateTimeOffset.TryParse(p.GetProperty("timeStamp").GetString(), CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) continue;
                        var total = p.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : 0;
                        points.Add(new MetricValue(at, total));
                    }
                }
                result.Add(new MetricSeries(name, dims, points));
            }
        }
        return result;
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, string scope, string what, CancellationToken cancellationToken)
    {
        if (!options.Value.UseApiIdentity)
            throw new LedgerSourceException(LedgerSourceException.NotConfigured, ApiIdentityOff);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60)));
        try
        {
            var token = await credential.Credential.GetTokenAsync(new TokenRequestContext([scope]), timeout.Token);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

            using var response = await http.SendAsync(request, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new LedgerSourceException(LedgerSourceException.Forbidden,
                    $"{what} refused the API's identity (HTTP {(int)response.StatusCode}). Give it Monitoring Reader on the resource.");
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new LedgerSourceException(LedgerSourceException.Unavailable,
                    $"{what} did not find the resource. Check the resource id in Ledger:Monitoring.");
            if (!response.IsSuccessStatusCode)
                throw new LedgerSourceException(LedgerSourceException.Unavailable, $"{what} answered HTTP {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        }
        catch (LedgerSourceException)
        {
            throw;
        }
        catch (AuthenticationFailedException ex)
        {
            throw new LedgerSourceException(LedgerSourceException.Unavailable, "The API could not get an Azure token for monitoring.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LedgerSourceException(LedgerSourceException.Unavailable, $"{what} did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new LedgerSourceException(LedgerSourceException.Unavailable, $"{what} could not be read.", ex);
        }
    }

    internal static string NormaliseResourceId(string resourceId)
    {
        var id = resourceId.Trim().TrimEnd('/');
        return id.StartsWith('/') ? id : "/" + id;
    }

    internal static string Iso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
