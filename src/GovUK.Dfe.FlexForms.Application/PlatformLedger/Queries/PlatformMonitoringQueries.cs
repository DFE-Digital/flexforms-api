using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using MediatR;

namespace GovUK.Dfe.FlexForms.Application.PlatformLedger.Queries;

// The Ledger's "Platform health" tab and the tenant panel's reporting export block. Read-only,
// cross-tenant and SuperAdmin-only (same gate as the other Ledger queries). Each monitor caches its own
// result per replica, so the dashboard's sections load in parallel without repeating outside calls.

internal static class LedgerMonitoringRules
{
    public static readonly string[] ExceptionRanges = ["1h", "24h", "7d"];
    public const int DefaultConfigChanges = 100;
    public const int MaxConfigChanges = 500;
    public const int MaxConfigChangeDays = 366;

    /// <summary>Tenant export settings change rarely and each read calls Prism once per template.</summary>
    public static readonly TimeSpan ExportMaxAge = TimeSpan.FromMinutes(2);

    public static TimeSpan ExportAge(bool refresh) => refresh ? LedgerAssessment.RefreshMaxAge : ExportMaxAge;
}

public sealed record GetLedgerMessagingQuery(bool Refresh) : IRequest<Result<LedgerMessagingDto>>;

public sealed class GetLedgerMessagingQueryHandler(IPermissionCheckerService permissionChecker, IPlatformMessagingMonitor monitor)
    : IRequestHandler<GetLedgerMessagingQuery, Result<LedgerMessagingDto>>
{
    public async Task<Result<LedgerMessagingDto>> Handle(GetLedgerMessagingQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerMessagingDto>.Forbid(LedgerGate.ForbiddenMessage);

        return Result<LedgerMessagingDto>.Success(await monitor.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken));
    }
}

public sealed record GetLedgerServicesQuery(bool Refresh) : IRequest<Result<LedgerServicesDto>>;

public sealed class GetLedgerServicesQueryHandler(IPermissionCheckerService permissionChecker, IPlatformServicesMonitor monitor)
    : IRequestHandler<GetLedgerServicesQuery, Result<LedgerServicesDto>>
{
    public async Task<Result<LedgerServicesDto>> Handle(GetLedgerServicesQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerServicesDto>.Forbid(LedgerGate.ForbiddenMessage);

        return Result<LedgerServicesDto>.Success(await monitor.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken));
    }
}

/// <param name="Range"><c>1h</c>, <c>24h</c> (default) or <c>7d</c>.</param>
public sealed record GetLedgerExceptionsQuery(string? Range, bool Refresh) : IRequest<Result<LedgerExceptionsDto>>;

public sealed class GetLedgerExceptionsQueryHandler(IPermissionCheckerService permissionChecker, IPlatformExceptionsMonitor monitor)
    : IRequestHandler<GetLedgerExceptionsQuery, Result<LedgerExceptionsDto>>
{
    public async Task<Result<LedgerExceptionsDto>> Handle(GetLedgerExceptionsQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerExceptionsDto>.Forbid(LedgerGate.ForbiddenMessage);

        var range = string.IsNullOrWhiteSpace(request.Range) ? "24h" : request.Range.Trim().ToLowerInvariant();
        if (!LedgerMonitoringRules.ExceptionRanges.Contains(range))
            return Result<LedgerExceptionsDto>.Validation("Range must be 1h, 24h or 7d.");

        return Result<LedgerExceptionsDto>.Success(await monitor.GetAsync(range, LedgerAssessment.MaxAge(request.Refresh), cancellationToken));
    }
}

/// <param name="TenantId">Only this tenant's changes; null for all tenants.</param>
/// <param name="From">First UTC day (inclusive).</param>
/// <param name="To">Last UTC day (inclusive).</param>
/// <param name="Take">At most this many (default 100, at most 500).</param>
public sealed record GetLedgerConfigChangesQuery(Guid? TenantId, DateOnly? From, DateOnly? To, int? Take)
    : IRequest<Result<LedgerConfigChangesDto>>;

public sealed class GetLedgerConfigChangesQueryHandler(
    IPermissionCheckerService permissionChecker,
    ITenantConfigurationProvider tenantProvider,
    IPlatformConfigChangeQuery changes)
    : IRequestHandler<GetLedgerConfigChangesQuery, Result<LedgerConfigChangesDto>>
{
    public async Task<Result<LedgerConfigChangesDto>> Handle(GetLedgerConfigChangesQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerConfigChangesDto>.Forbid(LedgerGate.ForbiddenMessage);

        if (request.Take is < 1 or > LedgerMonitoringRules.MaxConfigChanges)
            return Result<LedgerConfigChangesDto>.Validation($"Take must be between 1 and {LedgerMonitoringRules.MaxConfigChanges}.");

        if (request.From is { } from && request.To is { } to)
        {
            if (to < from)
                return Result<LedgerConfigChangesDto>.Validation("The end date must be on or after the start date.");
            if (to.DayNumber - from.DayNumber + 1 > LedgerMonitoringRules.MaxConfigChangeDays)
                return Result<LedgerConfigChangesDto>.Validation($"The range can be at most {LedgerMonitoringRules.MaxConfigChangeDays} days.");
        }

        if (request.TenantId is { } tenantId && tenantProvider.GetAllTenants().All(t => t.Id != tenantId))
            return Result<LedgerConfigChangesDto>.NotFound("Tenant not found in the platform catalogue.");

        var fromUtc = request.From?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = request.To?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        return Result<LedgerConfigChangesDto>.Success(await changes.ListAsync(
            request.TenantId, fromUtc, toUtc, request.Take ?? LedgerMonitoringRules.DefaultConfigChanges, cancellationToken));
    }
}

public sealed record GetLedgerTenantExportQuery(Guid TenantId, bool Refresh) : IRequest<Result<LedgerTenantExportDto>>;

public sealed class GetLedgerTenantExportQueryHandler(
    IPermissionCheckerService permissionChecker,
    ITenantConfigurationProvider tenantProvider,
    IPlatformLedgerSnapshotSource snapshotSource,
    IPlatformTenantExportMonitor monitor)
    : IRequestHandler<GetLedgerTenantExportQuery, Result<LedgerTenantExportDto>>
{
    public async Task<Result<LedgerTenantExportDto>> Handle(GetLedgerTenantExportQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerTenantExportDto>.Forbid(LedgerGate.ForbiddenMessage);

        if (tenantProvider.GetAllTenants().All(t => t.Id != request.TenantId))
            return Result<LedgerTenantExportDto>.NotFound("Tenant not found in the platform catalogue.");

        var snapshot = await snapshotSource.GetAsync(LedgerAssessment.MaxAge(false), cancellationToken);
        var templates = LedgerTenantData.StatsFor(snapshot, request.TenantId).Templates
            .Select(t => (t.TemplateId, t.Name))
            .ToList();

        return Result<LedgerTenantExportDto>.Success(await monitor.GetAsync(
            request.TenantId, templates, LedgerMonitoringRules.ExportAge(request.Refresh), cancellationToken));
    }
}
