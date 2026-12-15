using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GovUK.Dfe.FlexForms.Application.Services;

/// <inheritdoc />
public sealed class TenantTemplateCatalogue(
    IEaRepository<Template> templateRepository,
    ITenantContextAccessor tenantContextAccessor,
    ILogger<TenantTemplateCatalogue> logger) : ITenantTemplateCatalogue
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TemplateId>> GetTemplateIdsAsync(CancellationToken cancellationToken = default)
    {
        var tenant = tenantContextAccessor.CurrentTenant;
        if (tenant is null)
        {
            logger.LogWarning("No current tenant when resolving tenant template catalogue.");
            return Array.Empty<TemplateId>();
        }

        // Configured mappings are claimable only when the template exists and is legacy
        // (TenantId null) or owned by this tenant. Foreign TenantId GUIDs are ignored.
        // Fetch both tenant-owned templates and configured candidate templates in a single SQL query.
        var fromConfig = ReadConfiguredTemplateIds(tenant);
        var configuredIdSet = fromConfig.ToHashSet();

        var candidateRows = configuredIdSet.Count == 0
            ? await templateRepository.Query()
                .AsNoTracking()
                .Where(t => t.Id != null && t.TenantId == tenant.Id)
                .Select(t => new { Id = t.Id!, t.TenantId })
                .ToListAsync(cancellationToken)
            : await templateRepository.Query()
                .AsNoTracking()
                .Where(t => t.Id != null && (t.TenantId == tenant.Id || configuredIdSet.Contains(t.Id)))
                .Select(t => new { Id = t.Id!, t.TenantId })
                .ToListAsync(cancellationToken);

        var byId = candidateRows.ToDictionary(r => r.Id, r => r.TenantId);
        var claimableFromConfig = new List<TemplateId>(fromConfig.Count);

        foreach (var id in fromConfig)
        {
            if (!byId.TryGetValue(id, out var ownerTenantId))
            {
                logger.LogWarning(
                    "Ignoring HostMappings/template GUID {TemplateId} for tenant {TenantName}: template not found in EA database.",
                    id.Value,
                    tenant.Name);
                continue;
            }

            if (ownerTenantId is not null && ownerTenantId.Value != tenant.Id)
            {
                logger.LogWarning(
                    "Ignoring HostMappings/template GUID {TemplateId} for tenant {TenantName}: owned by another tenant ({OwnerTenantId}).",
                    id.Value,
                    tenant.Name,
                    ownerTenantId);
                continue;
            }

            claimableFromConfig.Add(id);
        }

        var ownedTemplateIds = candidateRows
            .Where(r => r.TenantId == tenant.Id)
            .Select(r => r.Id);

        var tenantTemplateIds = claimableFromConfig
            .Concat(ownedTemplateIds)
            .Distinct()
            .ToList()
            .AsReadOnly();

        logger.LogDebug(
            "Tenant {TenantName} catalogue resolved from claimable mappings and owned templates ({Count} template(s)).",
            tenant.Name,
            tenantTemplateIds.Count);

        return tenantTemplateIds;
    }

    /// <inheritdoc />
    public async Task<bool> ContainsAsync(TemplateId templateId, CancellationToken cancellationToken = default)
    {
        var catalogue = await GetTemplateIdsAsync(cancellationToken);
        return catalogue.Any(t => t == templateId);
    }

    private IReadOnlyList<TemplateId> ReadConfiguredTemplateIds(TenantConfiguration tenant) =>
        ReadConfiguredTemplateIds(tenant, logger);

    internal static IReadOnlyList<TemplateId> ReadConfiguredTemplateIds(
        TenantConfiguration tenant,
        ILogger? logger = null)
    {
        var templateIds = new List<TemplateId>();

        AddMappedIds(
            tenant,
            templateIds,
            "ApplicationTemplates:HostMappings",
            "ApplicationTemplates:HostMappings",
            logger);
        AddMappedIds(
            tenant,
            templateIds,
            "Template:HostMappings",
            "Template:HostMappings",
            logger);

        AddSingleId(tenant, templateIds, "ApplicationTemplates:TemplateId", logger);
        AddSingleId(tenant, templateIds, "Template:Id", logger);

        return templateIds
            .Distinct()
            .ToList()
            .AsReadOnly();
    }

    private static void AddMappedIds(
        TenantConfiguration tenant,
        List<TemplateId> templateIds,
        string sectionPath,
        string logLabel,
        ILogger? logger)
    {
        foreach (var child in tenant.Settings.GetSection(sectionPath).GetChildren())
        {
            var value = child.Value;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (Guid.TryParse(value, out var templateGuid))
            {
                templateIds.Add(new TemplateId(templateGuid));
                continue;
            }

            logger?.LogWarning(
                "Ignoring invalid template GUID in {Section} for tenant {TenantName}. RawValue={RawValue}",
                logLabel,
                tenant.Name,
                value);
        }
    }

    private static void AddSingleId(
        TenantConfiguration tenant,
        List<TemplateId> templateIds,
        string key,
        ILogger? logger)
    {
        var value = tenant.Settings[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (Guid.TryParse(value, out var templateGuid))
        {
            templateIds.Add(new TemplateId(templateGuid));
            return;
        }

        logger?.LogWarning(
            "Ignoring invalid template GUID in {Key} for tenant {TenantName}. RawValue={RawValue}",
            key,
            tenant.Name,
            value);
    }
}
