# Feature: Platform Ledger (SuperAdmin monitoring)

**Verified** against source on 2026-12-17.

## 1. Purpose

A cross-tenant view of the whole platform for SuperAdmins and service support: tenant counts, members and tenant admins, templates, application activity, file scans, configuration issues and EA database reachability, and on the Platform health tab Service Bus topics (with a read-only dead-letter viewer), linked services, tenant setting changes, exceptions, errors and sign-ins by tenant, file scanning, reporting freshness, expiry dates and versions. The tenant panel also shows the tenant's reporting (Prism) export settings. Web shows it at `/ledger` (see Web `.ai/features/admin-and-studio.md`). Its reads write nothing and publish no events, so they cannot affect Prism or tenant traffic. The monitoring reads (Service Bus management and dead-letter peeks, Azure Monitor, Application Insights, health URLs, Prism GETs, Graph, TLS handshakes) are read-only too. The one write is "Open admin" (platform handoff): an audit row in each tenant and a 60-second Redis entry.

## 2. Entry points

| Piece | File |
|---|---|
| Controller | `src/GovUK.Dfe.FlexForms.Api/Controllers/PlatformLedgerController.cs` (`v1/admin/platform/ledger`) |
| Queries + handlers | `src/GovUK.Dfe.FlexForms.Application/PlatformLedger/Queries/PlatformLedgerQueries.cs` |
| Checks, buckets, overview maths | `src/GovUK.Dfe.FlexForms.Application/PlatformLedger/LedgerAssessment.cs` |
| Cross-tenant reader (singleton) | `src/GovUK.Dfe.FlexForms.Infrastructure/Services/PlatformLedgerSnapshotSource.cs` (port `Domain/Services/IPlatformLedgerSnapshotSource.cs`) |
| DTOs | CoreLibs Contracts `ExternalApplications/Models/Response/PlatformLedgerDtos.cs` (2.0.8+), `PlatformLedgerMonitoringDtos.cs`, and the maintenance views in `PlatformLedgerMaintenanceDtos.cs` (2.0.10+) |
| Maintenance queries | `src/GovUK.Dfe.FlexForms.Application/PlatformLedger/Queries/PlatformMaintenanceQueries.cs` |
| Client | `IPlatformLedgerClient` (generated) + `PlatformLedgerClientJsonSettings.cs` (case-insensitive JSON, like the other clients) |

| Endpoint | Returns |
|---|---|
| GET `overview?range=24h\|7d\|30d&refresh=` | `LedgerOverviewDto`: platform totals, created/submitted series for the range and the previous window. Other ranges → 400 |
| GET `overview?from=yyyy-MM-dd&to=yyyy-MM-dd&refresh=` | Custom range of UTC days (both inclusive, at most 366, `to` not in the future; `range` is ignored and the response says `custom`). One point per day, compared with the same number of days before. Bad dates → 400 with the reason |
| GET `tenants?refresh=` | `LedgerTenantsDto`: one row per catalogue tenant with counts, a 14-day line, status and issues |
| GET `tenants/{tenantId}?refresh=` | `LedgerTenantDetailDto`: members by role, applications and files by status, templates (versions, open applications), checks. Unknown tenant → 404 |
| GET `health?refresh=` | `LedgerPlatformHealthDto`: environment, API version, the CoreLibs Contracts version the API was built with (`ContractsVersion`), config source, last catalogue refresh, and per database: reachability, latency, pending outbox and its oldest message, the newest applied migration and how many migrations this build has that the database lacks (`PendingMigrations`; every tenant database, isolated ones too, must be migrated) |
| GET `messaging?refresh=` | `LedgerMessagingDto`: each FlexForms topic (default the four CoreLibs `TopicNames`, or `Ledger:Monitoring:ServiceBus:Topics`) with its subscriptions' active and dead-letter counts, and 24 hourly published/delivered counts when Azure Monitor is set up. `Queues` and `Metrics` carry each source's state |
| GET `services?refresh=` | `LedgerServicesDto`: built-ins `api`, `web`, `prism`, `file-scanner`, `clamav`, `redis`, `service-bus`, plus extra `Ledger:Monitoring:Services`. Each gets a health check where it has one (health URL GET, Redis ping, Service Bus namespace read) and its last hour in Application Insights when its `RoleName` is set |
| GET `exceptions?range=1h\|24h\|7d&refresh=` | `LedgerExceptionsDto`: per configured Application Insights resource, a count per bucket, the top 20 problems and the latest 50 exceptions (message shortened to one line), each with a portal link. Other ranges → 400 |
| GET `config-changes?tenantId=&from=&to=&take=` | `LedgerConfigChangesDto`: `TenantSettingAudits` rows across tenants, newest first (category, target, action, who, when, whether secret; never values). `take` 1–500 (default 100), `from`/`to` UTC days inclusive, at most 366 days. Unknown tenant → 404 |
| GET `tenants/{tenantId}/reporting-export?refresh=` | `LedgerTenantExportDto`: the tenant's export default and, for each template in the snapshot (at most 50), the resolved default and its fields by status (allowed, allowed by default, denied, unclassified), from Prism. Unknown tenant → 404 |
| GET `messaging/dead-letters?topic=&subscription=&take=` | `LedgerDeadLettersDto`: peeks (never removes) the oldest `take` (1–25, default 10) dead-lettered messages of a subscription the Service Bus panel lists, with reason, error, delivery count, message type and tenant from the MassTransit envelope, properties and a scrubbed body preview (see `.ai/integrations.md`). Missing names or bad `take` → 400, a subscription the panel does not list → 404 |
| GET `prism?refresh=` | `LedgerPrismDto`: per tenant, applications in FlexForms against applications in reporting, minutes behind, outdated projections (older projector or contract), whether excluded; plus running and the last 10 finished backfills. From Prism `api/control/status` and the snapshot. Cached 2 minutes |
| GET `scanning?refresh=` | `LedgerScanningDto`: clean, infected and unknown scan results in the last 24 hours, the latest 20 infected uploads (time, tenant, malware; no file names), scan requests waiting, and ClamAV's virus definitions with an age status. Cached 2 minutes |
| GET `expiries?refresh=` | `LedgerExpiriesDto`: TLS certificates of every https tenant origin, the API's Data Protection key ring, and (opt-in) Entra client secrets and certificates, soonest first. Warn within `WarnDays` (30), critical within `FailDays` (7), expired or unreadable. A host that cannot be reached shows why ("Name not found in DNS.", "Connection refused.", "Did not answer in time.", "TLS handshake failed."; `PlatformExpiriesMonitor.ConnectFailure`) and is logged as one warning line without the exception, so an origin with no DNS does not fill the Exceptions view. Cached 30 minutes |
| GET `sign-ins?refresh=` | `LedgerSignInsDto`: token exchanges per tenant in 24 hours (401/403 refused, 5xx failed) from request telemetry, and Test Auth locks (count per tenant, latest 20 with masked e-mails) |
| GET `tenant-errors?range=1h\|24h\|7d&refresh=` | `LedgerTenantErrorsDto`: per tenant requests, failures and rate, p95, exceptions and GOV.UK Notify failures (failed dependencies to `notifications.service.gov.uk`), the 10 slowest operations, and requests with no tenant. Other ranges → 400 |
| GET `monitoring-targets` | `LedgerMonitoringTargetsDto`: the configured Application Insights resources (name, ARM id; the first is the API's), the Service Bus namespace's ARM id, each service's App Insights role name, the watched topics and the portal base address. Ids only: health URLs (which can carry function keys) are never included. Web's optional Azure sign-in uses it to run the same reads in the browser as the signed-in SuperAdmin (flexforms-web `docs/Ledger-Azure-Sign-In.md`) |
| POST `tenants/{tenantId}/handoff` | String map `code`, `hostname`, `expiresAtUtc`: a single-use code that signs the calling SuperAdmin in to that tenant's site ("Open admin" on the Ledger). Audited. No hostname → 400, unknown tenant → 404. See `.ai/decisions/platform-superadmin-handoff.md` and `Application/PlatformHandoff/PlatformHandoff.cs` |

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

## 4a. Platform health tab (monitoring sources)

Code: `Infrastructure/Services/LedgerMonitoring/` (ports `Domain/Services/IPlatformMonitoring.cs`, queries `Application/PlatformLedger/Queries/PlatformMonitoringQueries.cs`).

- Every monitor is a singleton with its own per-replica cache (`LedgerResultCache`: 60 s, `refresh=true` accepts 10 s; export settings 2 minutes). Concurrent callers share one read, and a caller that goes away does not cancel it.
- Each source reports `Ok`, `NotConfigured`, `Forbidden` or `Unavailable` in a `LedgerSourceStateDto` with a reason a SuperAdmin can act on. A source never fails the response; details go to the log (Warning) only.
- Outside calls time out after `Ledger:Monitoring:TimeoutSeconds` (10). Health checks do not follow redirects (named client `LedgerHealthProbes`), and their URLs come only from configuration. Logs name the service key, not the URL, because a URL may carry a function key.
- Application Insights is read with fixed KQL over REST (`AzureMonitorReader`, `api.loganalytics.io/v1{resourceId}/query`, resource-centric so the classic `exceptions` / `requests` tables apply). No request value reaches a query; the time window is the API's `timespan`. Tenant names come from `customDimensions.TenantId` (set by `TenantResolutionMiddleware`'s logging scope), so exceptions without a tenant scope have none.
- Azure Monitor metrics: `management.azure.com{resourceId}/providers/Microsoft.Insights/metrics` (api-version 2023-10-01), `IncomingMessages` and `OutgoingMessages`, `PT1H`, split by `EntityName`. A subscription-level entity (`topic/subscriptions/name`) counts towards its topic.
- Portal links: exception details use the Application Insights `DetailsV2Blade` with the `itemId`; problem groups open a Logs query (gzip + base64 of the KQL). **Unverified** in a real portal at the time of writing; the URL shapes are in `LedgerMonitoringAssessment`.
- Statuses: a subscription warns above `ActiveWarnThreshold` (100) active messages or with any dead letters, and is critical above `ActiveFailThreshold` (1000). A subscription nothing has read for `AbandonedAfterDays` (30; one never read counts once it holds messages) is flagged `Abandoned` and capped at warn: its backlog is a leftover to delete, not an outage. A topic warns at `TopicSizeWarnPercent` (70) of its size limit and is critical at `TopicSizeFailPercent` (90): a full topic refuses new messages. A missing topic is critical; a topic with no subscriptions warns. A service warns when its health check takes over 3 s or when 5+ failed requests are over 5% of its last hour.
- Config changes read `TenantSettingAudits` in TenantConfig with a row cap. The cross-tenant order is not covered by the `(TenantId, ChangedAtUtc)` index; the table is small (SuperAdmin setting changes), so this is fine until it is not.

- Per-tenant request telemetry: `RequestTelemetryEnrichmentMiddleware` adds a `TenantId` custom dimension to the request once the tenant is resolved. The errors-by-tenant and sign-in panels group by it; requests from before that build, or before tenant resolution, are counted as untagged. They read the **first** configured Application Insights resource, so list the API's first.
- The maintenance monitors (`DeadLetterReader`, `PlatformPrismMonitor`, `PlatformScanningMonitor`, `PlatformExpiriesMonitor`, `PlatformTenantTelemetryMonitor`) follow the same rules: singletons, per-replica cache, a state per source, never a failed response.
- User-scoped reads: with Web's Azure sign-in, the browser re-runs the Application Insights and Azure Monitor reads as the signed-in person and replaces those parts of the API's answers (`wwwroot/js/ledger/ledger-azure.js`). Its queries copy `TelemetryQuery`, the exceptions queries, `ErrorsQuery`, `SlowQuery`, `SignInQuery`, `OutcomeQuery`, `InfectedQuery` and the metrics call, plus their thresholds: **change both together**. The API's own identity path is **off by default** (`UseApiIdentity = false`, **Verified** 2026-12-18 in `AzureMonitorReader.SendAsync`): the API then makes no Application Insights or Azure Monitor call, gets no token, and logs nothing for those reads; each such source comes back `NotConfigured` with "Not read by the API. Sign in to Azure…" (`LedgerSourceException.IsOff`, which the monitors check before logging). Before this switch, an identity without Monitoring Reader produced a `LedgerSourceException` warning per resource per read, which flooded the Exceptions view with the Ledger's own failures.
- Versions: Web builds the versions panel itself from `health` (API and its Contracts version) and `services` (each health check's `version`), next to its own Web, Api.Client and Contracts versions, and flags Contracts that differ.

Configuration (`Ledger:Monitoring`, all optional, ids and URLs only, never keys):

| Key | Used for | Role the API's identity needs |
|---|---|---|
| `UseApiIdentity` | Default **false**. Whether the API reads Application Insights and Azure Monitor itself. Leave off when SuperAdmins use Web's Azure sign-in; turn on only once the identity has Monitoring Reader | - |
| `ManagedIdentityClientId` | Credential for the API's Azure reads (default chain when unset): Azure Monitor when `UseApiIdentity` is on, Service Bus when `ServiceBus:FullyQualifiedNamespace` is set | - |
| `ServiceBus:FullyQualifiedNamespace` | Queue depths with the identity (else `ConnectionStrings:ServiceBus`, which then needs Manage) | Azure Service Bus Data Owner on the namespace |
| `ServiceBus:ResourceId`, `Topics`, `ActiveWarnThreshold`, `ActiveFailThreshold` | Hourly throughput; topic list; thresholds | Monitoring Reader on the namespace |
| `ServiceBus:AbandonedAfterDays`, `TopicSizeWarnPercent`, `TopicSizeFailPercent`, `DeadLetterPeekLimit` | Abandoned flag (0 turns it off), topic fullness, most messages one peek returns (25) | Peeking: Listen, or Azure Service Bus Data Receiver |
| `Expiries:Hostnames`, `WarnDays`, `FailDays` | Extra TLS hostnames besides tenant origins; thresholds | - |
| `Expiries:AppRegistrations` (default false) | Entra client secret and certificate expiry | Graph application permission Application.Read.All |
| `ApplicationInsights[]` (`Name`, `ResourceId`) | Exceptions and each service's last hour | Monitoring Reader (or Reader) on each component |
| `Services[]` (`Key`, `Name`, `Description`, `Url`, `RoleName`, `Enabled`) | Health URL and App Insights role per service; a built-in key changes that built-in, `Enabled=false` hides it | - |
| `PortalBaseUrl`, `CacheSeconds`, `TimeoutSeconds` | Links, cache, timeouts | - |

Prism's health URL defaults to `Prism:ControlApi:BaseUrl` + `api/health` (anonymous, flexforms-prism `HealthApi`). The file scanner's `Url` is its Function App + `/api/health` (anonymous, rsd-file-scanner-function `HealthApi`) and ClamAV's is its API + `/healthz` (anonymous); both return `status` and the service's build `version`, which the tile shows, and neither calls its own dependencies. The tenant export block needs `Prism:ControlApi` as the tenant admin page does.

## 5. Checks (`LedgerAssessment.Checks`)

`database`, `hostname`, `auth-scheme`, `azuread` (pitfall: AzureAd needs TenantId/Issuer and ClientId/Audience), `token-refresh` (Web `TokenRefresh:TokenEndpoint` blank crashes Web; missing falls back to `DfESignIn:Authority`), and when data is available `tenant-admin`, `live-template`, `file-scans` (Pending over 30 minutes). Fail sorts before Warn. Secret values are never read into the snapshot.

## 6. Tests

- `Application.Tests/PlatformLedger/LedgerAssessmentTests.cs` (checks, buckets, overview sums).
- `Api.Tests.Integration/Controllers/PlatformLedgerControllerTests.cs` (403 for tenant Admin, seeded counts, ranges, 404, health without server names).
- `Application.Tests/PlatformLedger/LedgerMonitoringTests.cs` (statuses, hourly series, portal links, cache single-flight, REST parsing and failure states, each monitor's not-configured and partial-failure paths, service definitions and probes, export summary) and `LedgerMonitoringQueryTests.cs` (SuperAdmin gate, range and date validation, config-change query order and filters).
- `Application.Tests/PlatformLedger/LedgerMaintenanceTests.cs` (abandoned subscriptions, topic fullness, scrubbing and envelope mapping of dead letters, the dead-letter allow-list, reporting lag, definition age, expiry thresholds and secret hints, TLS hostnames, masked e-mails, per-tenant rates, SuperAdmin gate and range validation). The six endpoints have permission-matrix and handler-case rows.
- `Application.Tests/PlatformHandoff/PlatformHandoffTests.cs` (issue, single use, expiry, wrong host or tenant, not SuperAdmin, kill switch, assertion tampering). The permission matrix records the handoff endpoint's SuperAdmin answer as 400 because matrix tenant A has no hostname. There is no HTTP test of the whole issue → redeem → exchange chain: the integration factory has no in-memory `IAtomicCacheStore` or hostname rows.
