using System.Security.Claims;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Templates.QueryObjects;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace GovUK.Dfe.FlexForms.Application.Templates.Queries;

/// <summary>
/// Returns templates in the current tenant that the caller is allowed to access.
/// Template managers and admins receive the full tenant catalogue (including non-live templates for preview).
/// Other users receive catalogue ∩ permissions ∩ live templates.
/// </summary>
public sealed record GetAccessibleTemplatesQuery
    : IRequest<Result<IReadOnlyCollection<TemplateDto>>>;

/// <summary>
/// Handles <see cref="GetAccessibleTemplatesQuery"/>.
/// </summary>
public sealed class GetAccessibleTemplatesQueryHandler(
    IEaRepository<Template> templateRepository,
    IEaRepository<User> userRepository,
    IHttpContextAccessor httpContextAccessor,
    ITenantTemplateCatalogue tenantTemplateCatalogue,
    IUserAccessibleTemplateService userAccessibleTemplateService,
    IPermissionCheckerService permissionCheckerService)
    : IRequestHandler<GetAccessibleTemplatesQuery, Result<IReadOnlyCollection<TemplateDto>>>
{
    public async Task<Result<IReadOnlyCollection<TemplateDto>>> Handle(
        GetAccessibleTemplatesQuery request,
        CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<TemplateId> accessibleIds;
            var canManageTemplates = permissionCheckerService.CanManageTemplates();
            var canManageUsers = permissionCheckerService.CanManageUsers();
            var canViewFullCatalogue = canManageTemplates || canManageUsers;

            if (canViewFullCatalogue)
            {
                accessibleIds = await tenantTemplateCatalogue.GetTemplateIdsAsync(cancellationToken);
            }
            else
            {
                var httpContext = httpContextAccessor.HttpContext;
                if (httpContext?.User is not ClaimsPrincipal principal || principal.Identity?.IsAuthenticated != true)
                {
                    return Result<IReadOnlyCollection<TemplateDto>>.Forbid("Not authenticated");
                }

                var principalId = principal.FindFirstValue(ClaimTypes.Email)
                    ?? principal.FindFirstValue("appid")
                    ?? principal.FindFirstValue("azp");

                if (string.IsNullOrWhiteSpace(principalId))
                {
                    return Result<IReadOnlyCollection<TemplateDto>>.Forbid("No user identifier");
                }

                User? dbUser;
                if (principalId.Contains('@'))
                {
                    dbUser = await new GetUserWithAllPermissionsByEmailQueryObject(principalId)
                        .Apply(userRepository.Query().AsNoTracking())
                        .FirstOrDefaultAsync(cancellationToken);
                }
                else
                {
                    dbUser = await new GetUserWithAllPermissionsByExternalIdQueryObject(principalId)
                        .Apply(userRepository.Query().AsNoTracking())
                        .FirstOrDefaultAsync(cancellationToken);
                }

                if (dbUser is null)
                {
                    return Result<IReadOnlyCollection<TemplateDto>>.NotFound("User not found");
                }

                accessibleIds = await userAccessibleTemplateService.GetAccessibleTemplateIdsAsync(
                    dbUser.Permissions,
                    cancellationToken);
            }

            if (accessibleIds.Count == 0)
            {
                return Result<IReadOnlyCollection<TemplateDto>>.Success(Array.Empty<TemplateDto>());
            }

            var templatesQuery = new GetTemplatesByIdsQueryObject(accessibleIds)
                .Apply(templateRepository.Query().AsNoTracking());

            // End users only see live templates; template/user managers and admins see all for preview/publish/user assignment.
            if (!canViewFullCatalogue)
            {
                templatesQuery = templatesQuery.Where(t => t.IsLive);
            }

            var templates = await templatesQuery
                .Select(t => new
                {
                    t.Id,
                    t.Name,
                    t.CreatedOn,
                    t.IsLive,
                    LatestVersionNumber = t.TemplateVersions
                        .OrderByDescending(v => v.CreatedOn)
                        .Select(v => v.VersionNumber)
                        .FirstOrDefault()
                })
                .ToListAsync(cancellationToken);

            // HostMappings-only GUIDs with no DB row are omitted from detail listing.
            var dtos = templates
                .Select(t => new TemplateDto
                {
                    TemplateId = t.Id!.Value,
                    Name = t.Name,
                    CreatedOn = t.CreatedOn,
                    LatestVersionNumber = t.LatestVersionNumber,
                    IsLive = t.IsLive
                })
                .ToList()
                .AsReadOnly();

            return Result<IReadOnlyCollection<TemplateDto>>.Success(dtos);
        }
        catch (Exception ex)
        {
            return Result<IReadOnlyCollection<TemplateDto>>.Failure(ex.ToString());
        }
    }
}
