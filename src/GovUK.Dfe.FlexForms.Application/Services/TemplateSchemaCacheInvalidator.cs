using GovUK.Dfe.CoreLibs.Caching.Interfaces;
using GovUK.Dfe.FlexForms.Application.Templates.Queries;
using GovUK.Dfe.FlexForms.Domain.Tenancy;

namespace GovUK.Dfe.FlexForms.Application.Services;

/// <summary>
/// Clears cached latest-template-schema payloads after a new version is published.
/// </summary>
public interface ITemplateSchemaCacheInvalidator
{
    /// <summary>
    /// Removes the shared latest-schema cache entry for the template in the current tenant.
    /// </summary>
    Task InvalidateForTemplateAsync(Guid templateId, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TemplateSchemaCacheInvalidator(
    ICacheService<IRedisCacheType> cacheService,
    ITenantContextAccessor tenantContextAccessor) : ITemplateSchemaCacheInvalidator
{
    /// <inheritdoc />
    public Task InvalidateForTemplateAsync(Guid templateId, CancellationToken cancellationToken = default)
    {
        if (templateId == Guid.Empty)
            return Task.CompletedTask;

        var cacheKey = GetLatestTemplateSchemaQueryHandler.BuildCacheKey(tenantContextAccessor, templateId);
        cacheService.Remove(cacheKey);
        return Task.CompletedTask;
    }
}
