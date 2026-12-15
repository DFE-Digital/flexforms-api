# Feature: Platform Ledger (SuperAdmin monitoring)

**Verified** against source on 2026-12-15.

## 1. Purpose

A read-only, cross-tenant view of the whole platform for SuperAdmins and service support: tenant counts, members and tenant admins, templates, application activity, file scans, configuration issues and EA database reachability. Web shows it at `/ledger` (see Web `.ai/features/admin-and-studio.md`). It writes nothing and publishes no events, so it cannot affect Prism or tenant traffic.

## 2. Entry points

| Piece | File |
|---|---|
| Controller | `src/GovUK.Dfe.FlexForms.Api/Controllers/PlatformLedgerController.cs` (`v1/admin/platform/ledger`) |
| Queries + handlers | `src/GovUK.Dfe.FlexForms.Application/PlatformLedger/Queries/PlatformLedgerQueries.cs` |
| Checks, buckets, overview maths | `src/GovUK.Dfe.FlexForms.Application/PlatformLedger/LedgerAssessment.cs` |
| Cross-tenant reader (singleton) | `src/GovUK.Dfe.FlexForms.Infrastructure/Services/PlatformLedgerSnapshotSource.cs` (port `Domain/Services/IPlatformLedgerSnapshotSource.cs`) |
| DTOs | CoreLibs Contracts `ExternalApplications/Models/Response/PlatformLedgerDtos.cs` (2.0.8+) |
| Client | `IPlatformLedgerClient` (generated) + `PlatformLedgerClientJsonSettings.cs` (case-insensitive JSON, like the other clients) |

| Endpoint | Returns |
|---|---|
| GET `overview?range=24h\|7d\|30d&refresh=` | `LedgerOverviewDto`: platform totals, created/submitted series for the range and the previous window. Other ranges → 400 |
| GET `overview?from=yyyy-MM-dd&to=yyyy-MM-dd&refresh=` | Custom range of UTC days (both inclusive, at most 366, `to` not in the future; `range` is ignored and the response says `custom`). One point per day, compared with the same number of days before. Bad dates → 400 with the reason |
| GET `tenants?refresh=` | `LedgerTenantsDto`: one row per catalogue tenant with counts, a 14-day line, status and issues |
| GET `tenants/{tenantId}?refresh=` | `LedgerTenantDetailDto`: members by role, applications and files by status, templates (versions, open applications), checks. Unknown tenant → 404 |
| GET `health?refresh=` | `LedgerPlatformHealthDto`: environment, API version, config source, last catalogue refresh, per-database reachability, latency and pending outbox |

## 3. Access

- Policy `TenantAdminUser` on every action, plus `IsInteractivePlatformAdmin()` in each handler (same as `GetPlatformTenants`). A tenant Admin gets 403. Pinned in `ExpectedSecurity.json`, `PermissionMatrix.cs` and `HandlerCases.cs`.
- The caller still needs a token for the tenant host they are on; the data covers every tenant.

## 4. How data is gathered

- `PlatformLedgerSnapshotSource` builds one snapshot for all tenants, caches it (60 s; `refresh=true` accepts a snapshot up to 10 s old) and is **single-flight**: concurrent callers share one build, and a cancelled request does not cancel the build.
- Tenants are grouped by their `DefaultConnection` (tenants with none share the host database). Each database is read in its own DI scope with `ITenantContextAccessor.CurrentTenant` set to one of its tenants (the `TenantScopedServiceProvider` pattern), at most 4 databases in parallel, 20 s timeout each.
- Each database gets about a dozen `AsNoTracking` grouped aggregate queries (counts by tenant; day buckets for 60 days, hour buckets for 48 hours). No rows are loaded. The SQL Server translation was checked with `ToQueryString()`.
- Applications belong to a tenant through `TemplateVersion.Template.TenantId`; legacy templates without a `TenantId` are not counted. "Submitted at" is `LastModifiedOn` of a Submitted application. `File.IsDeleted` is not mapped (EF `Ignore`), so it cannot be used in queries.
- Custom ranges cannot use the snapshot (it holds only 60 days), so `GetActivityAsync` reads two grouped daily counts per database for the range plus the window before it. Results are cached per range for 5 minutes (`refresh=true`: 10 s), at most 16 ranges per replica, one read per range at a time, and every range read shares one throttle of 4 database connections. Totals (members, admins, templates) still come from the snapshot. A database that fails puts its tenants in `UnavailableTenants`.
- A failed or slow database marks its tenants `DataAvailable = false` with a generic reason ("Could not connect", "Timed out", "Query failed"). Details go to the log only: never return server names or connection strings.

## 5. Checks (`LedgerAssessment.Checks`)

`database`, `hostname`, `auth-scheme`, `azuread` (pitfall: AzureAd needs TenantId/Issuer and ClientId/Audience), `token-refresh` (Web `TokenRefresh:TokenEndpoint` blank crashes Web; missing falls back to `DfESignIn:Authority`), and when data is available `tenant-admin`, `live-template`, `file-scans` (Pending over 30 minutes). Fail sorts before Warn. Secret values are never read into the snapshot.

## 6. Tests

- `Application.Tests/PlatformLedger/LedgerAssessmentTests.cs` (checks, buckets, overview sums).
- `Api.Tests.Integration/Controllers/PlatformLedgerControllerTests.cs` (403 for tenant Admin, seeded counts, ranges, 404, health without server names).
