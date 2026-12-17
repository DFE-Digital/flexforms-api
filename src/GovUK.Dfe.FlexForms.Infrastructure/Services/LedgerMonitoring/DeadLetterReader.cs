using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Messaging.ServiceBus;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Peeks a subscription's dead-letter queue for the Ledger. Read-only: a peek never locks, completes or moves a
/// message. Bodies and properties are shortened and scrubbed of e-mail addresses, tokens and signed URLs before
/// they leave the API, because dead-lettered messages carry user and tenant data.
/// </summary>
public sealed partial class DeadLetterReader(
    IServiceBusQueueReader serviceBus,
    ITenantConfigurationProvider tenants,
    IOptions<LedgerMonitoringOptions> options,
    ILogger<DeadLetterReader> logger) : IPlatformDeadLetterReader
{
    public const int BodyPreviewChars = 1500;
    public const int PropertyValueChars = 300;
    private const int MaxBodyBytes = 256 * 1024;

    public async Task<LedgerDeadLettersDto> PeekAsync(
        string topic, string subscription, long deadLetterMessages, int take, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (serviceBus.Namespace is null)
        {
            return new LedgerDeadLettersDto(now, topic, subscription,
                new LedgerSourceStateDto("Service Bus", "NotConfigured", "Service Bus is not set up for the Ledger."), deadLetterMessages, []);
        }

        var limit = Math.Clamp(take, 1, Math.Max(1, options.Value.ServiceBus.DeadLetterPeekLimit));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60) * 2));
        try
        {
            var messages = await serviceBus.PeekDeadLettersAsync(topic, subscription, limit, timeout.Token);
            var names = tenants.GetAllTenants().ToDictionary(t => t.Id, t => t.Name);
            return new LedgerDeadLettersDto(now, topic, subscription, new LedgerSourceStateDto("Service Bus", "Ok", null),
                deadLetterMessages, messages.Select(m => Map(m, names)).ToList());
        }
        catch (UnauthorizedAccessException ex)
        {
            LogPeekFailed(ex, topic, subscription);
            return new LedgerDeadLettersDto(now, topic, subscription, new LedgerSourceStateDto("Service Bus", "Forbidden",
                "Service Bus refused the peek. It needs the Listen right (connection string) or Azure Service Bus Data Receiver (identity)."),
                deadLetterMessages, []);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            return new LedgerDeadLettersDto(now, topic, subscription,
                new LedgerSourceStateDto("Service Bus", "Unavailable", "That subscription is not in the namespace."), deadLetterMessages, []);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogPeekFailed(ex, topic, subscription);
            return new LedgerDeadLettersDto(now, topic, subscription, new LedgerSourceStateDto("Service Bus", "Unavailable",
                ex is OperationCanceledException ? "Service Bus did not answer in time." : "The dead-letter queue could not be read."),
                deadLetterMessages, []);
        }
    }

    internal static LedgerDeadLetterDto Map(ServiceBusReceivedMessage m, IReadOnlyDictionary<Guid, string> tenantNames)
    {
        var properties = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in m.ApplicationProperties)
        {
            // These two are shown on their own; the rest go in the table.
            if (key is "DeadLetterReason" or "DeadLetterErrorDescription") continue;
            properties[key] = SecretName(key) ? "[redacted]" : Scrub(Shorten(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), PropertyValueChars)) ?? "";
        }

        var bytes = m.Body.ToMemory();
        var text = bytes.Length <= MaxBodyBytes ? TryText(bytes.Span) : null;
        var envelope = text is null ? default : TryEnvelope(text);

        var tenantText = Property(m, "TenantId") ?? Property(m, "X-Tenant-ID") ?? envelope.TenantId;
        Guid? tenantId = Guid.TryParse(tenantText, out var t) ? t : null;

        return new LedgerDeadLetterDto(
            m.SequenceNumber,
            m.MessageId,
            m.EnqueuedTime,
            m.DeliveryCount,
            Scrub(Shorten(m.DeadLetterReason, PropertyValueChars)),
            Scrub(Shorten(m.DeadLetterErrorDescription, 1000)),
            m.DeadLetterSource,
            envelope.MessageType ?? (string.IsNullOrWhiteSpace(m.Subject) ? null : Shorten(m.Subject, 200)),
            tenantId,
            tenantId is { } id && tenantNames.TryGetValue(id, out var name) ? name : null,
            properties,
            text is null ? (bytes.Length == 0 ? null : $"[{bytes.Length:N0} bytes, not shown]") : Scrub(Shorten(text, BodyPreviewChars)),
            bytes.Length);
    }

    private static string? Property(ServiceBusReceivedMessage m, string key) =>
        m.ApplicationProperties.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value?.ToString();

    private static string? TryText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            // Binary that happens to decode: not worth showing.
            return text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>The message type and tenant from a MassTransit envelope, when the body is one.</summary>
    private static (string? MessageType, string? TenantId) TryEnvelope(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return default;
            string? type = null;
            if (doc.RootElement.TryGetProperty("messageType", out var mt) && mt.ValueKind == JsonValueKind.Array && mt.GetArrayLength() > 0)
            {
                var urn = mt[0].GetString();
                type = urn is null ? null : urn[(urn.LastIndexOfAny([':', '.']) + 1)..];
            }
            string? tenant = null;
            if (doc.RootElement.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
            {
                foreach (var h in headers.EnumerateObject())
                    if (string.Equals(h.Name, "TenantId", StringComparison.OrdinalIgnoreCase) && h.Value.ValueKind == JsonValueKind.String)
                        tenant = h.Value.GetString();
            }
            return (type, tenant);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string? Shorten(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max] + "…";

    private static bool SecretName(string key) => SecretNameRegex().IsMatch(key);

    /// <summary>Replaces e-mail addresses, bearer/JWT tokens and signed-URL signatures.</summary>
    internal static string? Scrub(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        value = EmailRegex().Replace(value, "[email]");
        value = JwtRegex().Replace(value, "[token]");
        value = BearerRegex().Replace(value, "Bearer [token]");
        value = SignatureRegex().Replace(value, "$1=[redacted]");
        return value;
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]*")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._\-~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(sig|signature|code|key|token|password|secret|sas)=[^&\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex SignatureRegex();

    [GeneratedRegex(@"secret|password|token|signature|sas|apikey|api-key|connectionstring|authorization", RegexOptions.IgnoreCase)]
    private static partial Regex SecretNameRegex();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: dead letters of {Topic}/{Subscription} could not be read")]
    private partial void LogPeekFailed(Exception ex, string topic, string subscription);
}
