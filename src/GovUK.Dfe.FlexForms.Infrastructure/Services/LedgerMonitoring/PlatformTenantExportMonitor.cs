using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Infrastructure.Configurations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// The Ledger's view of a tenant's reporting export settings: the tenant default and, per template, the resolved
/// default and how many fields are allowed, denied or undecided. Reads Prism through the same
/// <see cref="IReportingExportPolicyService"/> the tenant admin page uses (GETs only), at most 4 calls at a time,
/// cached per tenant.
/// </summary>
public sealed partial class PlatformTenantExportMonitor(
    IServiceScopeFactory scopes,
    IOptions<PrismControlApiOptions> prism,
    ILogger<PlatformTenantExportMonitor> logger) : IPlatformTenantExportMonitor
{
    internal const int MaxParallel = 4;
    internal const int MaxTemplates = 50;

    private readonly LedgerResultCache<LedgerTenantExportDto> _cache = new(d => d.GeneratedAtUtc, 32);

    public Task<LedgerTenantExportDto> GetAsync(
        Guid tenantId,
        IReadOnlyList<(Guid TemplateId, string Name)> templates,
        TimeSpan maxAge,
        CancellationToken cancellationToken = default) =>
        _cache.GetAsync(tenantId.ToString("N"), maxAge, ct => ReadAsync(tenantId, templates, ct), cancellationToken);

    internal async Task<LedgerTenantExportDto> ReadAsync(Guid tenantId, IReadOnlyList<(Guid TemplateId, string Name)> templates, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(prism.Value.BaseUrl))
        {
            return new LedgerTenantExportDto(tenantId, now,
                new LedgerSourceStateDto("Reporting", "NotConfigured", "Prism:ControlApi:BaseUrl is not set on the API."),
                null, null, null, null, []);
        }

        using var scope = scopes.CreateScope();
        var reporting = scope.ServiceProvider.GetRequiredService<IReportingExportPolicyService>();

        ReportingExportDefaultDto? tenantDefault;
        try
        {
            tenantDefault = await reporting.GetDefaultAsync(tenantId, null, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            LogFailed(ex, tenantId);
            return new LedgerTenantExportDto(tenantId, now, new LedgerSourceStateDto("Reporting", "Unavailable", ex.Message),
                null, null, null, null, []);
        }

        using var throttle = new SemaphoreSlim(MaxParallel);
        var rows = await Task.WhenAll(templates.Take(MaxTemplates).Select(async t =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                var policy = await reporting.GetPolicyAsync(tenantId, t.TemplateId, cancellationToken);
                return Summarise(t.TemplateId, t.Name, policy, null);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                LogFailed(ex, tenantId);
                return Summarise(t.TemplateId, t.Name, null, ex.Message);
            }
            finally
            {
                throttle.Release();
            }
        }));

        return new LedgerTenantExportDto(
            tenantId,
            now,
            new LedgerSourceStateDto("Reporting", "Ok", templates.Count > MaxTemplates ? $"Showing the first {MaxTemplates} templates." : null),
            tenantDefault?.EffectiveMode.ToString(),
            tenantDefault?.Mode.ToString(),
            tenantDefault?.DecidedBy,
            tenantDefault?.DecidedAt,
            rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    internal static LedgerExportTemplateDto Summarise(Guid templateId, string name, ReportingExportPolicyDto? policy, string? error)
    {
        if (policy is null)
            return new LedgerExportTemplateDto(templateId, name, false, null, null, null, 0, 0, 0, 0, null, null, error);

        int Count(ReportingExportStatus s) => policy.Fields.Count(f => f.Status == s);
        var last = policy.Fields.Where(f => f.DecidedAt is not null).MaxBy(f => f.DecidedAt);
        return new LedgerExportTemplateDto(
            templateId,
            name,
            true,
            policy.PolicyVersion,
            policy.DefaultMode.ToString(),
            policy.DefaultSource.ToString(),
            Count(ReportingExportStatus.Allowed),
            Count(ReportingExportStatus.AllowedByDefault),
            Count(ReportingExportStatus.Denied),
            Count(ReportingExportStatus.Unclassified),
            last?.DecidedBy,
            last?.DecidedAt,
            null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: reporting export settings could not be read for tenant {TenantId}")]
    private partial void LogFailed(Exception ex, Guid tenantId);
}
