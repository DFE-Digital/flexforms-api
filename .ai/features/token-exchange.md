# Feature: Token exchange

## 1. Purpose

Turn an IdP token into a tenant-scoped API JWT with role and permission claims.

## 2. Entry points

- `Api/Controllers/TokensController.cs`
- `Application/Users/Queries/ExchangeTokenQueryHandler.cs`
- Api.Client: `Security/TokenExchangeHandler.cs`, `TokenAcquisitionService.cs`

## 3. Flow

Web OIDC cookie → subject token → `POST /v1/tokens/exchange` (ServiceCallers) → validate via CoreLibs `IExternalIdentityValidator` (tenant OIDC registry, test HMAC, or internal headers) → upsert user/membership → mint JWT.

**Platform handoff** (**Verified**, 2026-12): a subject token starting `ffh1.` is a handoff assertion sealed by this API (`PlatformHandoffContract.IsAssertion`). It goes to `IPlatformHandoffAssertionValidator` instead of the IdP validators, which accepts it only for the tenant it was issued for, before its expiry and while `PlatformHandoff:Enabled`. The OIDC audience check is skipped. After the user lookup the user must still be a platform SuperAdmin; otherwise, and for an invalid assertion, the result is a 400 `PlatformHandoffContract.InvalidAssertionMessage`. That message carries neither denial marker, so Web's `TokenExchangeHandler` ends the session (forced logout) instead of showing "no membership". See `.ai/decisions/platform-superadmin-handoff.md`.

## 4. Key types

`ExchangeTokenQuery`, `ITenantMembershipService`, `ISelfRegistrationTemplateAccessService`, `IUserTokenServiceFactory`.

## 5. Other repos

Web: `RequestTokenExchange` forced when platform bootstrap is on. CoreLibs: `AddExternalIdentityValidation`, test auth, Entra SSO.

## 6. Rules

Production blocks Test Auth. Self-registration template grants as in business-rules. SuperAdmin elevation when `Users.RoleId` is `RoleConstants.AdminRoleId`.

## 7. Edge cases

- Short test signing keys.
- Web Target overriding Shared TestAuthentication.
- Multi-provider IDX log noise.
- SuperAdmin elevation and Test Auth paths — re-read the handler and its tests before changing who may exchange.
- No EA user → `NotFound` "User not found for email …". No active membership (and not platform SuperAdmin) → `Forbid` "User is not a member of tenant '…'". Keep both markers (`TokenExchangeErrors.UserNotFoundMarker` / `NotTenantMemberMarker`): `UserAutoRegistrationHandler` uses them to auto-register when enabled, and `TokenExchangeHandler.IsDeniedTenantAccess` turns either into a 403 with `ErrorId` `Exchange-403-NoTenantMembership` (no forced logout) so Web shows Forbidden. A 404 that was left as a synthetic 401 sent users to `/Logout?reason=auth_failed` on Azure even though Test Auth had succeeded. Deployed clients match the phrases, so changing the API wording breaks them; `ExchangeTokenQueryHandlerTests` guards the membership phrase.

## 8. Tests

`ExchangeTokenQueryHandlerTests` (including the three `PlatformHandoffAssertion` cases), `Application.Tests/PlatformHandoff/PlatformHandoffTests.cs`, TokensController integration tests.

## 9. Limits

Permission claims are a snapshot at exchange. Web refreshes via `PermissionsCacheMiddleware`. Idle/absolute timeouts are **Web** TokenRefresh, not this handler.
