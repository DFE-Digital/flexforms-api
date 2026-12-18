using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using MediatR;

namespace GovUK.Dfe.FlexForms.Application.PlatformLedger.Queries;

// The Ledger's maintenance views: dead-letter peek, reporting freshness, scanning, expiries, sign-ins and
// per-tenant errors. Read-only, cross-tenant and SuperAdmin-only, like every other Ledger query.

internal static class LedgerMaintenanceRules
{
    public const int DefaultDeadLetters = 10;
    public const int MaxDeadLetters = 25;

    /// <summary>Expiries move in days, and a check opens a TLS connection per tenant hostname.</summary>
    public static readonly TimeSpan ExpiriesMaxAge = TimeSpan.FromMinutes(30);

    /// <summary>Reporting freshness and scanning read several sources each.</summary>
    public static readonly TimeSpan SlowMaxAge = TimeSpan.FromMinutes(2);

    public static TimeSpan Age(bool refresh, TimeSpan normal) => refresh ? LedgerAssessment.RefreshMaxAge : normal;
}

/// <param name="Take">At most this many, oldest first (default 10, at most 25).</param>
public sealed record GetLedgerDeadLettersQuery(string? Topic, string? Subscription, int? Take) : IRequest<Result<LedgerDeadLettersDto>>;

public sealed class GetLedgerDeadLettersQueryHandler(
    IPermissionCheckerService permissionChecker,
    IPlatformMessagingMonitor messaging,
    IPlatformDeadLetterReader reader)
    : IRequestHandler<GetLedgerDeadLettersQuery, Result<LedgerDeadLettersDto>>
{
    public async Task<Result<LedgerDeadLettersDto>> Handle(GetLedgerDeadLettersQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerDeadLettersDto>.Forbid(LedgerGate.ForbiddenMessage);

        if (string.IsNullOrWhiteSpace(request.Topic) || string.IsNullOrWhiteSpace(request.Subscription))
            return Result<LedgerDeadLettersDto>.Validation("Topic and subscription are required.");

        var take = request.Take ?? LedgerMaintenanceRules.DefaultDeadLetters;
        if (take is < 1 or > LedgerMaintenanceRules.MaxDeadLetters)
            return Result<LedgerDeadLettersDto>.Validation($"Take must be between 1 and {LedgerMaintenanceRules.MaxDeadLetters}.");

        // Only a subscription the Ledger already lists can be peeked: no arbitrary entity names reach Service Bus.
        var bus = await messaging.GetAsync(LedgerAssessment.DefaultMaxAge, cancellationToken);
        var topic = bus.Topics.FirstOrDefault(t => string.Equals(t.Name, request.Topic.Trim(), StringComparison.OrdinalIgnoreCase));
        var subscription = topic?.Subscriptions.FirstOrDefault(s => string.Equals(s.Name, request.Subscription.Trim(), StringComparison.OrdinalIgnoreCase));
        if (topic is null || subscription is null)
            return Result<LedgerDeadLettersDto>.NotFound("That topic subscription is not one the Ledger monitors.");

        return Result<LedgerDeadLettersDto>.Success(
            await reader.PeekAsync(topic.Name, subscription.Name, subscription.DeadLetterMessages, take, cancellationToken));
    }
}

public sealed record GetLedgerPrismQuery(bool Refresh) : IRequest<Result<LedgerPrismDto>>;

public sealed class GetLedgerPrismQueryHandler(IPermissionCheckerService permissionChecker, IPlatformPrismMonitor monitor)
    : IRequestHandler<GetLedgerPrismQuery, Result<LedgerPrismDto>>
{
    public async Task<Result<LedgerPrismDto>> Handle(GetLedgerPrismQuery request, CancellationToken cancellationToken) =>
        !permissionChecker.IsInteractivePlatformAdmin()
            ? Result<LedgerPrismDto>.Forbid(LedgerGate.ForbiddenMessage)
            : Result<LedgerPrismDto>.Success(await monitor.GetAsync(
                LedgerMaintenanceRules.Age(request.Refresh, LedgerMaintenanceRules.SlowMaxAge), cancellationToken));
}

public sealed record GetLedgerScanningQuery(bool Refresh) : IRequest<Result<LedgerScanningDto>>;

public sealed class GetLedgerScanningQueryHandler(IPermissionCheckerService permissionChecker, IPlatformScanningMonitor monitor)
    : IRequestHandler<GetLedgerScanningQuery, Result<LedgerScanningDto>>
{
    public async Task<Result<LedgerScanningDto>> Handle(GetLedgerScanningQuery request, CancellationToken cancellationToken) =>
        !permissionChecker.IsInteractivePlatformAdmin()
            ? Result<LedgerScanningDto>.Forbid(LedgerGate.ForbiddenMessage)
            : Result<LedgerScanningDto>.Success(await monitor.GetAsync(
                LedgerMaintenanceRules.Age(request.Refresh, LedgerMaintenanceRules.SlowMaxAge), cancellationToken));
}

public sealed record GetLedgerExpiriesQuery(bool Refresh) : IRequest<Result<LedgerExpiriesDto>>;

public sealed class GetLedgerExpiriesQueryHandler(IPermissionCheckerService permissionChecker, IPlatformExpiriesMonitor monitor)
    : IRequestHandler<GetLedgerExpiriesQuery, Result<LedgerExpiriesDto>>
{
    public async Task<Result<LedgerExpiriesDto>> Handle(GetLedgerExpiriesQuery request, CancellationToken cancellationToken) =>
        !permissionChecker.IsInteractivePlatformAdmin()
            ? Result<LedgerExpiriesDto>.Forbid(LedgerGate.ForbiddenMessage)
            : Result<LedgerExpiriesDto>.Success(await monitor.GetAsync(
                LedgerMaintenanceRules.Age(request.Refresh, LedgerMaintenanceRules.ExpiriesMaxAge), cancellationToken));
}

public sealed record GetLedgerMonitoringTargetsQuery : IRequest<Result<LedgerMonitoringTargetsDto>>;

public sealed class GetLedgerMonitoringTargetsQueryHandler(IPermissionCheckerService permissionChecker, IPlatformServicesMonitor monitor)
    : IRequestHandler<GetLedgerMonitoringTargetsQuery, Result<LedgerMonitoringTargetsDto>>
{
    public Task<Result<LedgerMonitoringTargetsDto>> Handle(GetLedgerMonitoringTargetsQuery request, CancellationToken cancellationToken) =>
        Task.FromResult(!permissionChecker.IsInteractivePlatformAdmin()
            ? Result<LedgerMonitoringTargetsDto>.Forbid(LedgerGate.ForbiddenMessage)
            : Result<LedgerMonitoringTargetsDto>.Success(monitor.GetTargets()));
}

public sealed record GetLedgerSignInsQuery(bool Refresh) : IRequest<Result<LedgerSignInsDto>>;

public sealed class GetLedgerSignInsQueryHandler(IPermissionCheckerService permissionChecker, IPlatformTenantTelemetryMonitor monitor)
    : IRequestHandler<GetLedgerSignInsQuery, Result<LedgerSignInsDto>>
{
    public async Task<Result<LedgerSignInsDto>> Handle(GetLedgerSignInsQuery request, CancellationToken cancellationToken) =>
        !permissionChecker.IsInteractivePlatformAdmin()
            ? Result<LedgerSignInsDto>.Forbid(LedgerGate.ForbiddenMessage)
            : Result<LedgerSignInsDto>.Success(await monitor.GetSignInsAsync(LedgerAssessment.MaxAge(request.Refresh), cancellationToken));
}

/// <param name="Range"><c>1h</c>, <c>24h</c> (default) or <c>7d</c>.</param>
public sealed record GetLedgerTenantErrorsQuery(string? Range, bool Refresh) : IRequest<Result<LedgerTenantErrorsDto>>;

public sealed class GetLedgerTenantErrorsQueryHandler(IPermissionCheckerService permissionChecker, IPlatformTenantTelemetryMonitor monitor)
    : IRequestHandler<GetLedgerTenantErrorsQuery, Result<LedgerTenantErrorsDto>>
{
    public async Task<Result<LedgerTenantErrorsDto>> Handle(GetLedgerTenantErrorsQuery request, CancellationToken cancellationToken)
    {
        if (!permissionChecker.IsInteractivePlatformAdmin())
            return Result<LedgerTenantErrorsDto>.Forbid(LedgerGate.ForbiddenMessage);

        var range = string.IsNullOrWhiteSpace(request.Range) ? "24h" : request.Range.Trim().ToLowerInvariant();
        if (!LedgerMonitoringRules.ExceptionRanges.Contains(range))
            return Result<LedgerTenantErrorsDto>.Validation("Range must be 1h, 24h or 7d.");

        return Result<LedgerTenantErrorsDto>.Success(await monitor.GetErrorsAsync(range, LedgerAssessment.MaxAge(request.Refresh), cancellationToken));
    }
}
