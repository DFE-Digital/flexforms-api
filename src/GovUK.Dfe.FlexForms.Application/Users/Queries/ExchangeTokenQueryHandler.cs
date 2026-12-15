using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.CoreLibs.Security.Configurations;
using GovUK.Dfe.CoreLibs.Security.Interfaces;
using GovUK.Dfe.FlexForms.Application.PlatformHandoff;
using GovUK.Dfe.FlexForms.Application.Security;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Users;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GovUK.Dfe.FlexForms.Application.Users.Queries
{
    public record ExchangeTokenQuery(string SubjectToken) : IRequest<Result<ExchangeTokenDto>>;

    public class ExchangeTokenQueryHandler(
        IExternalIdentityValidator externalValidator,
        IEaRepository<User> userRepo,
        IUserTokenServiceFactory tokenServiceFactory,
        IHttpContextAccessor httpCtxAcc,
        ITenantContextAccessor tenantContextAccessor,
        IUserAccessibleTemplateService userAccessibleTemplateService,
        ITenantMembershipService tenantMembershipService,
        ITenantOidcAudienceBinder tenantOidcAudienceBinder,
        ISelfRegistrationTemplateAccessService selfRegistrationTemplateAccess,
        IUnitOfWork unitOfWork,
        IUserCacheInvalidator userCacheInvalidator,
        IHostEnvironment hostEnvironment,
        [FromKeyedServices("internal")] ICustomRequestChecker internalRequestChecker,
        IPlatformHandoffAssertionValidator platformHandoffValidator,
        ILogger<ExchangeTokenQueryHandler> logger)
        : IRequestHandler<ExchangeTokenQuery, Result<ExchangeTokenDto>>
    {
        public async Task<Result<ExchangeTokenDto>> Handle(ExchangeTokenQuery req, CancellationToken ct)
        {
            // Platform handoff (a SuperAdmin opened this tenant from the Ledger): the subject token is an assertion
            // sealed by this API for this tenant, not an IdP token. It never reaches the IdP validators or the OIDC
            // audience check, and the user must still be a platform SuperAdmin (checked after the user lookup).
            var isPlatformHandoff = PlatformHandoffContract.IsAssertion(req.SubjectToken);
            ClaimsPrincipal? handoffUser = null;
            if (isPlatformHandoff)
            {
                var handoffTenant = tenantContextAccessor.CurrentTenant;
                handoffUser = handoffTenant is null
                    ? null
                    : platformHandoffValidator.Validate(req.SubjectToken, handoffTenant.Id);
                if (handoffUser is null)
                    return Result<ExchangeTokenDto>.Failure(PlatformHandoffContract.InvalidAssertionMessage);
            }

            var validInternalAuthReq = internalRequestChecker.IsValidRequest(httpCtxAcc.HttpContext!);

            // Get tenant-specific internal auth options for multi-tenant support
            InternalServiceAuthOptions? tenantInternalAuthOptions = null;
            if (validInternalAuthReq && tenantContextAccessor.CurrentTenant != null)
            {
                tenantInternalAuthOptions = new InternalServiceAuthOptions();
                tenantContextAccessor.CurrentTenant.Settings
                    .GetSection(InternalServiceAuthOptions.SectionName)
                    .Bind(tenantInternalAuthOptions);
            }

            // Get tenant-specific test auth options so only the correct tenant uses test authentication.
            // Production hard-blocks Test Authentication regardless of tenant settings.
            TestAuthenticationOptions? tenantTestAuthOptions = null;
            if (tenantContextAccessor.CurrentTenant != null
                && TestAuthenticationEnvironmentGate.IsAllowed(hostEnvironment))
            {
                tenantTestAuthOptions = new TestAuthenticationOptions();
                tenantContextAccessor.CurrentTenant.Settings
                    .GetSection(TestAuthenticationOptions.SectionName)
                    .Bind(tenantTestAuthOptions);
            }

            // Test Auth may stay Enabled while interactive login is DSI/Entra — only force
            // HMAC test validation when the subject token looks like a test JWT.
            var testOptsForValidation = TestSubjectTokenDetector.ForTokenValidation(
                tenantTestAuthOptions,
                req.SubjectToken);

            var externalUser = handoffUser
                ?? await externalValidator
                    .ValidateIdTokenAsync(req.SubjectToken, false, validInternalAuthReq, tenantInternalAuthOptions, testOptsForValidation, ct);

            var email = externalUser.FindFirst(ClaimTypes.Email)?.Value;

            if (email is null)
                return Result<ExchangeTokenDto>.Failure("Missing email");

            if (tenantContextAccessor.CurrentTenant is null)
            {
                logger.LogWarning(
                    "ExchangeToken: No current tenant. Ensure X-Tenant-ID header or Origin is set so tenant resolution can run.");
                return Result<ExchangeTokenDto>.Failure(
                    "Tenant could not be resolved for the current request.");
            }

            var currentTenant = tenantContextAccessor.CurrentTenant;

            // Shared EA DB hardening: ID token audience must belong to THIS tenant's OIDC apps.
            // Skip for internal/test auth paths (no real OIDC audience).
            var useTestOrInternalAuth = validInternalAuthReq
                || isPlatformHandoff
                || TestSubjectTokenDetector.IsActiveTestSubjectToken(tenantTestAuthOptions, req.SubjectToken);
            if (!useTestOrInternalAuth
                && !tenantOidcAudienceBinder.TokenMatchesTenant(currentTenant, ReadTokenAudiences(req.SubjectToken)))
            {
                logger.LogWarning(
                    "ExchangeToken: ID token audience does not match tenant {TenantName} ({TenantId}).",
                    currentTenant.Name,
                    currentTenant.Id);
                return Result<ExchangeTokenDto>.Forbid(
                    "The identity token was not issued for this tenant. " +
                    "Check X-Tenant-ID matches the application you signed in to.");
            }

            var dbUser = await new GetUserWithAllPermissionsByEmailQueryObject(email)
                .Apply(userRepo.Query().AsNoTracking())
                .FirstOrDefaultAsync(cancellationToken: ct);

            if (dbUser is null)
                return Result<ExchangeTokenDto>.NotFound($"User not found for email {email}");

            if (dbUser.Id is null)
                return Result<ExchangeTokenDto>.Failure($"User {email} has no identifier");

            // A handed-off session lasts only while the user is still a platform SuperAdmin. Failure (not Forbid
            // with a membership marker) so Web ends the session rather than showing "no membership".
            if (isPlatformHandoff
                && !RoleNames.IsPlatformSuperAdminUser(
                    dbUser.Role?.Name ?? RoleNames.FromRoleId(dbUser.RoleId.Value),
                    dbUser.RoleId.Value))
            {
                logger.LogWarning(
                    "ExchangeToken: platform handoff refused for {Email} in tenant {TenantId}: no longer a platform SuperAdmin.",
                    email,
                    currentTenant.Id);
                return Result<ExchangeTokenDto>.Failure(PlatformHandoffContract.InvalidAssertionMessage);
            }

            // Shared EA DB: role for THIS tenant comes from TenantMembership, not global User.RoleId.
            // Exception: platform SuperAdmin (well-known global AdminRoleId / SuperAdmin name) may
            // exchange without a membership so operators are not locked out of FlexForms tenants.
            // This is about the subject user, not the HTTP scheme: web always calls this endpoint
            // with internal-service credentials (and Test Auth JWTs as the subject).
            var membership = await tenantMembershipService.GetActiveMembershipAsync(
                currentTenant.Id,
                dbUser.Id,
                ct);

            string? membershipRoleName;
            if (membership is null)
            {
                var userGlobalRoleName = dbUser.Role?.Name
                    ?? RoleNames.FromRoleId(dbUser.RoleId.Value);

                if (RoleNames.IsPlatformSuperAdminUser(userGlobalRoleName, dbUser.RoleId.Value))
                {
                    membershipRoleName = RoleNames.SuperAdmin;
                    logger.LogWarning(
                        "ExchangeToken: Platform SuperAdmin {Email} allowed without TenantMembership for tenant {TenantName} ({TenantId}).",
                        email,
                        currentTenant.Name,
                        currentTenant.Id);
                }
                else
                {
                    logger.LogWarning(
                        "ExchangeToken: User {Email} has no active membership for tenant {TenantName} ({TenantId}).",
                        email,
                        currentTenant.Name,
                        currentTenant.Id);
                    return Result<ExchangeTokenDto>.Forbid(
                        $"User is not a member of tenant '{currentTenant.Name}'.");
                }
            }
            else
            {
                membershipRoleName = membership.Role?.Name
                    ?? RoleNames.FromRoleId(membership.RoleId.Value)
                    ?? dbUser.Role?.Name;

                // Membership pointing at the well-known global admin RoleId is platform SuperAdmin.
                if (RoleNames.IsPlatformSuperAdminRoleId(membership.RoleId.Value))
                    membershipRoleName = RoleNames.SuperAdmin;
            }

            // Platform SuperAdmin (Users.RoleId / global SuperAdmin row) always wins over a
            // tenant Admin membership so operators keep SuperAdmin claims in every tenant.
            var platformRoleName = dbUser.Role?.Name
                ?? RoleNames.FromRoleId(dbUser.RoleId.Value);
            if (RoleNames.IsPlatformSuperAdminUser(platformRoleName, dbUser.RoleId.Value))
                membershipRoleName = RoleNames.SuperAdmin;

            if (string.IsNullOrWhiteSpace(membershipRoleName))
                return Result<ExchangeTokenDto>.Conflict($"User {email} has no role assigned for this tenant");

            // Self-registered User role with no form access: backfill using the same auto-grant
            // rules as register (one live form, or a configured default). Several live forms
            // without a default stay with no access until an admin assigns templates.
            var accessibleTemplates = await userAccessibleTemplateService.GetAccessibleTemplateIdsAsync(
                dbUser.Permissions,
                ct);

            if (accessibleTemplates.Count == 0
                && string.Equals(membershipRoleName, RoleNames.User, StringComparison.OrdinalIgnoreCase))
            {
                var trackedUser = await new GetUserWithAllPermissionsByEmailQueryObject(email)
                    .Apply(userRepo.Query())
                    .FirstOrDefaultAsync(cancellationToken: ct);

                if (trackedUser is not null
                    && await selfRegistrationTemplateAccess.EnsureLiveTemplateAccessAsync(trackedUser, ct))
                {
                    await unitOfWork.CommitAsync(ct);
                    await userCacheInvalidator.InvalidateForUserAsync(
                        trackedUser.Email,
                        trackedUser.ExternalProviderId,
                        trackedUser.Id!,
                        ct);

                    dbUser = trackedUser;
                    accessibleTemplates = await userAccessibleTemplateService.GetAccessibleTemplateIdsAsync(
                        dbUser.Permissions,
                        ct);

                    logger.LogInformation(
                        "ExchangeToken: Backfilled live template access for self-registered user {Email} on tenant {TenantName}. TemplateCount={Count}.",
                        email,
                        currentTenant.Name,
                        accessibleTemplates.Count);
                }
            }

            if (accessibleTemplates.Count == 0)
            {
                logger.LogInformation(
                    "ExchangeToken: User {Email} has no accessible templates for tenant {TenantName}. TemplatePermissionCount={PermissionCount}. Allowing login without form access.",
                    email,
                    currentTenant.Name,
                    UserTemplateAccess.GetTemplateIds(dbUser).Count);
            }

            // Create new identity with only specific claims from the IdP subject + membership role.
            // Do NOT copy Entra app roles (API.*, Platform.*, etc.) from the machine token used to
            // call /tokens/exchange — those are for service principals on PlatformBearer / ServiceCallers.
            var identity = new ClaimsIdentity();

            // SaaS: stamp tenant_id on the issued internal JWT so cross-tenant replay can be
            // rejected by JwtBearer validation downstream.
            identity.AddClaim(new Claim(TenantAuthClaimTypes.TenantId, currentTenant.Id.ToString()));

            var allowedClaimTypes = new[]
            {
                ClaimTypes.NameIdentifier,
                ClaimTypes.Email,
                ClaimTypes.GivenName,
                ClaimTypes.Surname,
                "organisation"
            };

            // Add allowed external claims if not already present
            foreach (var claim in externalUser.Claims)
            {
                if (allowedClaimTypes.Contains(claim.Type) &&
                    !identity.HasClaim(c => c.Type == claim.Type && c.Value == claim.Value))
                {
                    identity.AddClaim(claim);
                }
            }

            // Role claim from tenant membership (not the global User.RoleId).
            if (!identity.HasClaim(c => c.Type == ClaimTypes.Role && c.Value == membershipRoleName))
            {
                identity.AddClaim(new Claim(ClaimTypes.Role, membershipRoleName));
            }

            var mergedUser = new ClaimsPrincipal(identity);

            // SaaS: resolve a per-tenant IUserTokenService so the issued JWT is signed with
            // THIS tenant's signing key (not a global key shared by all tenants).
            var tokenSvc = tokenServiceFactory.GetService(currentTenant.Id.ToString());
            var internalToken = await tokenSvc.GetUserTokenModelAsync(mergedUser);

            logger.LogInformation(
                "ExchangeToken succeeded. UserEmail={UserEmail} TenantId={TenantId} TenantName={TenantName} Role={Role} TemplateCount={TemplateCount}",
                email,
                currentTenant.Id,
                currentTenant.Name,
                membershipRoleName,
                accessibleTemplates.Count);

            return Result<ExchangeTokenDto>.Success(new ExchangeTokenDto
            {
                AccessToken = internalToken.AccessToken,
                TokenType = "Bearer",
                ExpiresIn = internalToken.ExpiresIn,
                RefreshToken = internalToken.RefreshToken,
                Scope = internalToken.Scope,
                IdToken = internalToken.IdToken,
                RefreshExpiresIn = internalToken.RefreshExpiresIn
            });
        }

        private static IEnumerable<string> ReadTokenAudiences(string subjectToken)
        {
            try
            {
                var jwt = new JwtSecurityTokenHandler().ReadJwtToken(subjectToken);
                return jwt.Audiences ?? Enumerable.Empty<string>();
            }
            catch
            {
                return Enumerable.Empty<string>();
            }
        }
    }
}
