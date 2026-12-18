using Asp.Versioning;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.CoreLibs.Http.Models;
using GovUK.Dfe.FlexForms.Application.PlatformLedger.Queries;
using GovUK.Dfe.FlexForms.Infrastructure.Security;
using GovUK.Dfe.FlexForms.Application.PlatformHandoff;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace GovUK.Dfe.FlexForms.Api.Controllers;

/// <summary>
/// Read-only, cross-tenant figures for the SuperAdmin "Ledger" dashboard in Web.
/// Every action is a GET, changes nothing, and is limited to interactive SuperAdmin users
/// (the handlers check <c>IsInteractivePlatformAdmin</c>; tenant Admins get 403).
/// Figures come from a snapshot cached for about a minute; <c>refresh=true</c> asks for one
/// built in the last few seconds.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("v{version:apiVersion}/admin/platform/ledger")]
public class PlatformLedgerController(ISender sender) : ControllerBase
{
    /// <summary>
    /// Platform totals and an applications created/submitted series for a range (24h, 7d or 30d), or for a
    /// custom range of UTC days when <paramref name="from"/> and <paramref name="to"/> are given
    /// (both inclusive, at most 366 days, daily points; the response's range is <c>custom</c>).
    /// </summary>
    [HttpGet("overview")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Platform overview.", typeof(LedgerOverviewDto))]
    [SwaggerResponse(400, "Invalid range or dates.", typeof(ExceptionResponse))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerOverview(
        [FromQuery] string? range,
        [FromQuery] bool? refresh,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerOverviewQuery(range, refresh == true, from, to), cancellationToken));

    /// <summary>
    /// One row per tenant with counts, a 14-day activity line and configuration issues.
    /// </summary>
    [HttpGet("tenants")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Tenant rows.", typeof(LedgerTenantsDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerTenants(
        [FromQuery] bool? refresh,
        CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerTenantsQuery(refresh == true), cancellationToken));

    /// <summary>
    /// Detail for one tenant: members by role, applications and files by status, templates and checks.
    /// </summary>
    [HttpGet("tenants/{tenantId:guid}")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Tenant detail.", typeof(LedgerTenantDetailDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    [SwaggerResponse(404, "Tenant not in the catalogue.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerTenantDetail(
        Guid tenantId,
        [FromQuery] bool? refresh,
        CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerTenantDetailQuery(tenantId, refresh == true), cancellationToken));

    /// <summary>
    /// Configuration catalogue state and the reachability of each EA database (no server names).
    /// </summary>
    [HttpGet("health")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Platform health.", typeof(LedgerPlatformHealthDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerPlatformHealth(
        [FromQuery] bool? refresh,
        CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerPlatformHealthQuery(refresh == true), cancellationToken));

    /// <summary>
    /// Service Bus topics used by FlexForms: each subscription's active and dead-letter counts and, when Azure Monitor
    /// is set up, messages published and delivered per hour for 24 hours. Never reads message bodies.
    /// </summary>
    [HttpGet("messaging")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Service Bus topics.", typeof(LedgerMessagingDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerMessaging([FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerMessagingQuery(refresh == true), cancellationToken));

    /// <summary>
    /// Health of the services the platform links to (API, Web, Prism, file scanner, ClamAV, Redis, Service Bus and any
    /// configured extras): a health check where one is set up, and each service's last hour in Application Insights.
    /// </summary>
    [HttpGet("services")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Linked services.", typeof(LedgerServicesDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerServices([FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerServicesQuery(refresh == true), cancellationToken));

    /// <summary>
    /// Exceptions across the configured Application Insights resources for <c>1h</c>, <c>24h</c> (default) or <c>7d</c>:
    /// a count per bucket, the most frequent problems and the latest 50, each with an Azure portal link.
    /// </summary>
    [HttpGet("exceptions")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Exceptions.", typeof(LedgerExceptionsDto))]
    [SwaggerResponse(400, "Invalid range.", typeof(ExceptionResponse))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerExceptions([FromQuery] string? range, [FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerExceptionsQuery(range, refresh == true), cancellationToken));

    /// <summary>
    /// Tenant setting changes from the settings audit, newest first, with who made them. Optionally for one tenant and
    /// between two UTC days (inclusive, at most 366). <paramref name="take"/> defaults to 100 (at most 500). Never values.
    /// </summary>
    [HttpGet("config-changes")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Setting changes.", typeof(LedgerConfigChangesDto))]
    [SwaggerResponse(400, "Invalid dates or take.", typeof(ExceptionResponse))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    [SwaggerResponse(404, "Tenant not in the catalogue.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerConfigChanges(
        [FromQuery] Guid? tenantId,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] int? take,
        CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerConfigChangesQuery(tenantId, from, to, take), cancellationToken));

    /// <summary>
    /// A tenant's reporting (Prism) export settings: its default for undecided fields and, per template, the resolved
    /// default and how many fields are allowed, denied or undecided. Read from reporting.
    /// </summary>
    [HttpGet("tenants/{tenantId:guid}/reporting-export")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Reporting export settings.", typeof(LedgerTenantExportDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    [SwaggerResponse(404, "Tenant not in the catalogue.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerTenantReportingExport(Guid tenantId, [FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerTenantExportQuery(tenantId, refresh == true), cancellationToken));

    /// <summary>
    /// Issues a single-use code that signs the calling SuperAdmin in to <paramref name="tenantId"/>'s site without
    /// that tenant's own sign-in. The code lasts about a minute and is redeemed by Web on the returned hostname at
    /// <c>/platform-handoff</c>. Audited. Returns <c>code</c>, <c>hostname</c> and <c>expiresAtUtc</c>.
    /// </summary>
    [HttpPost("tenants/{tenantId:guid}/handoff")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Handoff code and the hostname to redeem it on.", typeof(Dictionary<string, string>))]
    [SwaggerResponse(400, "The tenant has no hostname.", typeof(ExceptionResponse))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required, or handoff is switched off.", typeof(ExceptionResponse))]
    [SwaggerResponse(404, "Tenant not found.", typeof(ExceptionResponse))]
    public async Task<IActionResult> CreateLedgerTenantHandoff(Guid tenantId, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new CreatePlatformHandoffCommand(tenantId), cancellationToken));

    /// <summary>
    /// Peeks the oldest dead-lettered messages of one monitored topic subscription (default 10, at most 25). Read-only:
    /// nothing is removed or moved. Bodies and properties are shortened, and e-mail addresses, tokens and signed URLs
    /// are replaced before they leave the API.
    /// </summary>
    [HttpGet("messaging/dead-letters")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Dead-lettered messages.", typeof(LedgerDeadLettersDto))]
    [SwaggerResponse(400, "Missing topic or subscription, or invalid take.", typeof(ExceptionResponse))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    [SwaggerResponse(404, "Not a subscription the Ledger monitors.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerDeadLetters(
        [FromQuery] string? topic, [FromQuery] string? subscription, [FromQuery] int? take, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerDeadLettersQuery(topic, subscription, take), cancellationToken));

    /// <summary>Reporting (Prism) freshness per tenant, outdated projections, and running or recent backfills.</summary>
    [HttpGet("prism")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Reporting freshness.", typeof(LedgerPrismDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerPrism([FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerPrismQuery(refresh == true), cancellationToken));

    /// <summary>Virus scanning: results in the last 24 hours, recent infected uploads (no file names), backlog and definitions.</summary>
    [HttpGet("scanning")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Scanning pipeline.", typeof(LedgerScanningDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerScanning([FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerScanningQuery(refresh == true), cancellationToken));

    /// <summary>TLS certificates, Entra client secrets and the Data Protection key ring, soonest expiry first. Never secret values.</summary>
    [HttpGet("expiries")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Expiries.", typeof(LedgerExpiriesDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerExpiries([FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerExpiriesQuery(refresh == true), cancellationToken));

    /// <summary>Token exchanges per tenant in the last 24 hours (refused and failed) and Test Auth locks (masked e-mails).</summary>
    [HttpGet("sign-ins")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Sign-in health.", typeof(LedgerSignInsDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerSignIns([FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerSignInsQuery(refresh == true), cancellationToken));

    /// <summary>Request failures, p95 latency, exceptions and GOV.UK Notify failures per tenant, and the slowest operations.</summary>
    [HttpGet("tenant-errors")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Per-tenant errors.", typeof(LedgerTenantErrorsDto))]
    [SwaggerResponse(400, "Invalid range.", typeof(ExceptionResponse))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerTenantErrors([FromQuery] string? range, [FromQuery] bool? refresh, CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerTenantErrorsQuery(range, refresh == true), cancellationToken));

    /// <summary>
    /// The Azure resources the Ledger reads (Application Insights and Service Bus resource ids, each service's role name,
    /// the watched topics). The page uses them to read Azure with the SuperAdmin's own Azure sign-in. Ids only, never keys.
    /// </summary>
    [HttpGet("monitoring-targets")]
    [Authorize(Policy = AuthConstants.TenantAdminUserPolicy)]
    [SwaggerResponse(200, "Monitoring targets.", typeof(LedgerMonitoringTargetsDto))]
    [SwaggerResponse(403, "Forbidden - interactive SuperAdmin required.", typeof(ExceptionResponse))]
    public async Task<IActionResult> GetLedgerMonitoringTargets(CancellationToken cancellationToken)
        => ToResponse(await sender.Send(new GetLedgerMonitoringTargetsQuery(), cancellationToken));

    private static IActionResult ToResponse<T>(Result<T> result)
    {
        if (result.IsSuccess)
            return new ObjectResult(result) { StatusCode = StatusCodes.Status200OK };

        var statusCode = result.ErrorCode switch
        {
            DomainErrorCode.Forbidden => StatusCodes.Status403Forbidden,
            DomainErrorCode.NotFound => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status400BadRequest
        };

        return new ObjectResult(new ExceptionResponse
        {
            StatusCode = statusCode,
            Message = result.Error ?? "Request failed",
            ExceptionType = result.ErrorCode?.ToString() ?? "Error"
        })
        {
            StatusCode = statusCode
        };
    }
}
