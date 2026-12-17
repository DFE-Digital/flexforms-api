using System.Reflection;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.TenantAdmin;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using MediatR;
using Microsoft.Extensions.Hosting;

namespace GovUK.Dfe.FlexForms.Application.PlatformLedger.Queries;

// SuperAdmin Ledger dashboard. All four queries are read-only, cross-tenant and SuperAdmin-only
// (interactive platform admin, same gate as GET v1/admin/tenants/platform). They share one cached
// snapshot from IPlatformLedgerSnapshotSource, so the dashboard's sections can load in parallel
// without each one reading every database.

internal static class LedgerGate
{
    public const string ForbiddenMessage = "Only interactive SuperAdmin users can view the Ledger.";
}

/// <param name="Range"><c>24h</c>, <c>7d</c> (default) or <c>30d</c>. Ignored when a custom range is given.</param>
/// <param name="Refresh">True to accept only data read in the last few seconds.</param>
/// <param name="From">First UTC day of a custom range (inclusive). Needs <paramref name="To"/>.</param>
/// <param name="To">Last UTC day of a custom range (inclusive), at most 366 days after <paramref name="From"/>.</param>
public sealed record GetLedgerOverviewQuery(string? Range, bool Refresh, DateOnly? From = null, DateOnly? To = null)
    : IRequest<Result<LedgerOverviewDto>>;

public sealed class GetLedgerOverviewQueryHandler(
    IPermissionCheckerService permissionChecker,
    ITenantConfigurationProvider tenantProvider,
    IPlatformLedgerSnapshotSource snapshotSource)
    : IRequestHandler<GetLedgerOverviewQuery, Result<LedgerOverviewDto>>
{
    public async Task<Result<LedgerOverviewDto>> Handle(GetLedgerOverviewQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerOverviewDto>.Forbid(LedgerGate.ForbiddenMessage);

        if (request.From is not null || request.To is not null)
            return await CustomAsync(request, cancellationToken);

        var range = string.IsNullOrWhiteSpace(request.Range) ? "7d" : request.Range.Trim().ToLowerInvariant();
        if (!LedgerAssessment.Ranges.Contains(range))
            return Result<LedgerOverviewDto>.Validation("Range must be 24h, 7d or 30d.");

        var snapshot = await snapshotSource.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken);
        return Result<LedgerOverviewDto>.Success(
            LedgerAssessment.Overview(range, snapshot, tenantProvider.GetAllTenants(), snapshot.GeneratedAtUtc.UtcDateTime));
    }

    private async Task<Result<LedgerOverviewDto>> CustomAsync(GetLedgerOverviewQuery request, CancellationToken cancellationToken)
    {
        var error = LedgerAssessment.ValidateCustomRange(request.From, request.To, DateOnly.FromDateTime(DateTime.UtcNow));
        if (error is not null)
            return Result<LedgerOverviewDto>.Validation(error);

        var (from, to) = (request.From!.Value, request.To!.Value);
        var (readFrom, readTo) = LedgerAssessment.CustomReadWindow(from, to);

        // Totals come from the shared snapshot; the range's daily counts from their own cached read.
        var snapshotTask = snapshotSource.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken);
        var activityTask = snapshotSource.GetActivityAsync(readFrom, readTo, LedgerAssessment.CustomMaxAge(request.Refresh), cancellationToken);
        await Task.WhenAll(snapshotTask, activityTask);

        return Result<LedgerOverviewDto>.Success(LedgerAssessment.CustomOverview(
            from, to, await activityTask, await snapshotTask, tenantProvider.GetAllTenants()));
    }
}

public sealed record GetLedgerTenantsQuery(bool Refresh) : IRequest<Result<LedgerTenantsDto>>;

public sealed class GetLedgerTenantsQueryHandler(
    IPermissionCheckerService permissionChecker,
    ITenantConfigurationProvider tenantProvider,
    ITenantHostnameResolver hostnameResolver,
    IPlatformLedgerSnapshotSource snapshotSource)
    : IRequestHandler<GetLedgerTenantsQuery, Result<LedgerTenantsDto>>
{
    public async Task<Result<LedgerTenantsDto>> Handle(GetLedgerTenantsQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerTenantsDto>.Forbid(LedgerGate.ForbiddenMessage);

        var snapshot = await snapshotSource.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken);
        var now = snapshot.GeneratedAtUtc.UtcDateTime;
        var summaries = new List<LedgerTenantSummaryDto>();

        foreach (var tenant in tenantProvider.GetAllTenants().OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var stats = LedgerTenantData.StatsFor(snapshot, tenant.Id);
            var hostnames = await hostnameResolver.ListHostnamesForTenantAsync(tenant.Id, cancellationToken);
            var checks = LedgerAssessment.Checks(tenant, hostnames, stats);

            summaries.Add(new LedgerTenantSummaryDto(
                tenant.Id,
                tenant.Name,
                hostnames,
                TenantInteractiveAuthSchemeResolver.ResolveSchemeName(tenant.Settings),
                LedgerTenantData.IsIsolated(snapshot, tenant.Id),
                stats.DataAvailable,
                LedgerAssessment.ActiveMembers(stats),
                LedgerAssessment.TenantAdmins(stats),
                stats.Templates.Count,
                stats.Templates.Count(t => t.IsLive),
                LedgerAssessment.CreatedLast30Days(stats, now),
                stats.LastActivityUtc is { } last ? new DateTimeOffset(last, TimeSpan.Zero) : null,
                LedgerAssessment.DailyLast14(stats, now),
                LedgerAssessment.Overall(checks),
                LedgerAssessment.Issues(checks)));
        }

        return Result<LedgerTenantsDto>.Success(new LedgerTenantsDto(snapshot.GeneratedAtUtc, summaries));
    }
}

public sealed record GetLedgerTenantDetailQuery(Guid TenantId, bool Refresh) : IRequest<Result<LedgerTenantDetailDto>>;

public sealed class GetLedgerTenantDetailQueryHandler(
    IPermissionCheckerService permissionChecker,
    ITenantConfigurationProvider tenantProvider,
    ITenantHostnameResolver hostnameResolver,
    IPlatformLedgerSnapshotSource snapshotSource)
    : IRequestHandler<GetLedgerTenantDetailQuery, Result<LedgerTenantDetailDto>>
{
    public async Task<Result<LedgerTenantDetailDto>> Handle(GetLedgerTenantDetailQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerTenantDetailDto>.Forbid(LedgerGate.ForbiddenMessage);

        var tenant = tenantProvider.GetAllTenants().FirstOrDefault(t => t.Id == request.TenantId);
        if (tenant is null)
            return Result<LedgerTenantDetailDto>.NotFound("Tenant not found in the platform catalogue.");

        var snapshot = await snapshotSource.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken);
        var stats = LedgerTenantData.StatsFor(snapshot, tenant.Id);
        var hostnames = await hostnameResolver.ListHostnamesForTenantAsync(tenant.Id, cancellationToken);
        var checks = LedgerAssessment.Checks(tenant, hostnames, stats);

        return Result<LedgerTenantDetailDto>.Success(new LedgerTenantDetailDto(
            tenant.Id,
            tenant.Name,
            snapshot.GeneratedAtUtc,
            hostnames,
            tenant.FrontendOrigins ?? [],
            TenantInteractiveAuthSchemeResolver.ResolveSchemeName(tenant.Settings),
            LedgerTenantData.IsIsolated(snapshot, tenant.Id),
            stats.DataAvailable,
            LedgerAssessment.MembersByRole(stats),
            stats.Memberships.Where(m => !m.IsActive).Sum(m => m.Count),
            LedgerAssessment.ApplicationsByStatus(stats),
            LedgerAssessment.FilesByStatus(stats),
            stats.FilesPendingOverThirtyMinutes,
            stats.FileStorageBytes,
            stats.Templates
                .Select(t => new LedgerTemplateDto(t.TemplateId, t.Name, t.IsLive, t.VersionCount, t.LatestVersion, t.OpenApplications))
                .ToList(),
            checks,
            LedgerAssessment.Issues(checks)));
    }
}

public sealed record GetLedgerPlatformHealthQuery(bool Refresh) : IRequest<Result<LedgerPlatformHealthDto>>;

public sealed class GetLedgerPlatformHealthQueryHandler(
    IPermissionCheckerService permissionChecker,
    ITenantConfigurationProvider tenantProvider,
    ITenantConfigurationRefreshState? refreshState,
    IHostEnvironment environment,
    IPlatformLedgerSnapshotSource snapshotSource)
    : IRequestHandler<GetLedgerPlatformHealthQuery, Result<LedgerPlatformHealthDto>>
{
    public async Task<Result<LedgerPlatformHealthDto>> Handle(GetLedgerPlatformHealthQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerPlatformHealthDto>.Forbid(LedgerGate.ForbiddenMessage);

        var snapshot = await snapshotSource.GetAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken);
        var tenants = tenantProvider.GetAllTenants();
        var names = tenants.ToDictionary(t => t.Id, t => t.Name);

        var databases = snapshot.Databases
            .OrderBy(d => d.Number)
            .Select(d => new LedgerDatabaseHealthDto(
                $"Database {d.Number}",
                d.TenantIds.Select(id => names.GetValueOrDefault(id, id.ToString())).ToList(),
                d.Reachable,
                d.LatencyMs,
                d.PendingOutboxMessages,
                d.OldestOutboxMessageUtc is { } oldest ? new DateTimeOffset(oldest, TimeSpan.Zero) : null,
                d.Error,
                d.LastMigration,
                d.PendingMigrations))
            .ToList();

        return Result<LedgerPlatformHealthDto>.Success(new LedgerPlatformHealthDto(
            snapshot.GeneratedAtUtc,
            environment.EnvironmentName,
            ApiVersion(),
            tenantProvider.Source,
            refreshState?.LastRefreshedUtc,
            tenants.Count,
            databases,
            ContractsVersion()));
    }

    /// <summary>The CoreLibs Contracts package the API was built with, so the Ledger can spot drift against Web.</summary>
    private static string? ContractsVersion()
    {
        var version = typeof(LedgerPlatformHealthDto).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var plus = version?.IndexOf('+') ?? -1;
        return plus > 0 ? version![..plus] : version;
    }

    private static string? ApiVersion()
    {
        var version = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        // Drop the "+commit" build metadata the SDK appends.
        var plus = version?.IndexOf('+') ?? -1;
        return plus > 0 ? version![..plus] : version;
    }
}

internal static class LedgerTenantData
{
    public static LedgerTenantStats StatsFor(PlatformLedgerSnapshot snapshot, Guid tenantId) =>
        snapshot.Tenants.TryGetValue(tenantId, out var stats)
            ? stats
            // A tenant added to the catalogue after the snapshot was built.
            : LedgerTenantStats.Unavailable(tenantId, LedgerTokenRefreshState.Unknown);

    public static bool IsIsolated(PlatformLedgerSnapshot snapshot, Guid tenantId) =>
        snapshot.Databases.FirstOrDefault(d => d.TenantIds.Contains(tenantId)) is { TenantIds.Count: 1 };
}
