# Platform SuperAdmin handoff from the Ledger

- **Status:** Accepted (2026-12-15)
- **Provenance:** **Verified** in `Application/PlatformHandoff/PlatformHandoff.cs`, `ExchangeTokenQueryHandler`, Web `Pages/PlatformHandoff.cshtml.cs` and `Services/PlatformHandoffSignInService.cs`.

## Context

Platform SuperAdmins (a small group of DfE staff) work across many tenants. Each tenant has its own hostname, cookie and IdP (DfE Sign-In, Entra or, outside Production, Test Authentication), so a SuperAdmin signed in to one tenant had to sign in again on every other one. The Ledger already lists every tenant. The product owner accepted that a SuperAdmin entering a tenant this way does not pass that tenant's own sign-in policy (for example its MFA), and asked for it in every environment, Production included.

## Decision

A single-use handoff code, issued by the API to a signed-in interactive SuperAdmin and redeemed on the target tenant's own host.

1. **Issue.** Ledger "Open admin" → Web `POST /ledger?handler=Handoff` (anti-forgery) → `POST v1/admin/platform/ledger/tenants/{tenantId}/handoff` (`TenantAdminUser` + `IsInteractivePlatformAdmin`). The API draws 32 random bytes, stores only their SHA-256 in Redis (`IAtomicCacheStore`) under the **target** tenant id, with the SuperAdmin's email and the target hostname (from `TenantHostnames`, never from the caller), for 60 s. The issue is written to `TenantAccessAudits` in the source tenant before the code is returned.
2. **Redirect.** Web sends the new tab to `https://{hostname}/platform-handoff?code=…`.
3. **Redeem.** Target Web → `POST v1/tokens/platform-handoff/redeem` (`ServiceCallers`, target tenant). The code is read and deleted in one Redis step (single use, also under races), the request host must match the stored hostname, and the user must still be a platform SuperAdmin **in the target tenant's EA database**. The API returns a handoff **assertion** and writes `PlatformHandoffRedeemed` to the target tenant's `TenantAccessAudits`.
4. **Session.** Target Web signs in a cookie session bound to the tenant (`tenant_id`), marked `ff_platform_handoff`, whose subject token is the assertion. `POST v1/tokens/exchange` recognises the assertion (`ffh1.` prefix), opens it with the API's Data Protection key ring (purpose `PlatformHandoffAssertion.v1`), checks tenant and expiry, skips the IdP validators and the OIDC audience check, and requires the user to still be a platform SuperAdmin. It mints the normal tenant JWT with the SuperAdmin role.

`PlatformHandoff:Enabled` (default true) switches all of it off, including live handed-off sessions at their next exchange. `CodeLifetimeSeconds` (60, clamped 15–300) and `SessionLifetimeMinutes` (480, clamped 5–480) tune it.

## Alternatives

- **The tenants' own IdP single sign-on.** No code, but only helps when tenants share an IdP, and not for Test Authentication.
- **A platform Entra app for SuperAdmins.** Entra-enforced MFA and no custom tokens, but every tenant hostname must be a redirect URI on that app (Entra allows no wildcards), and every tenant must accept that app.
- **Return the tenant API token from redemption.** Simpler, but it expires within the session and nothing could renew it without a subject token.
- **A JWT handoff assertion.** Would need a new signing secret. Data Protection already gives the API an encrypted, authenticated, rotated key ring shared by its replicas.

## Consequences

- The response bodies are string maps, so no CoreLibs Contracts release was needed. Api.Client gained `CreateLedgerTenantHandoffAsync` and `RedeemPlatformHandoffAsync`, and its `TokenManagementMiddleware` skips `/platform-handoff`.
- A handed-off session cannot refresh. It ends at the assertion's expiry, at Web's idle or absolute timeout, at sign-out, when the user stops being a platform SuperAdmin, or when handoff is switched off.
- A tenant on an isolated EA database needs the SuperAdmin's `Users` row (with the global admin role) in that database, as for a normal sign-in.
- The Ledger is no longer strictly read-only: "Open admin" writes an audit row in each tenant and a short-lived Redis entry.
