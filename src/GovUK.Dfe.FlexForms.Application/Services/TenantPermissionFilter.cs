using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;

namespace GovUK.Dfe.FlexForms.Application.Services;

/// <inheritdoc />
public sealed class TenantPermissionFilter(
    ITenantTemplateCatalogue tenantTemplateCatalogue,
    IApplicationRepository applicationRepository,
    ITenantContextAccessor tenantContextAccessor,
    ILogger<TenantPermissionFilter> logger) : ITenantPermissionFilter
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<Permission>> FilterToCurrentTenantAsync(
        IEnumerable<Permission> permissions,
        CancellationToken cancellationToken = default)
    {
        var currentTenantId = tenantContextAccessor.CurrentTenant?.Id;
        if (currentTenantId is null)
            return Array.Empty<Permission>();

        var tenantTemplateIds = (await tenantTemplateCatalogue.GetTemplateIdsAsync(cancellationToken))
            .Select(id => id.Value)
            .ToHashSet();

        var permissionList = permissions.ToList();
        if (permissionList.Count == 0)
            return permissionList;

        var applicationOwnership = await BuildApplicationOwnershipMapAsync(
            permissionList,
            cancellationToken);

        return permissionList
            .Where(p => BelongsToTenant(
                p,
                currentTenantId.Value,
                tenantTemplateIds,
                applicationOwnership))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<bool> ApplicationBelongsToCurrentTenantAsync(
        Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        var currentTenantId = tenantContextAccessor.CurrentTenant?.Id;
        if (currentTenantId is null || applicationId == Guid.Empty)
            return false;

        var tenantTemplateIds = (await tenantTemplateCatalogue.GetTemplateIdsAsync(cancellationToken))
            .Select(id => id.Value)
            .ToHashSet();

        if (tenantTemplateIds.Count == 0)
        {
            logger.LogWarning(
                "Denying application {ApplicationId}: tenant {TenantId} catalogue is empty.",
                applicationId,
                currentTenantId);
            return false;
        }

        var applicationIdVo = new ApplicationId(applicationId);
        // Catalogue membership already rejects foreign TenantId HostMappings.
        // Also require the application template to be legacy (null) or owned by this tenant.
        var ownership = await applicationRepository.Query()
            .AsNoTracking()
            .Where(a => a.Id == applicationIdVo)
            .Select(a => new
            {
                TemplateId = (Guid?)a.TemplateVersion!.TemplateId.Value,
                OwnerTenantId = a.TemplateVersion!.Template!.TenantId
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (ownership?.TemplateId is null)
        {
            logger.LogWarning(
                "Denying application {ApplicationId}: application or template version was not found.",
                applicationId);
            return false;
        }

        return EvaluateApplicationOwnership(
            applicationId,
            ownership.TemplateId.Value,
            ownership.OwnerTenantId,
            currentTenantId.Value,
            tenantTemplateIds);
    }

    /// <inheritdoc />
    public async Task<bool> ApplicationBelongsToCurrentTenantAsync(
        Guid applicationId,
        Guid templateId,
        Guid? ownerTenantId,
        CancellationToken cancellationToken = default)
    {
        var currentTenantId = tenantContextAccessor.CurrentTenant?.Id;
        if (currentTenantId is null || applicationId == Guid.Empty || templateId == Guid.Empty)
            return false;

        var tenantTemplateIds = (await tenantTemplateCatalogue.GetTemplateIdsAsync(cancellationToken))
            .Select(id => id.Value)
            .ToHashSet();

        if (tenantTemplateIds.Count == 0)
        {
            logger.LogWarning(
                "Denying application {ApplicationId}: tenant {TenantId} catalogue is empty.",
                applicationId,
                currentTenantId);
            return false;
        }

        return EvaluateApplicationOwnership(
            applicationId,
            templateId,
            ownerTenantId,
            currentTenantId.Value,
            tenantTemplateIds);
    }

    private bool EvaluateApplicationOwnership(
        Guid applicationId,
        Guid templateId,
        Guid? ownerTenantId,
        Guid currentTenantId,
        HashSet<Guid> tenantTemplateIds)
    {
        if (ownerTenantId is not null && ownerTenantId.Value != currentTenantId)
        {
            logger.LogWarning(
                "Denying application {ApplicationId}: template {TemplateId} is owned by another tenant ({OwnerTenantId}).",
                applicationId,
                templateId,
                ownerTenantId);
            return false;
        }

        var belongs = tenantTemplateIds.Contains(templateId);
        if (!belongs)
        {
            logger.LogWarning(
                "Denying application {ApplicationId}: template {TemplateId} is not in tenant {TenantId} catalogue.",
                applicationId,
                templateId,
                currentTenantId);
        }

        return belongs;
    }

    /// <summary>
    /// Application/template grants belong to the current tenant when their template is in the
    /// tenant catalogue (claimable HostMappings plus tenant-owned rows) and is not owned by
    /// another tenant.
    /// </summary>
    internal static bool BelongsToTenant(
        Permission permission,
        Guid currentTenantId,
        HashSet<Guid> tenantTemplateIds,
        IReadOnlyDictionary<Guid, ApplicationOwnership> applicationOwnership)
    {
        switch (permission.ResourceType)
        {
            case ResourceType.Template:
                if (TenantScopedIdentityKey.IsAnyKey(permission.ResourceKey))
                {
                    return TenantScopedIdentityKey.AnyBelongsToTenant(permission.ResourceKey, currentTenantId)
                           && tenantTemplateIds.Count > 0;
                }

                return Guid.TryParse(permission.ResourceKey, out var templateGuid)
                       && tenantTemplateIds.Contains(templateGuid);

            case ResourceType.Application:
            case ResourceType.ApplicationFiles:
                if (TenantScopedIdentityKey.IsAnyKey(permission.ResourceKey))
                {
                    return TenantScopedIdentityKey.AnyBelongsToTenant(permission.ResourceKey, currentTenantId)
                           && tenantTemplateIds.Count > 0;
                }

                if (!TryResolveApplicationId(permission, out var applicationGuid))
                    return false;

                return applicationOwnership.TryGetValue(applicationGuid, out var ownership)
                       && tenantTemplateIds.Contains(ownership.TemplateId)
                       && (ownership.OwnerTenantId is null || ownership.OwnerTenantId == currentTenantId);

            case ResourceType.FileValidation:
                if (TenantScopedIdentityKey.IsAnyKey(permission.ResourceKey))
                    return TenantScopedIdentityKey.AnyBelongsToTenant(permission.ResourceKey, currentTenantId);

                return Guid.TryParse(permission.ResourceKey, out var fvTemplateGuid)
                       && tenantTemplateIds.Contains(fvTemplateGuid);

            case ResourceType.Notifications:
                return TenantScopedIdentityKey.NotificationsBelongToTenant(
                    permission.ResourceKey,
                    currentTenantId);

            case ResourceType.User:
            default:
                if (TenantScopedIdentityKey.IsAnyKey(permission.ResourceKey))
                    return TenantScopedIdentityKey.AnyBelongsToTenant(permission.ResourceKey, currentTenantId);

                return true;
        }
    }

    private async Task<IReadOnlyDictionary<Guid, ApplicationOwnership>> BuildApplicationOwnershipMapAsync(
        IReadOnlyCollection<Permission> permissions,
        CancellationToken cancellationToken)
    {
        // Use ApplicationId value objects (not Guid/.Value) so EF can translate Contains.
        var applicationIds = permissions
            .Where(p => p.ResourceType is ResourceType.Application or ResourceType.ApplicationFiles)
            .Select(p => TryResolveApplicationId(p, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Select(id => new ApplicationId(id))
            .ToHashSet();

        if (applicationIds.Count == 0)
            return new Dictionary<Guid, ApplicationOwnership>();

        var rows = await applicationRepository.Query()
            .AsNoTracking()
            .Where(a => a.Id != null && applicationIds.Contains(a.Id))
            .Select(a => new
            {
                ApplicationId = a.Id!,
                TemplateId = a.TemplateVersion!.TemplateId,
                OwnerTenantId = a.TemplateVersion!.Template!.TenantId
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            row => row.ApplicationId.Value,
            row => new ApplicationOwnership(row.TemplateId.Value, row.OwnerTenantId));
    }

    private static bool TryResolveApplicationId(Permission permission, out Guid applicationId)
    {
        if (permission.ApplicationId is not null)
        {
            applicationId = permission.ApplicationId.Value;
            return applicationId != Guid.Empty;
        }

        return Guid.TryParse(permission.ResourceKey, out applicationId) && applicationId != Guid.Empty;
    }

    internal readonly record struct ApplicationOwnership(Guid TemplateId, Guid? OwnerTenantId);
}
