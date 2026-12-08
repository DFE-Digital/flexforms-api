using GovUK.Dfe.FlexForms.Application.Applications.QueryObjects;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Factories;
using GovUK.Dfe.FlexForms.Domain.Interfaces;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;

namespace GovUK.Dfe.FlexForms.Application.Applications.Commands;

public sealed record RemoveContributorCommand(
    Guid ApplicationId,
    Guid UserId) : IRequest<Result<bool>>;

public sealed class RemoveContributorCommandHandler(
    IEaRepository<Domain.Entities.Application> applicationRepo,
    IEaRepository<User> userRepo,
    IHttpContextAccessor httpContextAccessor,
    IPermissionCheckerService permissionCheckerService,
    IUserFactory userFactory,
    IUserCacheInvalidator userCacheInvalidator,
    ITenantPermissionFilter tenantPermissionFilter,
    IUnitOfWork unitOfWork,
    IApplicationRepository? applicationLifecycleRepository = null) : IRequestHandler<RemoveContributorCommand, Result<bool>>
{
    public async Task<Result<bool>> Handle(
        RemoveContributorCommand request,
        CancellationToken cancellationToken)
    {
        try
        {
            var httpContext = httpContextAccessor.HttpContext;
            if (httpContext?.User is not ClaimsPrincipal user || !user.Identity?.IsAuthenticated == true)
                return Result<bool>.Forbid("Not authenticated");

            var principalId = user.FindFirstValue("appid") ?? user.FindFirstValue("azp");

            if (string.IsNullOrEmpty(principalId))
                principalId = user.FindFirstValue(ClaimTypes.Email);

            if (string.IsNullOrEmpty(principalId))
                return Result<bool>.Forbid("No user identifier");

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
                return Result<bool>.NotFound("User not found");

            // Get the application to verify it exists
            var applicationId = new ApplicationId(request.ApplicationId);
            var application = await (new GetApplicationByIdQueryObject(applicationId))
                .Apply(applicationRepo.Query().AsNoTracking())
                .FirstOrDefaultAsync(cancellationToken);

            if (application is null)
                return Result<bool>.NotFound("Application not found");

            // Check if user is the application owner or admin
            var isOwner = permissionCheckerService.IsApplicationOwner(application, dbUser.Id!.Value.ToString());
            var isAdmin = permissionCheckerService.IsAdmin();

            if (!isOwner && !isAdmin)
                return Result<bool>.Forbid("Only the application owner or admin can remove contributors");

            if (!await tenantPermissionFilter.ApplicationBelongsToCurrentTenantAsync(request.ApplicationId, cancellationToken))
            {
                return Result<bool>.NotFound("Application not found");
            }

            if (!isAdmin && (application.Status == ApplicationStatus.Deleted || application.DeletedOn is not null))
            {
                return Result<bool>.NotFound("Application not found");
            }

            if (application.Status == ApplicationStatus.Submitted && !isAdmin)
            {
                return Result<bool>.Conflict("Cannot remove contributors from a submitted application");
            }

            // Get the contributor to remove
            var contributorId = new UserId(request.UserId);
            if (contributorId == application.CreatedBy)
                return Result<bool>.Validation("Cannot remove the application owner as a contributor");

            var contributor = await (new GetUserWithAllPermissionsByUserIdQueryObject(contributorId))
                .Apply(userRepo.Query())
                .FirstOrDefaultAsync(cancellationToken);

            if (contributor is null)
                return Result<bool>.NotFound("Contributor not found");

            // Remove both Application and ApplicationFiles permissions for this application so a
            // removed contributor cannot retain file upload/download/delete access via the API.
            var applicationKey = applicationId.Value.ToString();
            var permissions = contributor.Permissions
                .Where(p =>
                    p.ResourceType is ResourceType.Application or ResourceType.ApplicationFiles
                    && (p.ApplicationId == applicationId
                        || string.Equals(p.ResourceKey, applicationKey, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (!permissions.Any())
                return Result<bool>.Forbid("Contributor does not have permission for this application");

            var lifecycleRepo = applicationLifecycleRepository ?? applicationRepo as IApplicationRepository;
            if (lifecycleRepo is not null)
            {
                var mutation = await lifecycleRepo.ExecuteWhileMutableAsync(
                    applicationId,
                    allowSubmittedOrDeleted: isAdmin,
                    async ct =>
                    {
                        foreach (var permission in permissions)
                        {
                            if (!userFactory.RemovePermissionFromUser(contributor, permission))
                                return false;
                        }

                        await unitOfWork.CommitAsync(ct);
                        return true;
                    },
                    cancellationToken);

                switch (mutation.Outcome)
                {
                    case ApplicationLifecycleOutcome.SubmittedNotAllowed:
                        return Result<bool>.Conflict("Cannot remove contributors from a submitted application");
                    case ApplicationLifecycleOutcome.Deleted:
                    case ApplicationLifecycleOutcome.NotFound:
                        return Result<bool>.NotFound("Application not found");
                }

                if (!mutation.Value)
                    return Result<bool>.Failure("Failed to remove contributor permissions");
            }
            else
            {
                // Remove all permissions for this application
                foreach (var permission in permissions)
                {
                    if (!userFactory.RemovePermissionFromUser(contributor, permission))
                        return Result<bool>.Failure("Failed to remove contributor permissions");
                }

                await unitOfWork.CommitAsync(cancellationToken);
            }

            await userCacheInvalidator.InvalidateForUserAsync(
                contributor.Email,
                contributor.ExternalProviderId,
                contributor.Id!,
                cancellationToken);

            return Result<bool>.Success(true);
        }
        catch (Exception e)
        {
            return Result<bool>.Failure(e.Message);
        }
    }
} 
