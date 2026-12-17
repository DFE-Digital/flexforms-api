# Integrations

**Verified** unless marked otherwise.

## Azure Service Bus topics

Constants in CoreLibs `TopicNames`:

| Topic | Event | Publisher | Consumer |
|-------|-------|-----------|----------|
| `file-scanner-requests` | `ScanRequestedEvent` | API (`FileUploadedDomainEventHandler`) | `rsd-file-scanner-function` |
| `file-scanner-results` | `ScanResultEvent` | file-scanner-function | **API and Web** `ScanResultConsumer` |
| `flexforms-prism` | `ApplicationProjectionRequestedEvent`, `TemplateVersionPublishedEvent` | API outbox | Prism `ProjectionFunction` |
| `transfer-application-submitted` | `TransferApplicationSubmittedEvent` | `EventTriggerDispatcher` when tenant `EventTriggers` binds it ([`features/event-triggers.md`](features/event-triggers.md)) | External RSD consumers |

Subscriptions (**Verified**): the API consumes `file-scanner-results` on `{MassTransit:SubscriptionPrefix}-scan-result` (default `extapi-scan-result`, `ApplicationServiceCollectionExtensions`); Web uses `extweb-scan-result`; the scanner reads `file-scanner-requests` on `file-scanner-function-app`; Prism reads `flexforms-prism` on `prism-projector`. To add a consumer, follow the naming comment in `ApplicationServiceCollectionExtensions` and add a `cfg.SubscriptionEndpoint<TEvent>`.

Tenant is stamped on messages (`TenantAwareEventPublisher` / `TenantContextConsumeFilter`). Shared namespace for all tenants — isolation is headers/metadata, not a bus per tenant.

**Do not remove either ScanResult consumer.** API deletes infected files from storage/DB and updates metadata. Web handles session/UX blacklist and user-facing notifications. **Verified:** both classes exist.

Locally, `InstanceIdentifierHelper` prevents one developer’s consumer from stealing another’s messages (`MessageNotForThisInstanceException`).

### Ledger reads of Service Bus (**Verified**)

The Ledger's Service Bus panel (`Infrastructure/Services/LedgerMonitoring/ServiceBusQueueReader.cs`, `PlatformMessagingMonitor.cs`) makes management reads: topic and subscription runtime properties (active, dead-letter, scheduled counts) and each topic's size limit. It never sends, receives, completes or moves a message. The one message read is the SuperAdmin dead-letter viewer (`DeadLetterReader.cs`): it **peeks** (no lock, nothing removed) at most 25 of one monitored subscription's `$DeadLetterQueue`, and only a topic and subscription the panel already lists can be named. Bodies (1,500 characters) and properties (300) are shortened and scrubbed of e-mail addresses, bearer/JWT tokens and `sig=`-style URL parameters, and properties whose names look secret are replaced, before anything leaves the API. Peeking needs the **Listen** right (connection string) or **Azure Service Bus Data Receiver** (identity; Data Owner includes it). With `Ledger:Monitoring:ServiceBus:FullyQualifiedNamespace` it uses the Ledger's Azure credential (needs **Azure Service Bus Data Owner**, which management reads require); otherwise it reuses the host `ConnectionStrings:ServiceBus`, whose policy then needs the **Manage** right. Hourly published/delivered counts come from Azure Monitor (`IncomingMessages` / `OutgoingMessages` split by `EntityName`) when `ResourceId` is set (**Monitoring Reader**). A refused or failed read shows as the panel's state; it never fails the page or the bus.

## File storage

Azure File Share (or local disk in Development) via `GovUK.Dfe.CoreLibs.FileStorage`. ADR: `docs/adrs/20251125_use_azure_file_share.md`. Defender for Cloud does **not** scan File Share — that is why ClamAV exists.

Runtime overlays: `TenantAwareFileStorageService`. Host DI uses `GlobalConfiguration:FileStorage`; non-local **must** set this (no first-tenant fallback in deployed environments).

## ClamAV pipeline

API does **not** call ClamAV. Flow:

1. `UploadFileCommandHandler` stores the file.
2. `FileUploadedDomainEventHandler` builds a scan URI and publishes `ScanRequestedEvent`: Azure SAS via `IAzureSpecificOperations` for Provider Azure/Hybrid in deployed environments; `file://` under tenant `Local.BaseDirectory` for Provider Local, and for Hybrid on Development/Local hosts (no Azure Files mount on a laptop).
3. Scanner POSTs `/scan/async/url` to ClamAV API (Base64 URL).
4. `ScanResultConsumer` (API) updates file metadata, deletes infected files, notifies via Redis + SignalR.

Scan requests are **not** on the Prism always-outbox list. To make scan publishing transactional, add `ScanRequestedEvent` to the outbox allowlist (host or tenant `MassTransit:Outbox`); consumers must then tolerate duplicates or the topic must have duplicate detection (see `known-pitfalls.md` #16).

## SignalR

Hub: `/hubs/notifications` (`Api/Hubs/NotificationHub.cs`). Browser connects to the **API** host, not Web.

- Ticket: `HubAuthController` → `hubauth` cookie.
- Groups: tenant + user (see hub).
- Redis is **cache only**, not a SignalR backplane. Multi-replica in-process SignalR does not fan out. Production needs **Azure SignalR** (`Azure__SignalR__ConnectionString` / `ConnectionStrings:AzureSignalR`). Empty connection string → startup fails outside Development/Local/code generation unless `SignalR:AllowInProcess=true` (only for an environment that will never run more than one replica).
- Redis pub/sub channel `FlexForms:Api:TenantConfigurationChanged` (API replicas only) carries tenant configuration refreshes between replicas. Pub/sub channels are server-wide, not per logical database, so environments that share a Redis server receive each other's messages; that only causes extra refreshes, never wrong data. Web uses its own channels (`FlexForms:TenantConfigurationInvalidated`, `FlexForms:LocalCacheKeyRemoved`); the two apps do not listen to each other's. Web also caches templates and status labels in the shared Redis under `FlexForms:Cache:FormTemplate_*` / `CustomApplicationStatuses_*`; those keys do not collide with the API's tenant-prefixed `FlexForms:Cache:t:{tenantId}:*` keys.
- If Dev and Test share one Azure SignalR resource, set distinct `Azure__SignalR__ApplicationName` (e.g. `flexforms-dev` vs `flexforms-test`).

## Prism

See [`features/prism-projection.md`](features/prism-projection.md). Events are ids-only nudges. Prism re-reads `/v1/internal/prism` with `Prism.Read`. Reporting export policy is proxied via `ReportingExportController` → Prism control API (`PrismReportingExportPolicyService`).

The Ledger reads a tenant's export settings through the same `IReportingExportPolicyService` (GETs only) for its tenant panel (`PlatformTenantExportMonitor`, 4 calls at a time, cached 2 minutes per tenant), calls Prism's anonymous `GET api/health` (liveness and versions, no data) for the Services panel, and calls `GET api/control/status` (control-plane caller, same token or development key; per-tenant projection counts, latest source change and outdated projections, running and recent backfills; no application data) for the reporting freshness panel (`PlatformPrismMonitor`). The API compares Prism's counts with its own snapshot: a tenant with applications but nothing in reporting is critical, reporting an hour behind warns, a day behind is critical, and `ExcludedTenantIds` are shown as skipped. A Prism build without the endpoint answers 404, shown as "Unavailable".

## GOV.UK Notify

`GovUK.Dfe.CoreLibs.Email`. Tenant-aware wrapper `TenantAwareEmailService`. Template IDs in TenantConfig `EmailTemplates`. Placeholder mappings optional.

## Redis

Notifications store + hybrid cache. Keys must be tenant-prefixed (`TenantCacheKeyHelper` / `TenantPrefixedCacheKey`). Operations without tenant context should fail closed. Foreign `t:{otherTenant}:` prefixes must throw.

API cache `GetOrAddAsync` can fall back to SQL on Redis errors. Web session **must not** treat Redis errors as empty session (CoreLibs `SessionDistributedCacheAdapter`).

## SharePoint / Academies

**Verified:** no SharePoint package reference in this repo. CoreLibs `Academies` DTOs exist but FlexForms API does not consume an Academies API. Autocomplete of establishments is a **Web** concern (external HTTP).

## Tenant-operated functions

File validation Azure Functions are **not in this workspace**. Contract: HTTP callback to `IntegrationsController`. Identity from credential, never from body.

### Ledger reads of ClamAV, Microsoft Graph and TLS (**Verified**)

- **ClamAV:** the scanning panel (`PlatformScanningMonitor`) GETs the `clamav` service's configured `/healthz` and reads its optional `definitions` (rsd-clamav-api). Definitions over a day old warn, over three days are critical: freshclam can stop while scans still "work". Scan outcomes come from Application Insights traces written by both `ScanResultConsumer`s ("File is clean / infected / scan result unknown"), counted once per `FileId`; the infected list shows time, tenant and malware name, never the file name. The waiting count is the active messages on `file-scanner-requests`.
- **Microsoft Graph** (opt-in, `Ledger:Monitoring:Expiries:AppRegistrations=true`): `GET applications(appId='…')?$select=displayName,passwordCredentials,keyCredentials` for each distinct tenant `AzureAd:ClientId`. Returns only names, Entra's own secret hints and end dates. Needs the Graph **application** permission `Application.Read.All` (an Entra admin grants it); an app in another directory answers 404 and is listed as not checked.
- **TLS:** the expiry panel opens a TLS connection to port 443 of every https tenant frontend origin (plus `Ledger:Monitoring:Expiries:Hostnames`) and reads the certificate's dates and issuer. It sends no request.
