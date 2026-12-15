using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Caching;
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
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Application.PlatformHandoff;

// Platform handoff: a platform SuperAdmin signed in on one tenant opens another tenant's site already signed in,
// whatever that tenant's sign-in method. See .ai/decisions/platform-superadmin-handoff.md.
//
//   1. Ledger (source tenant) -> CreatePlatformHandoffCommand: single-use code, 60 s, held hashed in Redis under
//      the TARGET tenant id, bound to the SuperAdmin's email and the target hostname. Audited in the source tenant.
//   2. Browser -> https://{target host}/platform-handoff?code=...
//   3. Target Web -> RedeemPlatformHandoffCommand (service caller, target tenant): consumes the code atomically,
//      checks the hostname and that the user is still a platform SuperAdmin there, and returns a sealed assertion.
//      Audited in the target tenant.
//   4. Target Web keeps the assertion as the session's subject token; POST v1/tokens/exchange accepts it only for
//      that tenant, until it expires, and only while the user is still a platform SuperAdmin.

/// <summary>Settings section <c>PlatformHandoff</c> (API host configuration).</summary>
public sealed class PlatformHandoffOptions
{
    public const string SectionName = "PlatformHandoff";

    /// <summary>Kill switch. False refuses new codes, redemptions and existing handed-off sessions.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a handoff code can be redeemed for. Clamped to 15–300 seconds.</summary>
    public int CodeLifetimeSeconds { get; set; } = 60;

    /// <summary>
    /// How long a handed-off session lasts before the SuperAdmin must hand off again. Clamped to 5–480 minutes.
    /// Web's idle and absolute session timeouts still apply within it.
    /// </summary>
    public int SessionLifetimeMinutes { get; set; } = 480;

    public TimeSpan CodeLifetime => TimeSpan.FromSeconds(Math.Clamp(CodeLifetimeSeconds, 15, 300));

    public TimeSpan SessionLifetime => TimeSpan.FromMinutes(Math.Clamp(SessionLifetimeMinutes, 5, 480));
}

public static class PlatformHandoffContract
{
    /// <summary>Prefix that marks a subject token as a platform handoff assertion.</summary>
    public const string AssertionPrefix = "ffh1.";

    public const string IssuedAction = "PlatformHandoffIssued";
    public const string RedeemedAction = "PlatformHandoffRedeemed";

    public const string DisabledMessage = "Platform handoff is switched off.";
    public const string ForbiddenMessage = "Only interactive SuperAdmin users can open another tenant from the Ledger.";
    public const string InvalidCodeMessage = "This sign-in link is invalid, has expired or has already been used.";
    public const string NotSuperAdminMessage =
        "Your account is not a platform SuperAdmin in this tenant, so it cannot be signed in from the Ledger.";
    public const string InvalidAssertionMessage = "The platform handoff session is invalid or has expired.";

    // Response field names (the endpoints return string maps so no shared Contracts release is needed).
    public const string CodeField = "code";
    public const string HostnameField = "hostname";
    public const string ExpiresAtField = "expiresAtUtc";
    public const string EmailField = "email";
    public const string NameField = "name";
    public const string AssertionField = "assertion";

    public static bool IsAssertion(string? subjectToken)
        => subjectToken is not null && subjectToken.StartsWith(AssertionPrefix, StringComparison.Ordinal);

    internal static string CacheKey(Guid tenantId, string code)
        => $"PlatformHandoff:{tenantId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)))}";

    internal static string NewCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>A code we issued: 43 base64url characters. Anything else is refused before Redis is touched.</summary>
    internal static bool LooksLikeCode(string? code)
        => code is { Length: 43 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Host without port, lower case, so <c>Host</c> headers and stored hostnames compare reliably.</summary>
    internal static string NormaliseHost(string? hostname)
    {
        var host = (hostname ?? string.Empty).Trim().ToLowerInvariant();
        var colon = host.LastIndexOf(':');
        if (colon > 0 && !host.EndsWith(']') && host.IndexOf(':') == colon)
            host = host[..colon];
        return host.TrimEnd('.');
    }

    internal sealed record PendingHandoff(string Email, string Hostname, Guid SourceTenantId, DateTimeOffset IssuedAtUtc);
}

/// <summary>Validates a handoff assertion presented to token exchange.</summary>
public interface IPlatformHandoffAssertionValidator
{
    /// <summary>
    /// The SuperAdmin's identity (email and name identifier claims) when the assertion was sealed by this API for
    /// <paramref name="tenantId"/>, has not expired and handoff is switched on; otherwise null.
    /// </summary>
    ClaimsPrincipal? Validate(string subjectToken, Guid tenantId);
}

public sealed class PlatformHandoffAssertionValidator(
    IPlatformHandoffAssertionProtector protector,
    IOptions<PlatformHandoffOptions> options,
    TimeProvider timeProvider,
    ILogger<PlatformHandoffAssertionValidator> logger) : IPlatformHandoffAssertionValidator
{
    public ClaimsPrincipal? Validate(string subjectToken, Guid tenantId)
    {
        if (!options.Value.Enabled || !PlatformHandoffContract.IsAssertion(subjectToken))
            return null;

        var assertion = protector.Unprotect(subjectToken[PlatformHandoffContract.AssertionPrefix.Length..]);
        if (assertion is null || assertion.Version != 1)
        {
            logger.LogWarning("Platform handoff assertion refused: not sealed by this API");
            return null;
        }

        if (assertion.TenantId != tenantId)
        {
            logger.LogWarning(
                "Platform handoff assertion {AssertionId} refused: issued for tenant {AssertionTenant}, presented to {TenantId}",
                assertion.Id,
                assertion.TenantId,
                tenantId);
            return null;
        }

        if (assertion.ExpiresAtUtc <= timeProvider.GetUtcNow() || string.IsNullOrWhiteSpace(assertion.Email))
        {
            logger.LogInformation("Platform handoff assertion {AssertionId} refused: expired", assertion.Id);
            return null;
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Email, assertion.Email),
                new Claim(ClaimTypes.NameIdentifier, assertion.Email)
            ],
            "PlatformHandoff");
        return new ClaimsPrincipal(identity);
    }
}

/// <summary>Issues a single-use handoff code for <paramref name="TargetTenantId"/> to the calling SuperAdmin.</summary>
public sealed record CreatePlatformHandoffCommand(Guid TargetTenantId) : IRequest<Result<Dictionary<string, string>>>;

public sealed class CreatePlatformHandoffCommandHandler(
    IPermissionCheckerService permissionChecker,
    IHttpContextAccessor httpContextAccessor,
    ITenantContextAccessor tenantContextAccessor,
    ITenantConfigurationProvider tenantProvider,
    ITenantHostnameResolver hostnameResolver,
    IAtomicCacheStore store,
    ITenantAccessAuditWriter auditWriter,
    IOptions<PlatformHandoffOptions> options,
    TimeProvider timeProvider,
    ILogger<CreatePlatformHandoffCommandHandler> logger)
    : IRequestHandler<CreatePlatformHandoffCommand, Result<Dictionary<string, string>>>
{
    public async Task<Result<Dictionary<string, string>>> Handle(
        CreatePlatformHandoffCommand request,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
            return Result<Dictionary<string, string>>.Forbid(PlatformHandoffContract.DisabledMessage);

        var email = PermissionClaimEvaluator.GetInteractiveUserEmail(httpContextAccessor.HttpContext?.User);
        if (!permissionChecker.IsInteractivePlatformAdmin() || email is null)
            return Result<Dictionary<string, string>>.Forbid(PlatformHandoffContract.ForbiddenMessage);

        var target = tenantProvider.GetTenant(request.TargetTenantId);
        if (target is null)
            return Result<Dictionary<string, string>>.NotFound("Tenant not found.");

        var hostnames = await hostnameResolver.ListHostnamesForTenantAsync(target.Id, cancellationToken);
        var hostname = hostnames.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))?.Trim();
        if (hostname is null)
            return Result<Dictionary<string, string>>.Validation(
                "No hostname is mapped to this tenant, so it cannot be opened.");

        var source = tenantContextAccessor.CurrentTenant;
        var now = timeProvider.GetUtcNow();
        var lifetime = options.Value.CodeLifetime;
        var code = PlatformHandoffContract.NewCode();

        // Audit first: no code is handed out unless the issue is on record.
        await auditWriter.AppendAsync(
            source?.Id ?? target.Id,
            subjectUserId: null,
            subjectEmail: email,
            action: PlatformHandoffContract.IssuedAction,
            roleName: null,
            actorUserId: null,
            actorEmail: email,
            details: $"Handoff to tenant {target.Name} ({target.Id}) on {hostname}",
            cancellationToken);

        await store.SetAsync(
            PlatformHandoffContract.CacheKey(target.Id, code),
            JsonSerializer.SerializeToUtf8Bytes(
                new PlatformHandoffContract.PendingHandoff(email, hostname, source?.Id ?? Guid.Empty, now)),
            lifetime);

        logger.LogWarning(
            "Platform handoff issued: SuperAdmin {Email} from tenant {SourceTenantId} to tenant {TargetTenantName} ({TargetTenantId})",
            email,
            source?.Id,
            target.Name,
            target.Id);

        return Result<Dictionary<string, string>>.Success(new Dictionary<string, string>
        {
            [PlatformHandoffContract.CodeField] = code,
            [PlatformHandoffContract.HostnameField] = hostname,
            [PlatformHandoffContract.ExpiresAtField] = (now + lifetime).ToString("O")
        });
    }
}

/// <summary>
/// Redeems a handoff code in the current (target) tenant. Called by Web with service credentials from the
/// target host's <c>/platform-handoff</c> page; <paramref name="Hostname"/> is that request's host.
/// </summary>
public sealed record RedeemPlatformHandoffCommand(string? Code, string? Hostname)
    : IRequest<Result<Dictionary<string, string>>>;

public sealed class RedeemPlatformHandoffCommandHandler(
    ITenantContextAccessor tenantContextAccessor,
    IAtomicCacheStore store,
    IEaRepository<User> userRepo,
    IPlatformHandoffAssertionProtector protector,
    ITenantAccessAuditWriter auditWriter,
    IOptions<PlatformHandoffOptions> options,
    TimeProvider timeProvider,
    ILogger<RedeemPlatformHandoffCommandHandler> logger)
    : IRequestHandler<RedeemPlatformHandoffCommand, Result<Dictionary<string, string>>>
{
    public async Task<Result<Dictionary<string, string>>> Handle(
        RedeemPlatformHandoffCommand request,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
            return Result<Dictionary<string, string>>.Forbid(PlatformHandoffContract.DisabledMessage);

        var tenant = tenantContextAccessor.CurrentTenant;
        if (tenant is null || !PlatformHandoffContract.LooksLikeCode(request.Code))
            return Result<Dictionary<string, string>>.Failure(PlatformHandoffContract.InvalidCodeMessage);

        // Read and delete in one step: a code can be redeemed once, even by racing requests.
        var stored = await store.GetAndDeleteAsync(PlatformHandoffContract.CacheKey(tenant.Id, request.Code!));
        var pending = stored is null
            ? null
            : JsonSerializer.Deserialize<PlatformHandoffContract.PendingHandoff>(stored);

        if (pending is null)
        {
            logger.LogWarning("Platform handoff refused in tenant {TenantId}: unknown, expired or used code", tenant.Id);
            return Result<Dictionary<string, string>>.Failure(PlatformHandoffContract.InvalidCodeMessage);
        }

        if (PlatformHandoffContract.NormaliseHost(pending.Hostname) != PlatformHandoffContract.NormaliseHost(request.Hostname))
        {
            logger.LogWarning(
                "Platform handoff refused in tenant {TenantId}: code for {Expected} redeemed on {Actual}",
                tenant.Id,
                pending.Hostname,
                request.Hostname);
            return Result<Dictionary<string, string>>.Failure(PlatformHandoffContract.InvalidCodeMessage);
        }

        // Still a platform SuperAdmin, in this tenant's database (an isolated database has its own Users).
        var user = await new GetUserWithAllPermissionsByEmailQueryObject(pending.Email)
            .Apply(userRepo.Query().AsNoTracking())
            .FirstOrDefaultAsync(cancellationToken);

        if (user?.RoleId is null
            || !RoleNames.IsPlatformSuperAdminUser(user.Role?.Name ?? RoleNames.FromRoleId(user.RoleId.Value), user.RoleId.Value))
        {
            logger.LogWarning(
                "Platform handoff refused in tenant {TenantId}: {Email} is not a platform SuperAdmin here",
                tenant.Id,
                pending.Email);
            return Result<Dictionary<string, string>>.Forbid(PlatformHandoffContract.NotSuperAdminMessage);
        }

        var now = timeProvider.GetUtcNow();
        var assertion = new PlatformHandoffAssertion(
            Version: 1,
            TenantId: tenant.Id,
            Email: user.Email,
            IssuedAtUtc: now,
            ExpiresAtUtc: now + options.Value.SessionLifetime,
            Id: Guid.NewGuid().ToString("N"));

        await auditWriter.AppendAsync(
            tenant.Id,
            user.Id,
            user.Email,
            PlatformHandoffContract.RedeemedAction,
            RoleNames.SuperAdmin,
            user.Id,
            user.Email,
            $"Signed in from the Ledger (handoff from tenant {pending.SourceTenantId}); session {assertion.Id} until {assertion.ExpiresAtUtc:O}",
            cancellationToken);

        logger.LogWarning(
            "Platform handoff redeemed: SuperAdmin {Email} signed in to tenant {TenantName} ({TenantId}), session {AssertionId}",
            user.Email,
            tenant.Name,
            tenant.Id,
            assertion.Id);

        return Result<Dictionary<string, string>>.Success(new Dictionary<string, string>
        {
            [PlatformHandoffContract.EmailField] = user.Email,
            [PlatformHandoffContract.NameField] = user.Name,
            [PlatformHandoffContract.AssertionField] = PlatformHandoffContract.AssertionPrefix + protector.Protect(assertion),
            [PlatformHandoffContract.ExpiresAtField] = assertion.ExpiresAtUtc.ToString("O")
        });
    }
}
