using System.Security.Claims;
using GovUK.Dfe.CoreLibs.Caching.Helpers;
using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.Common;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Templates.QueryObjects;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace GovUK.Dfe.FlexForms.Application.Templates.Queries;

public sealed record GetTemplateSchemaByVersionQuery(Guid TemplateId, string VersionNumber)
    : IRequest<Result<TemplateSchemaDto>>;

public sealed class GetTemplateSchemaByVersionQueryHandler(
    IHttpContextAccessor httpContextAccessor,
    IEaRepository<User> userRepo,
    IEaRepository<TemplateVersion> versionRepo,
    IPermissionCheckerService permissionCheckerService,
    ITenantTemplateResolver tenantTemplateResolver,
    ICacheService<IRedisCacheType>? cacheService = null,
    ITenantContextAccessor? tenantContextAccessor = null)
    : IRequestHandler<GetTemplateSchemaByVersionQuery, Result<TemplateSchemaDto>>
{
    public async Task<Result<TemplateSchemaDto>> Handle(
        GetTemplateSchemaByVersionQuery request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.VersionNumber))
                return Result<TemplateSchemaDto>.Validation("Version number is required");

            var httpContext = httpContextAccessor.HttpContext;
            if (httpContext?.User is not { } user || user.Identity?.IsAuthenticated != true)
                return Result<TemplateSchemaDto>.Failure("Not authenticated");

            var principalId = user.FindFirstValue("appid") ?? user.FindFirstValue("azp");
            if (string.IsNullOrEmpty(principalId))
                principalId = user.FindFirstValue(ClaimTypes.Email);

            if (string.IsNullOrEmpty(principalId))
                return Result<TemplateSchemaDto>.Forbid("No user identifier");

            var templateId = new TemplateId(request.TemplateId);
            if (!await tenantTemplateResolver.IsTemplateInCurrentTenantAsync(templateId, cancellationToken))
                return Result<TemplateSchemaDto>.Forbid("Template does not belong to the current tenant");

            var userExists = principalId.Contains('@')
                ? await new GetUserByEmailQueryObject(principalId, includeRole: false)
                    .Apply(userRepo.Query().AsNoTracking())
                    .AnyAsync(cancellationToken)
                : await new GetUserByExternalProviderIdQueryObject(principalId)
                    .Apply(userRepo.Query().AsNoTracking())
                    .AnyAsync(cancellationToken);

            if (!userExists)
                return Result<TemplateSchemaDto>.NotFound("User not found");

            if (!permissionCheckerService.HasPermission(
                    ResourceType.Template,
                    request.TemplateId.ToString(),
                    AccessType.Read))
            {
                return Result<TemplateSchemaDto>.Forbid("User does not have permission to read this template");
            }

            var trimmedVersion = request.VersionNumber.Trim();

            Task<TemplateSchemaDto?> FetchVersionAsync() =>
                LoadVersionAsync(templateId, trimmedVersion, cancellationToken);

            TemplateSchemaDto? dto;
            if (cacheService is null || tenantContextAccessor?.CurrentTenant is null)
            {
                dto = await FetchVersionAsync();
            }
            else
            {
                var cacheKey = TenantCacheKeyHelper.CreateTenantScopedKey(
                    tenantContextAccessor,
                    $"TemplateSchema_Version_{CacheKeyHelper.GenerateHashedCacheKey($"{request.TemplateId}:{trimmedVersion}")}");

                // Cache TemplateSchemaDto? (not Result<T>) so missing versions return null
                // and are never stored in Redis (preventing stale 404s after publication).
                dto = await cacheService.GetOrAddAsync(
                    cacheKey,
                    FetchVersionAsync,
                    nameof(GetTemplateSchemaByVersionQueryHandler));
            }

            return dto is null
                ? Result<TemplateSchemaDto>.NotFound("Template version not found")
                : Result<TemplateSchemaDto>.Success(dto);
        }
        catch (Exception ex)
        {
            return Result<TemplateSchemaDto>.Failure(ex.ToString());
        }
    }

    private async Task<TemplateSchemaDto?> LoadVersionAsync(
        TemplateId templateId,
        string versionNumber,
        CancellationToken cancellationToken)
    {
        var version = await new GetTemplateVersionByNumberQueryObject(templateId, versionNumber)
            .Apply(versionRepo.Query().AsNoTracking())
            .FirstOrDefaultAsync(cancellationToken);

        if (version is null)
            return null;

        return new TemplateSchemaDto
        {
            TemplateId = version.TemplateId.Value,
            TemplateVersionId = version.Id!.Value,
            VersionNumber = version.VersionNumber,
            JsonSchema = version.JsonSchema
        };
    }
}
