# Business rules and invariants

**Verified** unless marked otherwise.

## Multi-tenancy

- Resolve tenant from `X-Tenant-ID`, else `Origin` → `TenantFrontendOrigins`. Hostname resolve is a dedicated endpoint for Web bootstrap (`GET /v1/tenant-config/resolve`).
- JWT claim `tenant_id` must match the resolved tenant (`TenantAuthenticationRules.EnforceTenantConsistencyAsync`). Cross-tenant tokens are rejected. **Historical:** an LSRP admin token cannot mutate Transfers settings even with a foreign `X-Tenant-ID`.
- Templates belong to a tenant via `Template.TenantId` and/or HostMappings. Catalogue: `TenantTemplateCatalogue`. HostMappings must not list another tenant’s template GUID on a shared EA database.
- New tenant is created from the minimum settings plus optional copied categories (`NewTenantSettingsRequirements`), by an interactive SuperAdmin starting from their own tenant. Other categories are rejected; the tenant is rejected if the minimum is incomplete or a copied template mapping is not claimable by the new tenant. See [`features/tenant-admin.md`](features/tenant-admin.md#minimum-settings-to-run-a-tenant-verified).

## Roles

| Role | Scope | Rule |
|------|-------|------|
| SuperAdmin | Platform | `Users.RoleId` = `RoleConstants.AdminRoleId` (`B32B38CA-B90B-4DBF-A788-B4280F0641EF`). Not tenant-assignable. |
| Admin | Tenant | Tenant-scoped `Roles` row + `TenantMembership`. **Never** assign the global Admin GUID as tenant Admin, and never copy a tenant-scoped Admin role ID into global `Users.RoleId` (it stays `RoleConstants.UserRoleId`). Assigning the tenant `Admin` role requires an interactive SuperAdmin (`AssignUserRoleCommandHandler` returns 403 for Tenant Admins). |
| User | Tenant | Default self-registration membership. |
| Custom | Tenant | Named roles + `RolePermissions`. |
| Caseworker | Legacy | Not assignable; name may persist in tests/docs. |

Self-registration template access (`SelfRegistrationAccessRules` / `SelfRegistrationTemplateAccessService`):

- 0 live templates → none
- 1 live template → that template
- Many live templates → none unless `SelfRegistration:DefaultTemplateId` (legacy key `ExternalApplicationsApiClient:DefaultTemplateId`) is a live form

## Permissions

Claim format: `{ResourceType}:{ResourceKey}:{AccessType}` e.g. `Template:Any:Manage`, `Template:{guid}:Read`.

User-level tenant-wide `"Any"` grants are persisted in `Permissions.ResourceKey` as `{tenantId:D}:Any` (`TenantScopedIdentityKey.CombineAny`) and projected back to `"Any"` on JWT claims and DTOs (`ToClaimResourceKey`). `TenantPermissionFilter` only honours `{tenantId:D}:Any` for the current tenant; bare `"Any"` rows match no tenant.

Merged from `RolePermissions` + user `Permissions` (`UserPermissionClaimProvider`). Evaluated by `PermissionClaimEvaluator` / policy handlers.

`CanWriteApplicationFiles` is **not** sufficient for the file-validation callback. That requires `FileValidation:Any:Write` (or template-scoped) and typically `IsServicePrincipal: true` on the API-key provider. Interactive Admin/SuperAdmin callers get **403** on the callback.

## Templates

- New templates start **not live** (`Template.SetLive`).
- Starting an application on a non-live template is allowed for Admins and for users with `Template:{id}:Manage` or `Template:Any:Manage` (preview). Everyone else gets 403 "Template is not live" (`CreateApplicationCommandHandler`). The caller still needs Template Write.
- Saving a version does **not** change in-flight applications. Applicants stay on the version they started; new apps use the latest live version.
- Once a template is in use, new versions must declare removed/renamed fields (`retiredFields` / `semanticKey`). This is the Prism reporting contract. Recycling `field_id`s breaks historical joins.
- Custom application statuses are **display labels** mapped onto the existing `ApplicationStatus` enum. They do not add transitions. Saving one needs Template Manage (policy `CanCreateTemplate`) **and** Admin or a Template Read/Write grant on that template.

## Submit

- Single submit (`Application.Submit` throws if already submitted or `Deleted`).
- Post-submit immutability: once `Submitted`, non-admins cannot add responses, upload/delete files, or add/remove contributors (409 Conflict). Same-tenant Admins and SuperAdmins may still edit `Submitted` and `Deleted` applications (preserving their status).
- Deleted applications: cannot be submitted (`Application.Submit` throws), and non-admins cannot mutate or view them (404 Not Found / excluded from listings, preview, files, contributors, and file-validation gate).
- File-validation gate (`ApplicationFileValidationPolicy`): `Off` | `FailOnInvalid` | `RequirePassed`.
- Choose `RequirePassed` only when the tenant validation function runs with availability matching FlexForms, because pending files block submit. Prefer `FailOnInvalid` otherwise.
- Infected files are deleted before they can remain on a submitted application.

## Files vs tenant validation

| Path | Owner | Failure behaviour |
|------|-------|-------------------|
| ClamAV virus scan | Platform (Service Bus) | File deleted |
| Tenant Excel/schema callback | Tenant function → `POST /v1/integrations/files/{id}/validation-result` | File kept, status `Failed`; may block submit |

Do **not** let tenant functions publish onto FlexForms Service Bus.

## Email

- GOV.UK Notify template IDs live in tenant `EmailTemplates`, not in form JSON.
- Invalid Notify UUIDs fail at Notify (HTTP 400), not at settings save, unless validators have been added since. Prefer validating GUID format on upsert.
- Optional `EmailPlaceholderMappings` map form answers into Notify personalisation (`EmailPersonalisationBuilder`).
- Submit emails are best-effort relative to the OLTP commit (domain event after save). Prism projection is the guaranteed path.

## Secrets

- Secret categories encrypted with Data Protection purpose `TenantSettings.v1`.
- List/validate replace secret leaves with `__REDACTED__`. Upsert restores sentinel leaves from stored values.
- SuperAdmin plaintext: Dev/Test/Local only (`TenantSettingSecretPlaintextGate`). Production SuperAdmin uses audited `POST .../settings/reveal`.
- UI masking in Web is **not** access control.

## SuperAdmin-only setting categories

Cannot be upserted, deleted or validated by Tenant Admins: `ConnectionStrings`, `ApplicationTemplates`, `Template`, `FileStorage`, `Email`, `ApplicationInsights` (see README + `SuperAdminOnlyTenantSettingCategories`; pinned by `TenantAdminControllerSettingsTests`).
