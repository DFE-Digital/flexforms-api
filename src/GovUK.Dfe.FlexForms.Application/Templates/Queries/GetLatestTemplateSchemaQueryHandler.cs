using GovUK.Dfe.CoreLibs.Caching.Helpers;
using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.Common;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Templates.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace GovUK.Dfe.FlexForms.Application.Templates.Queries;

public sealed record GetLatestTemplateSchemaQuery(Guid TemplateId)
    : IRequest<Result<TemplateSchemaDto>>;

public sealed class GetLatestTemplateSchemaQueryHandler(
    IHttpContextAccessor httpContextAccessor,
    IEaRepository<TemplateVersion> versionRepo,
    IPermissionCheckerService permissionCheckerService,
    ITenantTemplateResolver tenantTemplateResolver,
    ICacheService<IRedisCacheType> cacheService,
    ITenantContextAccessor tenantContextAccessor)
    : IRequestHandler<GetLatestTemplateSchemaQuery, Result<TemplateSchemaDto>>
{
    internal static string BuildCacheKey(ITenantContextAccessor tenantContextAccessor, Guid templateId) =>
        TenantCacheKeyHelper.CreateTenantScopedKey(
            tenantContextAccessor,
            $"TemplateSchema_Latest_{CacheKeyHelper.GenerateHashedCacheKey(templateId.ToString())}");

    public async Task<Result<TemplateSchemaDto>> Handle(
        GetLatestTemplateSchemaQuery request,
        CancellationToken cancellationToken)
    {
        try
        {
            var httpContext = httpContextAccessor.HttpContext;
            if (httpContext?.User is not { } user || !user.Identity?.IsAuthenticated == true)
                return Result<TemplateSchemaDto>.Failure("Not authenticated");

            var principalId = user.FindFirstValue("appid") ?? user.FindFirstValue("azp");

            if (string.IsNullOrEmpty(principalId))
                principalId = user.FindFirstValue(ClaimTypes.Email);

            if (string.IsNullOrEmpty(principalId))
                return Result<TemplateSchemaDto>.Forbid("No user identifier");

            var templateId = new TemplateId(request.TemplateId);
            if (!await tenantTemplateResolver.IsTemplateInCurrentTenantAsync(templateId, cancellationToken))
            {
                return Result<TemplateSchemaDto>.Forbid("Template does not belong to the current tenant");
            }

            if (!permissionCheckerService.HasPermission(
                    ResourceType.Template,
                    request.TemplateId.ToString(),
                    AccessType.Read))
            {
                return Result<TemplateSchemaDto>.Forbid("User does not have permission to read this template");
            }

            var cacheKey = BuildCacheKey(tenantContextAccessor, request.TemplateId);
            var methodName = nameof(GetLatestTemplateSchemaQueryHandler);

            // Cache TemplateSchemaDto? (not Result<T>) so a template with no versions yet
            // returns null and is never cached as a stale 404.
            var dto = await cacheService.GetOrAddAsync<TemplateSchemaDto?>(
                cacheKey,
                async () =>
                {
                    var latest = await new GetLatestTemplateVersionForTemplateQueryObject(templateId)
                        .Apply(versionRepo.Query().AsNoTracking())
                        .FirstOrDefaultAsync(cancellationToken);

                    if (latest is null)
                        return null;

                    return new TemplateSchemaDto
                    {
                        VersionNumber = latest.VersionNumber,
                        JsonSchema = latest.JsonSchema,
                        TemplateId = latest.TemplateId.Value,
                        TemplateVersionId = latest.Id!.Value
                    };
                },
                methodName);

            return dto is null
                ? Result<TemplateSchemaDto>.NotFound("Template version not found")
                : Result<TemplateSchemaDto>.Success(dto);
        }
        catch (Exception e)
        {
            return Result<TemplateSchemaDto>.Failure(e.ToString());
        }
    }
}
