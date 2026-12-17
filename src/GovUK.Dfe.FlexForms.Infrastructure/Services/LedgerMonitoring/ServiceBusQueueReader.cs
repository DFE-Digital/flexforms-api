using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

public sealed record TopicRuntime(long ScheduledMessages, long SizeInBytes, DateTimeOffset? AccessedAt, long? MaxSizeInBytes = null);

public sealed record SubscriptionRuntime(
    string Name,
    long ActiveMessages,
    long DeadLetterMessages,
    long TransferDeadLetterMessages,
    long TotalMessages,
    DateTimeOffset? AccessedAt);

/// <summary>Service Bus management reads for the Ledger. Never sends, receives or changes anything.</summary>
public interface IServiceBusQueueReader
{
    /// <summary>The namespace host, or null when nothing is set up to read it with.</summary>
    string? Namespace { get; }

    /// <summary>Null when the topic does not exist.</summary>
    Task<TopicRuntime?> GetTopicAsync(string topic, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionRuntime>> GetSubscriptionsAsync(string topic, CancellationToken cancellationToken);

    /// <summary>A cheap call that proves the namespace answers; returns its name.</summary>
    Task<string> PingAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Peeks the oldest messages on a subscription's dead-letter queue without removing them.
    /// Needs the Listen right (connection string) or Azure Service Bus Data Receiver (identity).
    /// </summary>
    Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekDeadLettersAsync(string topic, string subscription, int take, CancellationToken cancellationToken);
}

/// <summary>
/// Uses <c>Ledger:Monitoring:ServiceBus:FullyQualifiedNamespace</c> with the Ledger's Azure credential when set,
/// otherwise the host <c>ConnectionStrings:ServiceBus</c> (or <c>MassTransit:AzureServiceBus:ConnectionString</c>).
/// </summary>
public sealed class ServiceBusQueueReader : IServiceBusQueueReader
{
    private readonly Lazy<ServiceBusAdministrationClient?> _client;
    private readonly Lazy<ServiceBusClient?> _messages;

    public ServiceBusQueueReader(IOptions<LedgerMonitoringOptions> options, IConfiguration configuration, ILedgerAzureCredential credential)
    {
        var fqns = options.Value.ServiceBus.FullyQualifiedNamespace?.Trim();
        var connectionString = configuration.GetConnectionString("ServiceBus");
        if (string.IsNullOrWhiteSpace(connectionString))
            connectionString = configuration["MassTransit:AzureServiceBus:ConnectionString"];

        if (!string.IsNullOrWhiteSpace(fqns))
        {
            Namespace = fqns;
            _client = new(() => new ServiceBusAdministrationClient(fqns, credential.Credential));
            _messages = new(() => new ServiceBusClient(fqns, credential.Credential));
        }
        else if (!string.IsNullOrWhiteSpace(connectionString))
        {
            Namespace = TryReadNamespace(connectionString);
            _client = new(() => new ServiceBusAdministrationClient(connectionString));
            _messages = new(() => new ServiceBusClient(connectionString));
        }
        else
        {
            _client = new(() => null);
            _messages = new(() => null);
        }
    }

    public string? Namespace { get; }

    private ServiceBusAdministrationClient Client =>
        _client.Value ?? throw new InvalidOperationException("Service Bus is not set up.");

    public async Task<TopicRuntime?> GetTopicAsync(string topic, CancellationToken cancellationToken)
    {
        try
        {
            var runtime = Client.GetTopicRuntimePropertiesAsync(topic, cancellationToken);
            var settings = Client.GetTopicAsync(topic, cancellationToken);
            var props = (await runtime).Value;
            var maxMegabytes = (await settings).Value.MaxSizeInMegabytes;
            return new TopicRuntime(props.ScheduledMessageCount, props.SizeInBytes, Real(props.AccessedAt),
                maxMegabytes > 0 ? maxMegabytes * 1024L * 1024L : null);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<SubscriptionRuntime>> GetSubscriptionsAsync(string topic, CancellationToken cancellationToken)
    {
        var list = new List<SubscriptionRuntime>();
        await foreach (var s in Client.GetSubscriptionsRuntimePropertiesAsync(topic, cancellationToken))
        {
            list.Add(new SubscriptionRuntime(
                s.SubscriptionName,
                s.ActiveMessageCount,
                s.DeadLetterMessageCount,
                s.TransferDeadLetterMessageCount,
                s.TotalMessageCount,
                Real(s.AccessedAt)));
        }
        return list;
    }

    public async Task<string> PingAsync(CancellationToken cancellationToken) =>
        (await Client.GetNamespacePropertiesAsync(cancellationToken)).Value.Name;

    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekDeadLettersAsync(
        string topic, string subscription, int take, CancellationToken cancellationToken)
    {
        var client = _messages.Value ?? throw new InvalidOperationException("Service Bus is not set up.");
        await using var receiver = client.CreateReceiver(topic, subscription, new ServiceBusReceiverOptions
        {
            SubQueue = SubQueue.DeadLetter,
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
        });
        // Peek never locks or removes a message: the queue is left exactly as it was.
        return await receiver.PeekMessagesAsync(take, fromSequenceNumber: null, cancellationToken);
    }

    // Service Bus reports "never" as DateTimeOffset.MinValue (or the year 1).
    private static DateTimeOffset? Real(DateTimeOffset value) => value.Year < 2000 ? null : value;

    private static string? TryReadNamespace(string connectionString)
    {
        try
        {
            return ServiceBusConnectionStringProperties.Parse(connectionString).FullyQualifiedNamespace;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
