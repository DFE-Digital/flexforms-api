namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Bound from <c>Ledger:Monitoring</c>. Everything is optional: a source with nothing set shows as
/// "not set up" on the Ledger's Platform health tab. Holds resource ids and URLs only, never keys.
/// The API's identity (managed identity in Azure, the developer's sign-in locally) needs read roles on the
/// resources named here; see <c>.ai/features/platform-ledger.md</c>.
/// </summary>
public sealed class LedgerMonitoringOptions
{
    public const string SectionName = "Ledger:Monitoring";

    /// <summary>
    /// Whether the API reads Application Insights and Azure Monitor with its own identity. Off by default: those
    /// sections are then read in the browser with each SuperAdmin's Azure sign-in (Web <c>Ledger:AzureSignIn</c>),
    /// and the API makes no Azure calls and logs nothing for them. Turn on only once the identity has Monitoring Reader.
    /// </summary>
    public bool UseApiIdentity { get; set; }

    /// <summary>User-assigned managed identity for Azure Monitor and Service Bus; unset uses the default credential chain.</summary>
    public string? ManagedIdentityClientId { get; set; }

    /// <summary>Azure portal used in links, for example <c>https://portal.azure.com</c>.</summary>
    public string PortalBaseUrl { get; set; } = "https://portal.azure.com";

    public LedgerServiceBusOptions ServiceBus { get; set; } = new();

    /// <summary>Application Insights resources to read exceptions and service activity from (API, Web, Prism, scanner…).</summary>
    public List<LedgerApplicationInsightsResource> ApplicationInsights { get; set; } = [];

    /// <summary>
    /// Services to health-check. An entry whose <see cref="LedgerServiceOptions.Key"/> matches a built-in
    /// (<c>api</c>, <c>web</c>, <c>prism</c>, <c>redis</c>, <c>service-bus</c>, <c>file-scanner</c>, <c>clamav</c>) changes that one.
    /// </summary>
    public List<LedgerServiceOptions> Services { get; set; } = [];

    /// <summary>How long a result is reused before it is read again. <c>refresh=true</c> accepts 10 seconds.</summary>
    public int CacheSeconds { get; set; } = 60;

    /// <summary>Time allowed for each outside call (health check, Azure Monitor, Service Bus).</summary>
    public int TimeoutSeconds { get; set; } = 10;

    public LedgerExpiryOptions Expiries { get; set; } = new();
}

public sealed class LedgerExpiryOptions
{
    /// <summary>Hostnames to check TLS certificates for, besides every tenant's frontend origins.</summary>
    public List<string> Hostnames { get; set; } = [];

    /// <summary>
    /// Read client secret and certificate expiry of the tenants' Entra app registrations from Microsoft Graph.
    /// Off by default: turn it on once an Entra admin has granted the API's identity the Graph application
    /// permission Application.Read.All.
    /// </summary>
    public bool AppRegistrations { get; set; }

    public int WarnDays { get; set; } = 30;

    public int FailDays { get; set; } = 7;
}

public sealed class LedgerServiceBusOptions
{
    /// <summary>
    /// Namespace host, for example <c>flexforms-dev.servicebus.windows.net</c>. When set, queue depths are read with the
    /// API's identity (needs <c>Azure Service Bus Data Owner</c>, which management reads require). When unset, the host
    /// <c>ConnectionStrings:ServiceBus</c> is used, and its policy needs the Manage right.
    /// </summary>
    public string? FullyQualifiedNamespace { get; set; }

    /// <summary>ARM resource id of the namespace, for hourly throughput from Azure Monitor (needs <c>Monitoring Reader</c>).</summary>
    public string? ResourceId { get; set; }

    /// <summary>Topics to show. Empty shows the FlexForms topics from CoreLibs <c>TopicNames</c>.</summary>
    public List<LedgerTopicOptions> Topics { get; set; } = [];

    /// <summary>Active messages on a subscription above this are a warning.</summary>
    public long ActiveWarnThreshold { get; set; } = 100;

    /// <summary>Active messages on a subscription above this are critical.</summary>
    public long ActiveFailThreshold { get; set; } = 1000;

    /// <summary>A subscription nothing has read for this many days is reported as abandoned (0 turns it off).</summary>
    public int AbandonedAfterDays { get; set; } = 30;

    /// <summary>Topic fullness (size against its limit) that warns. A full topic refuses new messages.</summary>
    public double TopicSizeWarnPercent { get; set; } = 70;

    public double TopicSizeFailPercent { get; set; } = 90;

    /// <summary>Most dead-lettered messages one peek returns.</summary>
    public int DeadLetterPeekLimit { get; set; } = 25;
}

public sealed class LedgerTopicOptions
{
    public string Name { get; set; } = string.Empty;
    public string? Purpose { get; set; }
}

public sealed class LedgerApplicationInsightsResource
{
    /// <summary>Shown on the Ledger, for example <c>flexforms-dev</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// ARM resource id of the Application Insights component:
    /// <c>/subscriptions/{sub}/resourceGroups/{rg}/providers/microsoft.insights/components/{name}</c>.
    /// The API's identity needs <c>Monitoring Reader</c> (or Reader) on it.
    /// </summary>
    public string ResourceId { get; set; } = string.Empty;
}

public sealed class LedgerServiceOptions
{
    public string Key { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }

    /// <summary>Health URL to GET. A 2xx answer is healthy; a JSON body's <c>version</c> is shown.</summary>
    public string? Url { get; set; }

    /// <summary>The service's <c>cloud_RoleName</c> in Application Insights, for its last-hour activity.</summary>
    public string? RoleName { get; set; }

    /// <summary>False hides a built-in service.</summary>
    public bool Enabled { get; set; } = true;
}
