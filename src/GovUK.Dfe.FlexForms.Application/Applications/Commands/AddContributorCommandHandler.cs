using GovUK.Dfe.FlexForms.Application.Applications.Commands;
using GovUK.Dfe.FlexForms.Application.Applications.QueryObjects;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Events;
using GovUK.Dfe.FlexForms.Domain.Interfaces;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Request;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Factories;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;
using GovUK.Dfe.FlexForms.Application.Common.Attributes;
using GovUK.Dfe.FlexForms.Application.Common.Behaviours;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;

namespace GovUK.Dfe.FlexForms.Application.Applications.Commands;

[RateLimit(5, 30)]
public sealed record AddContributorCommand(
    Guid ApplicationId,
    string Name,
    string Email,
    ContributorInvitePermissions? Permissions = null) : IRequest<Result<UserDto>>, IRateLimitedRequest;

public sealed class AddContributorCommandHandler(
    IEaRepository<Domain.Entities.Application> applicationRepo,
    IEaRepository<User> userRepo,
    IHttpContextAccessor httpContextAccessor,
    IPermissionCheckerService permissionCheckerService,
    IUserFactory userFactory,
    IUserCacheInvalidator userCacheInvalidator,
    ITenantContextAccessor tenantContextAccessor,
    ITenantMembershipService tenantMembershipService,
    ITenantPermissionFilter tenantPermissionFilter,
    ITenantRoleService tenantRoleService,
    IRolePermissionService rolePermissionService,
    IUnitOfWork unitOfWork,
    IApplicationRepository? applicationLifecycleRepository = null) : IRequestHandler<AddContributorCommand, Result<UserDto>>
{
    public async Task<Result<UserDto>> Handle(
        AddContributorCommand request,
        CancellationToken cancellationToken)
    {
        try
        {
            var httpContext = httpContextAccessor.HttpContext;
            if (httpContext?.User is not ClaimsPrincipal user || !user.Identity?.IsAuthenticated == true)
                return Result<UserDto>.Forbid("Not authenticated");

            var currentTenant = tenantContextAccessor.CurrentTenant;
            if (currentTenant is null)
                return Result<UserDto>.Failure("Tenant could not be resolved for the current request.");

            var principalId = user.FindFirstValue("appid") ?? user.FindFirstValue("azp");

            if (string.IsNullOrEmpty(principalId))
                principalId = user.FindFirstValue(ClaimTypes.Email);

            if (string.IsNullOrEmpty(principalId))
                return Result<UserDto>.Forbid("No user identifier");

            User? dbUser;
            if (principalId.Contains('@'))
            {
                dbUser = await (new GetUserByEmailQueryObject(principalId))
                    .Apply(userRepo.Query().AsNoTracking())
                    .FirstOrDefaultAsync(cancellationToken);
            }
            else
            {
                dbUser = await (new GetUserByExternalProviderIdQueryObject(principalId))
                    .Apply(userRepo.Query().AsNoTracking())
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (dbUser is null)
                return Result<UserDto>.NotFound("User not found");

            // Get the application to verify it exists
            var applicationId = new ApplicationId(request.ApplicationId);
            var application = await (new GetApplicationByIdQueryObject(applicationId))
                .Apply(applicationRepo.Query().AsNoTracking())
                .FirstOrDefaultAsync(cancellationToken);

            if (application is null)
                return Result<UserDto>.NotFound("Application not found");

            // Check if user is the application owner or admin
            var isOwner = permissionCheckerService.IsApplicationOwner(application, dbUser.Id!.Value.ToString());
            var isAdmin = permissionCheckerService.IsAdmin();

            if (!isOwner && !isAdmin)
                return Result<UserDto>.Forbid("Only the application owner or admin can add contributors");

            if (!await tenantPermissionFilter.ApplicationBelongsToCurrentTenantAsync(request.ApplicationId, cancellationToken))
            {
                return Result<UserDto>.NotFound("Application not found");
            }

            if (!isAdmin && (application.Status == ApplicationStatus.Deleted || application.DeletedOn is not null))
            {
                return Result<UserDto>.NotFound("Application not found");
            }

            if (application.Status == ApplicationStatus.Submitted && !isAdmin)
            {
                return Result<UserDto>.Conflict("Cannot add contributors to a submitted application");
            }

            var invite = await ResolveInviteAccessAsync(application, currentTenant.Id, cancellationToken);
            if (!invite.IsSuccess)
                return Result<UserDto>.Validation(invite.Error!);

            // Load permissions so idempotent grants work (including Template form access).
            var existingContributor = await (new GetUserWithAllPermissionsByEmailQueryObject(request.Email))
                .Apply(userRepo.Query())
                .FirstOrDefaultAsync(cancellationToken);

            // Re-invite replaces Application/ApplicationFiles grants; never do that to the owner.
            if (existingContributor is not null && existingContributor.Id == application.CreatedBy)
                return Result<UserDto>.Validation("Cannot invite the application owner as a contributor");

            var (applicationAccess, fileAccess) = ContributorInviteAccess.ResolveAccess(
                invite.Value!,
                request.Permissions);

            if (existingContributor != null)
            {
                return await HandleExistingContributor(
                    existingContributor,
                    applicationId,
                    application,
                    dbUser,
                    currentTenant.Id,
                    invite.Value!,
                    applicationAccess,
                    fileAccess,
                    isAdmin,
                    cancellationToken);
            }

            // Create new contributor using factory with User role
            var contributorId = new UserId(Guid.NewGuid());
            var now = DateTime.UtcNow;

            var contributor = userFactory.CreateContributor(
                contributorId,
                new RoleId(RoleConstants.UserRoleId),
                request.Name,
                request.Email,
                dbUser.Id!,
                applicationId,
                application.ApplicationReference,
                application.TemplateVersion!.TemplateId,
                now,
                currentTenant.Id,
                applicationReadOnly: false,
                applicationAccess: applicationAccess,
                fileAccess: fileAccess);

            var lifecycleRepo = applicationLifecycleRepository ?? applicationRepo as IApplicationRepository;
            if (lifecycleRepo is not null)
            {
                var mutation = await lifecycleRepo.ExecuteWhileMutableAsync(
                    applicationId,
                    allowSubmittedOrDeleted: isAdmin,
                    async ct =>
                    {
                        await userRepo.AddAsync(contributor, ct);

                        // Required for token exchange on this tenant (same gate as self-registration).
                        await EnsureMembershipForCurrentTenantAsync(
                            currentTenant.Id,
                            contributor.Id!,
                            invite.Value!.MembershipRoleName,
                            ct);

                        await unitOfWork.CommitAsync(ct);
                        return true;
                    },
                    cancellationToken);

                switch (mutation.Outcome)
                {
                    case ApplicationLifecycleOutcome.SubmittedNotAllowed:
                        return Result<UserDto>.Conflict("Cannot add contributors to a submitted application");
                    case ApplicationLifecycleOutcome.Deleted:
                    case ApplicationLifecycleOutcome.NotFound:
                        return Result<UserDto>.NotFound("Application not found");
                }
            }
            else
            {
                await userRepo.AddAsync(contributor, cancellationToken);

                // Required for token exchange on this tenant (same gate as self-registration).
                await EnsureMembershipForCurrentTenantAsync(
                    currentTenant.Id,
                    contributor.Id!,
                    invite.Value!.MembershipRoleName,
                    cancellationToken);

                await unitOfWork.CommitAsync(cancellationToken);
            }

            await userCacheInvalidator.InvalidateForUserAsync(
                contributor.Email,
                contributor.ExternalProviderId,
                contributor.Id!,
                cancellationToken);

            // Create authorization data directly from the contributor instead of querying
            var authorization = CreateAuthorizationFromUser(contributor);

            return Result<UserDto>.Success(new UserDto
            {
                UserId = contributor.Id!.Value,
                Name = contributor.Name,
                Email = contributor.Email,
                RoleId = contributor.RoleId.Value,
                Authorization = authorization
            });
        }
        catch (Exception e)
        {
            return Result<UserDto>.Failure(e.Message);
        }
    }

    private async Task<Result<UserDto>> HandleExistingContributor(
        User existingContributor,
        ApplicationId applicationId,
        Domain.Entities.Application application,
        User dbUser,
        Guid tenantId,
        ContributorInviteDecision invite,
        AccessType[] applicationAccess,
        AccessType[] fileAccess,
        bool isAdmin,
        CancellationToken cancellationToken)
    {
        async Task CommitExistingAsync(CancellationToken ct)
        {
            // Ensure self-service endpoints (e.g. GetMyPermissions) work for invited contributors
            userFactory.AddPermissionToUser(
                existingContributor,
                existingContributor.Email,
                ResourceType.User,
                new[] { AccessType.Read },
                dbUser.Id!,
                null,
                DateTime.UtcNow);

            // Re-invite replaces prior Application / ApplicationFiles grants on this application
            // so fewer boxes ticked actually reduces access (AddPermission alone is additive).
            userFactory.RemoveApplicationAndFilePermissions(existingContributor, applicationId);

            userFactory.AddPermissionToUser(
                existingContributor,
                applicationId.Value.ToString(),
                ResourceType.Application,
                applicationAccess,
                dbUser.Id!,
                applicationId,
                DateTime.UtcNow);

            if (fileAccess.Length > 0)
            {
                userFactory.AddPermissionToUser(
                    existingContributor,
                    applicationId.Value.ToString(),
                    ResourceType.ApplicationFiles,
                    fileAccess,
                    dbUser.Id!,
                    applicationId,
                    DateTime.UtcNow);
            }

            // Notifications permissions
            userFactory.AddPermissionToUser(
                existingContributor,
                TenantScopedIdentityKey.Combine(tenantId, existingContributor.Email),
                ResourceType.Notifications,
                new[] { AccessType.Read, AccessType.Write, AccessType.Delete },
                dbUser.Id!,
                applicationId,
                DateTime.UtcNow);

            // Schema read for this form only. Do not grant Template:Write — that would let a
            // new invitee create other applications. AddPermission is additive: existing
            // Template:Write on this form, other forms, or other tenants is left untouched.
            userFactory.AddTemplatePermissionToUser(
                existingContributor,
                application.TemplateVersion!.TemplateId.Value.ToString(),
                new[] { AccessType.Read },
                dbUser.Id!,
                DateTime.UtcNow);

            // Raise event for existing contributor (for email side effects)
            existingContributor.AddDomainEvent(new ContributorPermissionsGrantedEvent(
                applicationId,
                application.ApplicationReference,
                application.TemplateVersion!.TemplateId,
                existingContributor,
                applicationAccess,
                dbUser.Id!,
                DateTime.UtcNow));

            // Existing invitees also need TenantMembership or exchange returns "not a member".
            await EnsureMembershipForCurrentTenantAsync(
                tenantId,
                existingContributor.Id!,
                invite.MembershipRoleName,
                ct);

            await unitOfWork.CommitAsync(ct);
        }

        var lifecycleRepo = applicationLifecycleRepository ?? applicationRepo as IApplicationRepository;
        if (lifecycleRepo is not null)
        {
            var mutation = await lifecycleRepo.ExecuteWhileMutableAsync(
                applicationId,
                allowSubmittedOrDeleted: isAdmin,
                async ct =>
                {
                    await CommitExistingAsync(ct);
                    return true;
                },
                cancellationToken);

            switch (mutation.Outcome)
            {
                case ApplicationLifecycleOutcome.SubmittedNotAllowed:
                    return Result<UserDto>.Conflict("Cannot add contributors to a submitted application");
                case ApplicationLifecycleOutcome.Deleted:
                case ApplicationLifecycleOutcome.NotFound:
                    return Result<UserDto>.NotFound("Application not found");
            }
        }
        else
        {
            await CommitExistingAsync(cancellationToken);
        }

        await userCacheInvalidator.InvalidateForUserAsync(
            existingContributor.Email,
            existingContributor.ExternalProviderId,
            existingContributor.Id!,
            cancellationToken);

        // Create authorization data directly from the updated contributor
        var updatedAuthorization = CreateAuthorizationFromUser(existingContributor);

        return Result<UserDto>.Success(new UserDto
        {
            UserId = existingContributor.Id!.Value,
            Name = existingContributor.Name,
            Email = existingContributor.Email,
            RoleId = existingContributor.RoleId.Value,
            Authorization = updatedAuthorization
        });
    }

    private async Task<Result<ContributorInviteDecision>> ResolveInviteAccessAsync(
        Domain.Entities.Application application,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var selection = ContributorInviteAccess.ReadRoleId(
            application.TemplateVersion?.JsonSchema,
            out var roleId);

        if (selection == ContributorRoleSelection.NotSelected)
            return Result<ContributorInviteDecision>.Success(new ContributorInviteDecision(false, RoleNames.User));

        if (selection == ContributorRoleSelection.Invalid)
            return Result<ContributorInviteDecision>.Validation(ContributorInviteAccess.RoleInvalid);

        var role = await tenantRoleService.GetByIdAsync(tenantId, new RoleId(roleId), cancellationToken);
        try
        {
            var decision = ContributorInviteAccess.Decide(role?.Id?.Value, role?.Name);
            if (decision.ApplicationReadOnly)
            {
                var rolePermissions = await rolePermissionService.GetByRoleIdAsync(
                    role!.Id!,
                    cancellationToken);
                ContributorInviteAccess.EnsureRoleCompatibleWithReadOnlyInvite(rolePermissions);
            }

            return Result<ContributorInviteDecision>.Success(decision);
        }
        catch (InvalidOperationException ex)
        {
            return Result<ContributorInviteDecision>.Validation(ex.Message);
        }
    }

    /// <summary>
    /// Ensures an active TenantMembership exists so the invitee can exchange tokens on this tenant.
    /// Does not demote an existing higher role — only creates membership when none is active.
    /// </summary>
    private async Task EnsureMembershipForCurrentTenantAsync(
        Guid tenantId,
        UserId userId,
        string roleName,
        CancellationToken cancellationToken)
    {
        var existing = await tenantMembershipService.GetActiveMembershipAsync(
            tenantId,
            userId,
            cancellationToken);
        if (existing is not null)
            return;

        await tenantMembershipService.UpsertMembershipAsync(
            tenantId,
            userId,
            roleName,
            cancellationToken);
    }

    private UserAuthorizationDto? CreateAuthorizationFromUser(User user)
    {
        if (user.Permissions == null || !user.Permissions.Any())
            return null;

        return new UserAuthorizationDto
        {
            Permissions = user.Permissions
                .Select(p => new UserPermissionDto
                {
                    ApplicationId = p.ApplicationId?.Value,
                    ResourceType = p.ResourceType,
                    ResourceKey = TenantScopedIdentityKey.ToClaimResourceKey(p.ResourceType, p.ResourceKey),
                    AccessType = p.AccessType
                })
                .ToArray(),
            Roles = new List<string> { user.Role?.Name ?? "User" }
        };
    }
}
