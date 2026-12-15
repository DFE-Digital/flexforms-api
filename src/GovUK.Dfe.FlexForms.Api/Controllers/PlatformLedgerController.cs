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
