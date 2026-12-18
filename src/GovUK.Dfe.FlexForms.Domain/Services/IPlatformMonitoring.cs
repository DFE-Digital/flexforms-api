using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;

namespace GovUK.Dfe.FlexForms.Domain.Services;

// Ports for the Ledger's "Platform health" tab (SuperAdmin only). Every implementation is read-only,
// caches its result per replica, shares one read between concurrent callers, and reports a source that
// is not set up or not reachable in its LedgerSourceStateDto instead of throwing.

/// <summary>Service Bus topics, subscription queue depths and (with Azure Monitor) hourly throughput.</summary>
public interface IPlatformMessagingMonitor
{
    Task<LedgerMessagingDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);
}

/// <summary>Health checks and Application Insights activity for every service the platform links to.</summary>
public interface IPlatformServicesMonitor
{
    Task<LedgerServicesDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);

    /// <summary>The Azure resources the Ledger reads (ids only), so the page can read them as the signed-in SuperAdmin.</summary>
    LedgerMonitoringTargetsDto GetTargets();
}

/// <summary>Exceptions across every configured Application Insights resource.</summary>
public interface IPlatformExceptionsMonitor
{
    /// <param name="range"><c>1h</c>, <c>24h</c> or <c>7d</c> (already validated).</param>
    Task<LedgerExceptionsDto> GetAsync(string range, TimeSpan maxAge, CancellationToken cancellationToken = default);
}

/// <summary>Tenant setting changes from the TenantConfig settings audit, across every tenant.</summary>
public interface IPlatformConfigChangeQuery
{
    /// <param name="tenantId">Only this tenant's changes; null for every tenant.</param>
    /// <param name="fromUtc">Only changes at or after this time.</param>
    /// <param name="toUtc">Only changes before this time.</param>
    /// <param name="take">At most this many, newest first.</param>
    Task<LedgerConfigChangesDto> ListAsync(
        Guid? tenantId,
        DateTime? fromUtc,
        DateTime? toUtc,
        int take,
        CancellationToken cancellationToken = default);
}

/// <summary>A tenant's reporting (Prism) export settings, read from reporting for the Ledger's tenant panel.</summary>
public interface IPlatformTenantExportMonitor
{
    /// <param name="templates">The tenant's templates (id and name), from the Ledger snapshot.</param>
    Task<LedgerTenantExportDto> GetAsync(
        Guid tenantId,
        IReadOnlyList<(Guid TemplateId, string Name)> templates,
        TimeSpan maxAge,
        CancellationToken cancellationToken = default);
}

/// <summary>Read-only peek at a Service Bus subscription's dead-letter queue (never completes or moves a message).</summary>
public interface IPlatformDeadLetterReader
{
    /// <param name="deadLetterMessages">How many the queue holds, from the messaging monitor, shown beside the peeked page.</param>
    /// <param name="take">At most this many, oldest first.</param>
    Task<LedgerDeadLettersDto> PeekAsync(
        string topic,
        string subscription,
        long deadLetterMessages,
        int take,
        CancellationToken cancellationToken = default);
}

/// <summary>Reporting (Prism) freshness per tenant and its running or recent backfills.</summary>
public interface IPlatformPrismMonitor
{
    Task<LedgerPrismDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);
}

/// <summary>Virus scanning: results in the last 24 hours, the request backlog and ClamAV's definitions.</summary>
public interface IPlatformScanningMonitor
{
    Task<LedgerScanningDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);
}

/// <summary>TLS certificates, Entra client secrets and the Data Protection key ring, by expiry.</summary>
public interface IPlatformExpiriesMonitor
{
    Task<LedgerExpiriesDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);
}

/// <summary>Per-tenant request errors and sign-in health from the API's request telemetry.</summary>
public interface IPlatformTenantTelemetryMonitor
{
    /// <param name="range"><c>1h</c>, <c>24h</c> or <c>7d</c> (already validated).</param>
    Task<LedgerTenantErrorsDto> GetErrorsAsync(string range, TimeSpan maxAge, CancellationToken cancellationToken = default);

    /// <summary>Token exchanges in the last 24 hours and Test Auth locks.</summary>
    Task<LedgerSignInsDto> GetSignInsAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);
}
