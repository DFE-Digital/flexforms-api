using GovUK.Dfe.FlexForms.Infrastructure.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GovUK.Dfe.FlexForms.Infrastructure.Migrations;

/// <summary>
/// Direct user wildcard grants in <c>ea.Permissions</c> were previously stored with bare
/// <c>ResourceKey = 'Any'</c>, causing tenant-wide permissions granted in one tenant to apply in
/// every tenant the user belonged to.
/// <para>
/// Runtime evaluation now requires <c>{tenantId:D}:Any</c> and rejects bare <c>'Any'</c>. This
/// migration scopes existing bare <c>'Any'</c> rows automatically where the subject user has
/// membership rows in <b>only one tenant ever</b> (including inactive memberships) and that
/// membership is currently active (unambiguous). Rows belonging to users with memberships in
/// multiple tenants (active or inactive) or users/service accounts with no active membership are
/// intentionally left untouched — and ignored at runtime — so an administrator can review and
/// re-grant them per tenant rather than assigning a former tenant's wildcard grant to another tenant.
/// </para>
/// </summary>
[DbContext(typeof(ExternalApplicationsContext))]
[Migration("20261208120000_ScopeAnyPermissionsByTenant")]
public partial class ScopeAnyPermissionsByTenant : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ;WITH SingleTenantUsers AS (
                SELECT UserId, LOWER(MIN(CONVERT(nvarchar(36), TenantId))) AS TenantIdText
                FROM ea.TenantMemberships
                GROUP BY UserId
                HAVING COUNT(DISTINCT TenantId) = 1
                   AND MAX(CASE WHEN IsActive = 1 THEN 1 ELSE 0 END) = 1
            )
            INSERT INTO ea.Permissions (
                PermissionId,
                UserId,
                ApplicationId,
                ResourceKey,
                ResourceType,
                AccessType,
                GrantedOn,
                GrantedBy)
            SELECT
                NEWID(),
                p.UserId,
                p.ApplicationId,
                stu.TenantIdText + N':Any',
                p.ResourceType,
                p.AccessType,
                p.GrantedOn,
                p.GrantedBy
            FROM ea.Permissions p
            INNER JOIN SingleTenantUsers stu
                ON stu.UserId = p.UserId
            WHERE UPPER(p.ResourceKey) = N'ANY'
              AND NOT EXISTS (
                    SELECT 1
                    FROM ea.Permissions existing
                    WHERE existing.UserId = p.UserId
                      AND existing.ResourceType = p.ResourceType
                      AND existing.AccessType = p.AccessType
                      AND LOWER(existing.ResourceKey) = stu.TenantIdText + N':any');

            ;WITH SingleTenantUsers AS (
                SELECT UserId
                FROM ea.TenantMemberships
                GROUP BY UserId
                HAVING COUNT(DISTINCT TenantId) = 1
                   AND MAX(CASE WHEN IsActive = 1 THEN 1 ELSE 0 END) = 1
            )
            DELETE p
            FROM ea.Permissions p
            INNER JOIN SingleTenantUsers stu
                ON stu.UserId = p.UserId
            WHERE UPPER(p.ResourceKey) = N'ANY';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Data migration only. Unscoping {tenantId}:Any back to bare 'Any' would re-introduce
        // cross-tenant privilege escalation, so Down is intentionally a no-op.
    }
}
