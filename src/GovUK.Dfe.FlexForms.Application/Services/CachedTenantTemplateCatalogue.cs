using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.FlexForms.Application.Common;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;

namespace GovUK.Dfe.FlexForms.Application.Services;

/// <summary>
/// Invalidates the cached tenant template catalogue after a template is created or tenant mappings change.
/// </summary>
public interface ITenantTemplateCatalogueCacheInvalidator
{
    /// <summary>
    /// Removes the cached template catalogue entry for the current tenant.
    /// </summary>
    void InvalidateForCurrentTenant();
}

/// <summary>
/// Caching decorator around <see cref="TenantTemplateCatalogue"/> that stores each tenant's
/// resolved template IDs in Redis under a tenant-scoped key.
/// </summary>
public sealed class CachedTenantTemplateCatalogue(
    TenantTemplateCatalogue inner,
    ICacheService<IRedisCacheType> cacheService,
    ITenantContextAccessor tenantContextAccessor) : ITenantTemplateCatalogue
{
    internal const string CacheKeySuffix = "TenantTemplateCatalogue";

    /// <inheritdoc />
    public async Task<IReadOnlyList<TemplateId>> GetTemplateIdsAsync(CancellationToken cancellationToken = default)
    {
        if (tenantContextAccessor.CurrentTenant is null)
            return await inner.GetTemplateIdsAsync(cancellationToken);

        var cacheKey = TenantCacheKeyHelper.CreateTenantScopedKey(tenantContextAccessor, CacheKeySuffix);

        var guids = await cacheService.GetOrAddAsync(
            cacheKey,
            async () =>
            {
                var ids = await inner.GetTemplateIdsAsync(cancellationToken);
                return ids.Select(id => id.Value).ToList();
            },
            nameof(CachedTenantTemplateCatalogue));

        return guids is null || guids.Count == 0
            ? Array.Empty<TemplateId>()
            : guids.Select(id => new TemplateId(id)).ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<bool> ContainsAsync(TemplateId templateId, CancellationToken cancellationToken = default)
    {
        var catalogue = await GetTemplateIdsAsync(cancellationToken);
        return catalogue.Any(t => t == templateId);
    }
}

/// <inheritdoc />
public sealed class TenantTemplateCatalogueCacheInvalidator(
    ICacheService<IRedisCacheType> cacheService,
    ITenantContextAccessor tenantContextAccessor) : ITenantTemplateCatalogueCacheInvalidator
{
    /// <inheritdoc />
    public void InvalidateForCurrentTenant()
    {
        if (tenantContextAccessor.CurrentTenant is null)
            return;

        var cacheKey = TenantCacheKeyHelper.CreateTenantScopedKey(
            tenantContextAccessor,
            CachedTenantTemplateCatalogue.CacheKeySuffix);
        cacheService.Remove(cacheKey);
    }
}
