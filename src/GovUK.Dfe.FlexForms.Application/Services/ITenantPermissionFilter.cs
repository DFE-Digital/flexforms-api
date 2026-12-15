using GovUK.Dfe.FlexForms.Domain.Entities;

namespace GovUK.Dfe.FlexForms.Application.Services;

/// <summary>
/// Filters user-owned permission grants to those relevant to the current tenant.
/// </summary>
public interface ITenantPermissionFilter
{
    /// <summary>
    /// Returns only the permissions that belong to the current tenant catalogue.
    /// </summary>
    Task<IReadOnlyList<Permission>> FilterToCurrentTenantAsync(
        IEnumerable<Permission> permissions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the application's template belongs to the current tenant.
    /// </summary>
    Task<bool> ApplicationBelongsToCurrentTenantAsync(
        Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when an application whose template ownership was already projected belongs to the current tenant,
    /// avoiding a second database query against Applications.
    /// </summary>
    Task<bool> ApplicationBelongsToCurrentTenantAsync(
        Guid applicationId,
        Guid templateId,
        Guid? ownerTenantId,
        CancellationToken cancellationToken = default);
}
