# Security

**Verified** in `Api/Security/AuthorizationExtensions.cs`, `Api/Security/TenantAuthenticationRules.cs`, `Application/Users/Queries/ExchangeTokenQueryHandler.cs`, and [`README.md`](../README.md).

## Authentication schemes

| Scheme | Use |
|--------|-----|
| `CompositeScheme` | Default dispatcher |
| `TenantBearer` | User JWT (per-tenant `TokenSettings` HS256) + Entra service tokens |
| `ApiKey` | `X-Api-Key` hashed with `TenantApiKeyHasher` against `AuthProviders` |
| `Mtls` | Client cert thumbprint |
| `PlatformBearer` | Platform Entra app (`Platform:AzureAd`) — host-config, tenant-config consume, Prism |
| `HubCookie` | Short-lived cookie for SignalR. `CompositeScheme` forwards every `/hubs/*` request here, so hub traffic never runs `TenantBearer` |

Internal Prism endpoints (`InternalPrismController`) require **platform** app role **`Prism.Read`** (`PlatformPrismRead`). User JWTs, API keys, and tenant Entra tokens are rejected. **Historical:** putting `Prism.Read` on a tenant API app instead of the platform app causes 403.

## Token exchange

`POST /v1/tokens/exchange` (policy `ServiceCallers`):

1. Caller presents machine credential + subject IdP token (DfE Sign-In / Entra SSO / test / internal).
2. `IExternalIdentityValidator.ValidateIdTokenAsync` (CoreLibs). Production **hard-blocks** Test Authentication (`TestAuthenticationEnvironmentGate`).
3. Find or create `User`, ensure `TenantMembership`.
4. Issue tenant-scoped user JWT with role + permission claims.

Web’s Api.Client uses this on every user session (`RequestTokenExchange`).

Api.Client `Security/` is counted in coverage (no `[ExcludeFromCodeCoverage]`) and tested in `Api.Tests/ApiClient/Security` (**Verified**):

- `TokenExchangeHandler`: a valid OBO token is sent as is; otherwise the IdP token is exchanged and stored. A 403 "not a member of tenant" or 404 "user not found" exchange becomes a 403 `Exchange-403-NoTenantMembership` without forcing a logout; any other failure forces a logout and answers 401 `Exchange-401`. A client abort is rethrown as a cancellation. Inside `AuthenticationContext.UseServiceToServiceAuthScope()` the Azure token is used instead.
- `CachedInternalUserTokenStore` and `DistributedCacheManager`: OBO tokens, logout flags and last-activity times are keyed by tenant and user (never `appid`/`azp`), so the same user in another tenant gets nothing. A token within 5 minutes of expiry is dropped. No `TenantId` setting means no shared cache.
- `TokenStateManager` and `TokenManagementMiddleware`: forced logout (401 JSON for API calls, sign-out and redirect for pages), refresh after 5 minutes' inactivity, and the scheme-to-strategy fallbacks.
- `UserAutoRegistrationHandler`: a token exchange failing for a missing user or membership registers once (education or Entra issuer only, Azure token, tenant header) and retries; everything else passes through.
- `HeaderForwardingHandler`: `X-Tenant-ID` is always the configured tenant, replacing any incoming value; a correlation id is always sent.
- `TokenAcquisitionService` is covered only for its settings checks; the managed identity and MSAL calls need Azure.

### Platform handoff (SuperAdmin, from the Ledger)

A platform SuperAdmin can open another tenant's site from the Ledger without that tenant's own sign-in (`.ai/decisions/platform-superadmin-handoff.md`). Rules:

- Codes are issued only to an interactive platform SuperAdmin (`POST v1/admin/platform/ledger/tenants/{tenantId}/handoff`), are 256-bit random, held only as a SHA-256 under the target tenant id, single use (atomic read-and-delete), valid for 60 s, and bound to the SuperAdmin's email and the target hostname from `TenantHostnames`. Never log a code.
- Redemption (`POST v1/tokens/platform-handoff/redeem`, `ServiceCallers`) re-checks the hostname and that the user is a platform SuperAdmin in the target tenant's database.
- Issue and redemption are audited in `TenantAccessAudits` (`PlatformHandoffIssued` in the source tenant, `PlatformHandoffRedeemed` in the target) and logged at Warning.
- The handoff assertion is protected with the API Data Protection ring under purpose `PlatformHandoffAssertion.v1`; only this API can read it. It is bound to one tenant, expires (default 8 hours), and is honoured only while the user is still a platform SuperAdmin and `PlatformHandoff:Enabled` is true. Do not reuse that purpose for anything else, and never show or log an assertion.

Changes to who may exchange (memberships, SuperAdmin elevation, Test Auth) must be tested against every IdP path, including Test Auth, before merging.

Issuer mismatches: CoreLibs may try multiple OIDC providers; wrong-provider attempts log IDX errors even when auth later succeeds. Treat log volume as noise unless the request actually fails.

## Test authentication / OTP

- Signing key must be ≥16 bytes (32+ recommended). Short keys throw `SymmetricSecurityKey` size errors.
- OTP generate/verify is **API-owned** (Redis TTL + Notify). Web mints the test JWT after verify. Cooldown, attempt count and consumption go through `IAtomicCacheStore`; never move them back to read-then-write. Each password has its own id and attempt counter, and is consumed or invalidated only by compare-and-delete against the entry the request read (`.ai/known-pitfalls.md` item 35).
- A category must live under `Shared` **or** under app targets (`Api`/`Web`), never both. Writes that would overlap are rejected (`Domain/Tenancy/TenantSettingTargetOverlap.cs`, used by `UpsertTenantSettingCommandHandler`, `TenantSettingsWriterService`, `TenantCreatorService`, `TenantConfigurationPromotionService`). Rows that already overlap (older data, direct SQL) behave differently per reader: the API catalogue refresh fails, and `TenantSettingsReader` (`/v1/tenant-config`, effective config, health) orders by Target name, so `Web` overrides `Shared` but `Shared` overrides `Api`. Editing only one of two overlapping rows can leave the other in control (**Verified**).
- OTP endpoints must remain behind `ServiceCallers` + environment gate. Fail closed in Production.

### Authenticator app (TOTP) alternative

**Verified** in `Application/Security/TestAuthAuthenticatorService.cs`, `Infrastructure/Services/TestAuthAuthenticatorStore.cs`, `TokensController`, `UsersController`.

A user who has enrolled an authenticator app for their email **in this tenant** can sign in with its code instead of the emailed password. The emailed password always stays available.

| Endpoint | Auth | Purpose |
|----------|------|---------|
| `POST /v1/tokens/test-auth-authenticator/verify` | `ServiceCallers` + environment gate | Login check (`VerifyTestAuthAuthenticatorCodeRequest` → `VerifyTestAuthPasswordResponse`) |
| `GET /v1/me/test-auth-authenticator` | User JWT (`[Authorize]`) | Enrolment status |
| `POST /v1/me/test-auth-authenticator/setup` | User JWT, `[RateLimit(10, 60)]` | New secret held as a pending enrolment in Redis for 10 minutes; returns key + `otpauth://` URI |
| `POST /v1/me/test-auth-authenticator/setup/confirm` | User JWT, `[RateLimit(10, 60)]` | Saves the pending secret when the code matches |
| `DELETE /v1/me/test-auth-authenticator` | User JWT | Removes the caller's enrolment |

- Enrolment endpoints take the email **only from an interactive user's JWT** (`TestAuthAuthenticatorCaller` → `PermissionClaimEvaluator.GetInteractiveUserEmail`), never from the request, and apply the same environment gate + `TestAuthentication:Enabled` check. Never add an email parameter to them. Service principals (`is_service=true`, `idtyp=app`) are refused even when mapped to an email, and the email must be in `email` / `ClaimTypes.Email` (not `upn` or `preferred_username`).
- Enrolments live in `tenantconfig.TestAuthAuthenticators` (unique per `TenantId` + normalised email). Secrets, including the pending one in Redis, are encrypted with Data Protection purpose `TestAuthAuthenticator.v1` (`DataProtectionTestAuthAuthenticatorSecretProtector`). An undecryptable secret is treated as not enrolled; the user signs in by email and enrols again.
- TOTP: SHA1, 6 digits, 30 second step, ±1 step drift (Otp.NET). Starting setup again does not disable the current enrolment until a new code is confirmed.
- Saving an enrolment is a compare-and-swap. Each row records the `SetupId` of the setup that produced it (an EF concurrency token, so updates and deletes are `WHERE SetupId = value read`), and each pending setup records the `SetupId` it replaces (`ReplacesSetupId`, null when there was none). Confirm only saves while that is still current, so a delayed confirmation cannot overwrite a newer enrolment or recreate a removed one; it returns false instead. Never go back to an unconditional upsert.
- Removing an authenticator keeps the row as a tombstone (`RemovedAtUtc` set, secret wiped, new `SetupId`) instead of deleting it. A deleted row would look like "never enrolled", so a first-time setup that began before an enrol-then-remove could insert its older secret. Lookups ignore tombstones; a new setup expects the tombstone's `SetupId` and revives the row. Remove always advances the generation, creating a tombstone even when nothing was enrolled, so a first-time setup being confirmed cannot enrol after the user asked to remove.
- The login check counts every attempt before comparing, including for emails with no enrolment, so the response does not reveal who has enrolled. After 5 attempts without success the email is temporarily locked out of authenticator sign-in (email OTP still works). The 15 minute window starts at the **first** counted attempt (TTL set only when the counter is created), so the wait after the fifth failure is between 0 and 15 minutes. `VerifyAsync` returns `TestAuthSignInResult`: on the fifth failure and on every refused attempt it reports `TestAuthLockout.Temporary` with the time left from the key's TTL (`IAtomicCacheStore.GetTimeToLiveAsync`), which Web shows to the user (`VerifyTestAuthPasswordResponse.IsLockedOut` + `RetryAfterSeconds`). Each code is accepted once (SET NX per time step). Same `IAtomicCacheStore` rules as the OTP (`.ai/known-pitfalls.md` item 35).
- Rows are not removed when an EA user is deleted, and a removed authenticator stays as a tombstone holding the email (no secret). Delete rows by tenant + email directly in SQL when personal data must go; that is safe outside an in-progress setup.

### Administrator-issued setup codes

**Verified** in `Application/Security/TestAuthAuthenticatorInviteService.cs`, `CreateTestAuthAuthenticatorInviteCommandHandler`, `RedeemTestAuthAuthenticatorInviteCommandHandler`, `ConfirmTestAuthAuthenticatorInviteSetupCommandHandler`.

For users who cannot receive the first email, an administrator creates a one-time setup code and gives it to them outside the system.

| Endpoint | Auth | Purpose |
|----------|------|---------|
| `POST /v1/users/test-auth-authenticator-invites` | `CanManageUsers`, `[RateLimit(10, 60)]` | Creates a code for an email (the user need not exist). Returned once |
| `POST /v1/tokens/test-auth-authenticator/invite/redeem` | `ServiceCallers` + environment gate | Consumes the code and starts a pending enrolment (`BeginTestAuthAuthenticatorSetupResponse`) |
| `POST /v1/tokens/test-auth-authenticator/invite/confirm` | `ServiceCallers` + environment gate | Saves the enrolment when the app code matches (`VerifyTestAuthPasswordResponse`); Web then signs the user in |

- Whoever holds a code can enrol an app for that email and so sign in as them. Only interactive users can create codes (same `GetInteractiveUserEmail` rule; a service principal with admin role claims is refused). Only a SuperAdmin (`IsInteractivePlatformAdmin`) can create a code for another administrator (tenant `Admin` membership or platform SuperAdmin); anyone with `CanManageUsers` can create one for an ordinary user or themselves. Every code is written to `TenantAccessAudits` (action `TestAuthAuthenticatorSetupCodeCreated`, actor + subject email).
- Codes: 10 characters from an alphabet without 0/O/1/I, shown as `XXXXX-XXXXX`; case, spaces and hyphens are ignored. Only a SHA-256 hash is stored in Redis (tenant-scoped, per email), 24 hour expiry, single use (compare-and-delete), 5 wrong attempts discard it, and a new code replaces an unused one.
- The anonymous confirm only completes a pending enrolment that was started from a code (`PendingSetupEntry.FromInvite`), and checks that before counting attempts, so it cannot touch a signed-in user's own pending setup.
- Confirming replaces any existing enrolment, so a setup code is also how an administrator helps a user who lost their device.
- Codes are tenant-scoped, so Web can only create them for the admin's own tenant. For another tenant, someone with Redis write access can create one by hand: [`docs/test-auth-authenticator-setup-codes.md`](../docs/test-auth-authenticator-setup-codes.md). The runbook generates a fresh random code; never document a fixed example code someone could copy. Keep that runbook in step with the key and value format in `TestAuthAuthenticatorInviteService`. Never insert `TestAuthAuthenticators` rows by hand (the secret must be Data Protection ciphertext).

### Administrator sign-in locks

**Verified** in `Application/Security/TestAuthSignInLockService.cs`, `Application/Users/TestAuthSignInLockAdminGuard.cs`, `SetTestAuthSignInLockCommandHandler`, `ClearTestAuthTemporaryLockoutCommandHandler`, `GetTestAuthSignInLockQueryHandler`, `Infrastructure/Services/TestAuthSignInLockStore.cs`.

An administrator can lock a tenant user out of **every** Test Authentication sign-in method until they unlock them. The lock never expires.

| Endpoint | Auth | Purpose |
|----------|------|---------|
| `GET /v1/users/{userId}/test-auth-sign-in-lock` | `CanManageUsers` | Manual lock (when, by whom) and temporary authenticator lockout (time left) → `TestAuthSignInLockStatusResponse` |
| `PUT /v1/users/{userId}/test-auth-sign-in-lock` | `CanManageUsers`, `[RateLimit(10, 60)]` | `SetTestAuthSignInLockRequest.IsLocked` locks or unlocks. Unlocking also clears the temporary lockout |
| `DELETE /v1/users/{userId}/test-auth-sign-in-lock/temporary` | `CanManageUsers`, `[RateLimit(10, 60)]` | "Unlock now": clears only the Redis failure counter; a manual lock stays |

- Locks live in `tenantconfig.TestAuthSignInLocks` (unique per `TenantId` + normalised email), **not** on the `TestAuthAuthenticators` row: enrolling, replacing and removing an authenticator rewrite that row and must never clear a lock.
- Every anonymous Test Auth entry point checks the lock **before** doing anything else: `test-auth-password` (send) returns **423 Locked** and issues and emails nothing; `test-auth-password/verify`, `test-auth-authenticator/verify` and `invite/confirm` return `IsValid=false, IsLockedOut=true, IsPermanentLockout=true` without counting the attempt; `invite/redeem` returns **423** without consuming the code. `TokensController.ToErrorResult` maps `DomainErrorCode.Conflict` to 423, and those handlers only return Conflict for a lock. Keep any new Test Auth sign-in path behind the same check.
- The admin endpoints use the same rules as setup codes: interactive users only (`GetInteractiveUserEmail`), the target must have an active membership in the tenant (or be a platform SuperAdmin), only a SuperAdmin can change another administrator's lock, and nobody can lock themselves out. Every change is written to `TenantAccessAudits` (`TestAuthSignInLocked`, `TestAuthSignInUnlocked`, `TestAuthTemporaryLockoutCleared`).
- A lock stops new sign-ins only. It does not end an existing Web session or revoke tokens already issued.
- The message shown to a locked user tells them to contact their tenant administrator. Keep it the same for every locked email and never include who locked them or why.

## Rate limits and revocation across replicas

- `[RateLimit]` commands and the secret-reveal limit use `RedisRateLimiterFactory`, so the configured limit holds across all replicas (`.ai/known-pitfalls.md` item 36).
- Revoking credentials through the admin endpoints (API keys, mTLS thumbprints, Test Authentication, tenant deactivation) takes effect on every replica immediately via the tenant configuration broadcast (item 34). A direct SQL edit waits for the 60-second refresh.

## Tenant consistency

Bearer `tenant_id` must match the resolved tenant. Never weaken this check.

The request-time rules live in `Api/Security/TenantAuthenticationRules.cs`; `AuthorizationExtensions` only wires them in (**Verified**). `TenantAuthenticationRulesTests` covers:

- Scheme selection order: `/hubs/*` → `HubCookie`, then `X-Api-Key` → `ApiKey`, then a client certificate → `Mtls`, then platform bootstrap paths → `PlatformBearer`, otherwise `TenantBearer`.
- Audience: with a resolved tenant the token must fit that tenant's provider (issuer, `aud`, and `azp` then `appid`); with no tenant, any tenant's provider for the issuer will do.
- `tenant_id`: compared case-insensitively; a mismatch fails. Without the claim, the token passes only if exactly one provider matches (that provider is stashed for `ServicePrincipalRequirement`). If none matches and the issuer is known, it fails; if the issuer is unknown, it passes with a warning (the legacy grace path). No resolved tenant means no check.
- mTLS: an unknown thumbprint fails; a certificate for another tenant fails; otherwise the principal is rebuilt as the provider's tenant principal and keeps the certificate's claims.

`TenantAuthenticationWiringTests` checks that each handler is still wired to these rules.

## Secrets and Data Protection

- Encryptor: `DataProtectionTenantSettingsEncryptor`, purpose `TenantSettings.v1` (`Infrastructure/Services/DataProtectionTenantSettingsEncryptor.cs`).
- Local vs Azure rings: `TenantSettingsDataProtectionExtensions`. **Do not** force `SetApplicationName` on the **local** ring if existing ciphertext was protected with the default identity — that is a purpose-string mismatch, not a missing key.
- Windows DPAPI keys are unreadable in Linux containers. Docker needs its own ring or Azure blob keys.
- `%LOCALAPPDATA%` in config is **not** expanded. Use a real path or Azure.

## File-validation callback auth

Entra app registered as a FlexForms User (`ExternalProviderId` = appid) with `FileValidation:*:Write`, **or** API key with `IsServicePrincipal: true` and `Roles: ["FileValidation"]`. Store **SHA-256 hex** of the key in TenantConfig, never the raw key. `RecordFileValidationResultCommandHandler` verifies the file's application belongs to the current tenant (`ITenantPermissionFilter.ApplicationBelongsToCurrentTenantAsync`, returning 404 otherwise) and rejects `Deleted` applications with 409 (**Verified**).

## Logging

Do not log SAS URLs or file access tokens. Prefer names/ids.

## Headers

Security headers are configured in `Program.cs`.

## Expected security tests

Golden file: `src/Tests/GovUK.Dfe.FlexForms.Api.Tests/Security/ExpectedSecurity.json`. CI fails if a controller action’s policy drifts.

Pipeline unit tests in `Api.Tests` (**Verified**):

- `TenantClaimsTransformationTests`: the matched provider supplies the tenant, `is_service` and roles; claims already on the token are kept; without a provider the token's own tenant and email claims are used.
- `TemplateManagePermissionHandlerTests`: on a `{templateId}` route, an exact `Template:{id}:Manage`, `Template:Any:Manage`, Admin or SuperAdmin succeeds, and only for a template in the current tenant; Read, Write or other Manage grants fail. Without a usable route value only Admin or a template manager succeeds.
- `ServicePrincipalHandlerTests` (matched provider first, then the `is_service` claim) and `UserManagePermissionHandlerTests` (Admin or any `User:*:Manage`).
- `AuthorizationFailureResponseHandlerTests`: a challenge throws `UnauthorizedException` except under `/hubs`, where SignalR gets the normal challenge; a forbid always throws `AuthorizationForbiddenException`.
- `ResultToExceptionFilterTests` and `ApplicationExceptionHandlerTests`: a failed `Result<T>` becomes the mapped exception, and each application exception becomes its status code and message.

Tenant boundary with real tokens (**Verified**, `Api.Tests.Integration/TwoTenant/TenantBoundaryBaselineTests`, on the `TwoTenantApi` host):

- A user token issued for tenant A gets 401 from tenant B, including for a user who is a member of both and for a platform SuperAdmin; each tenant needs its own exchange. A service API key for A gets 401 from B, including on token exchange.
- With distinct signing settings two checks refuse a tenant A token on B: the audience check (A's issuer and audience fit no provider of B) and the `tenant_id` check. Either alone still refuses it. With one shared key, issuer and audience, the `tenant_id` check is the only barrier, so both variants run.
- Exchange refuses a user with no membership in the tenant (403), and an unknown or missing service key (401).
- Requests without credentials get 401 on every endpoint listed in `EndpointsNeedingAuthentication`.

Cross-tenant access by id (**Verified**, `TwoTenant/CrossTenantAccessTests`): a tenant A admin or owner with a real tenant A token, aiming at tenant B's application, files or template, gets 403 or 404 (asserted per handler; Q9 keeps each handler's code), while the same caller reads tenant A's equivalent with 200. The refused writes leave tenant B's rows as seeded. For admins the per-handler tenant checks (`TenantPermissionFilter.ApplicationBelongsToCurrentTenantAsync`, `ITenantTemplateResolver.IsTemplateInCurrentTenantAsync`) are what refuse; for owners the permission policy refuses first. Removing a tenant B-only user from tenant A returns 404 and leaves their tenant B membership and access in place.

Security regression suite (**Verified**, `TwoTenant/SecurityRegressionTests`): pins cross-tenant `"Any"` permission isolation (`TenantScopedIdentityKey.CombineAny`), caller-email enforcement on `GET /v1/Users/{email}/applications`, per-tenant Admin isolation on `GET /v1/Applications/templates/{id}`, User Manager template catalogue access, 404 on non-member tenant removal, contributor removal stripping both `Application` and `ApplicationFiles` grants while refusing lead-applicant removal (400), cross-tenant file-validation callback refusal (404), `Submitted`/`Deleted` immutability and non-admin hiding of `Deleted` applications, and SuperAdmin-only `Admin` role assignment (403 for Tenant Admins).

Permission matrix (**Verified**, `TwoTenant/PermissionMatrix`): every controller action (127, cross-checked against `ExpectedSecurity.json`, routing and reflection) with the principals its policy lets through, plus handler outcomes for TenantAdmin, Users, Roles and Templates. Notable rows: `TenantAdminUser` endpoints admit only an interactive Admin or SuperAdmin (not a service key with the Admin role); platform endpoints admit no tenant credential; `ServiceCallers` admits only service principals; `CreateTemplateVersion` needs `Template:{id}:Write`, so Manage alone gets 403 (Q10); export, import, reveal, platform tenants, the Ledger (`admin/platform/ledger/*`), clone and duplicate are SuperAdmin only.
