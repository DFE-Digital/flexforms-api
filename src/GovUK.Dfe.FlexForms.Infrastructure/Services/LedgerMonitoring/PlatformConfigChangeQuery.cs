using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Tenant setting changes across every tenant, newest first, from <c>TenantSettingAudits</c> in TenantConfig
/// (the same audit tenant admins see per tenant). One indexed read with a row cap; secret values are never stored there.
/// </summary>
public sealed class PlatformConfigChangeQuery(TenantConfigDbContext db) : IPlatformConfigChangeQuery
{
    public const int MaxTake = 500;

    public async Task<LedgerConfigChangesDto> ListAsync(
        Guid? tenantId,
        DateTime? fromUtc,
        DateTime? toUtc,
        int take,
        CancellationToken cancellationToken = default)
    {
        take = Math.Clamp(take, 1, MaxTake);

        var query = db.TenantSettingAudits.AsNoTracking();
        if (tenantId is { } id) query = query.Where(a => a.TenantId == id);
        if (fromUtc is { } from) query = query.Where(a => a.ChangedAtUtc >= from);
        if (toUtc is { } to) query = query.Where(a => a.ChangedAtUtc < to);

        var rows = await query
            .OrderByDescending(a => a.ChangedAtUtc)
            .ThenByDescending(a => a.Id)
            .Take(take + 1)
            .Select(a => new
            {
                a.Id,
                a.TenantId,
                TenantName = a.Tenant != null ? a.Tenant.Name : null,
                a.Category,
                a.Target,
                a.Action,
                a.ActorEmail,
                a.ChangedAtUtc,
                a.WasSecret,
                a.Details,
            })
            .ToListAsync(cancellationToken);

        var changes = rows.Take(take).Select(a => new LedgerConfigChangeDto(
                a.Id,
                a.TenantId,
                a.TenantName ?? a.TenantId.ToString(),
                a.Category,
                a.Target,
                a.Action,
                a.ActorEmail,
                new DateTimeOffset(DateTime.SpecifyKind(a.ChangedAtUtc, DateTimeKind.Utc)),
                a.WasSecret,
                a.Details))
            .ToList();

        return new LedgerConfigChangesDto(DateTimeOffset.UtcNow, changes, rows.Count > take);
    }
}
