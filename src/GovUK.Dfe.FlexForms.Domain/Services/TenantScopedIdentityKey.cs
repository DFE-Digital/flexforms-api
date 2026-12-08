using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Domain.Common;

namespace GovUK.Dfe.FlexForms.Domain.Services;

/// <summary>
/// Prefixes a per-user identity (email, client id, or tenant-wide <c>Any</c> sentinel) with a
/// tenant id so grants and notification storage keys stay isolated when the same user exists on
/// multiple tenants. Stored form is <c>{tenantId:D}:{identity}</c>.
/// </summary>
public static class TenantScopedIdentityKey
{
    public const char Separator = ':';

    public static string Combine(Guid tenantId, string identity)
    {
        var value = identity?.Trim() ?? string.Empty;
        if (TrySplit(value, out _, out var existingIdentity))
            value = existingIdentity;

        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Identity is required.", nameof(identity));

        return $"{tenantId:D}{Separator}{value}";
    }

    public static string CombineAny(Guid tenantId) =>
        Combine(tenantId, PermissionConstants.AnyResourceKey);

    public static bool IsAnyKey(string? resourceKey)
    {
        if (string.IsNullOrWhiteSpace(resourceKey))
            return false;

        if (string.Equals(resourceKey, PermissionConstants.AnyResourceKey, StringComparison.OrdinalIgnoreCase))
            return true;

        return TrySplit(resourceKey, out _, out var identity)
               && string.Equals(identity, PermissionConstants.AnyResourceKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True only when <paramref name="resourceKey"/> is a tenant-scoped <c>{tenantId}:Any</c> key
    /// belonging to <paramref name="tenantId"/>. Unscoped bare <c>"Any"</c> returns false so a
    /// tenant-wide grant can never cross into other tenants on a shared database.
    /// </summary>
    public static bool AnyBelongsToTenant(string? resourceKey, Guid tenantId)
    {
        return TrySplit(resourceKey, out var scopedTenantId, out var identity)
               && scopedTenantId == tenantId
               && string.Equals(identity, PermissionConstants.AnyResourceKey, StringComparison.OrdinalIgnoreCase);
    }

    public static bool TrySplit(string? resourceKey, out Guid tenantId, out string identity)
    {
        tenantId = default;
        identity = resourceKey ?? string.Empty;

        if (string.IsNullOrWhiteSpace(resourceKey))
            return false;

        var separator = resourceKey.IndexOf(Separator);
        if (separator != 36 || separator >= resourceKey.Length - 1)
            return false;

        if (!Guid.TryParse(resourceKey[..separator], out tenantId))
            return false;

        identity = resourceKey[(separator + 1)..];
        return !string.IsNullOrWhiteSpace(identity);
    }

    public static string ToClaimResourceKey(ResourceType resourceType, string resourceKey)
    {
        if (TrySplit(resourceKey, out _, out var identity)
            && (resourceType == ResourceType.Notifications
                || string.Equals(identity, PermissionConstants.AnyResourceKey, StringComparison.OrdinalIgnoreCase)))
        {
            return identity;
        }

        return resourceKey;
    }

    public static bool NotificationsBelongToTenant(string resourceKey, Guid tenantId)
    {
        if (TrySplit(resourceKey, out var scopedTenantId, out _))
            return scopedTenantId == tenantId;

        // Legacy unscoped email/client-id keys predate tenant prefixes. Dropping them
        // silently removed notification access for existing users (including lead applicants).
        return !string.IsNullOrWhiteSpace(resourceKey);
    }
}
