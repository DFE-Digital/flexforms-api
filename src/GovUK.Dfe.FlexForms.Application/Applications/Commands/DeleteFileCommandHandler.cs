using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Applications.QueryObjects;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using GovUK.Dfe.FlexForms.Domain.Factories;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;
using File = GovUK.Dfe.FlexForms.Domain.Entities.File;

namespace GovUK.Dfe.FlexForms.Application.Applications.Commands;

public sealed record DeleteFileCommand(Guid FileId, Guid ApplicationId) : IRequest<Result<bool>>;

public class DeleteFileCommandHandler(
    IEaRepository<File> fileRepository,
    IEaRepository<User> userRepository,
    IUnitOfWork unitOfWork,
    IEaRepository<Domain.Entities.Application> applicationRepo,
    ITenantAwareFileStorageService fileStorageService,
    IPermissionCheckerService permissionCheckerService,
    IHttpContextAccessor httpContextAccessor,
    IFileFactory fileFactory,
    ITenantPermissionFilter tenantPermissionFilter,
    IApplicationRepository? applicationLifecycleRepository = null)
    : IRequestHandler<DeleteFileCommand, Result<bool>>
{
    public async Task<Result<bool>> Handle(DeleteFileCommand request, CancellationToken cancellationToken)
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
                    .Apply(userRepository.Query().AsNoTracking())
                    .FirstOrDefaultAsync(cancellationToken);
            }
            else
            {
                dbUser = await (new GetUserByExternalProviderIdQueryObject(principalId))
                    .Apply(userRepository.Query().AsNoTracking())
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

            if (!permissionCheckerService.HasPermission(ResourceType.ApplicationFiles, request.ApplicationId.ToString(),
                    AccessType.Delete))
                return Result<bool>.Forbid("User does not have permission to delete this file");

            if (!await tenantPermissionFilter.ApplicationBelongsToCurrentTenantAsync(request.ApplicationId, cancellationToken))
            {
                return Result<bool>.NotFound("Application not found");
            }

            var isAdmin = permissionCheckerService.IsAdmin();
            if (!isAdmin && (application.Status == ApplicationStatus.Deleted || application.DeletedOn is not null))
            {
                return Result<bool>.NotFound("Application not found");
            }

            if (application.Status == ApplicationStatus.Submitted && !isAdmin)
            {
                return Result<bool>.Conflict("Cannot delete files from a submitted application");
            }

            var upload = await new GetFileByIdQueryObject(new FileId(request.FileId))
                .Apply(fileRepository.Query())
                .FirstOrDefaultAsync(cancellationToken);
            if (upload == null || upload.ApplicationId != applicationId)
                return Result<bool>.NotFound("File not found");

            var storagePath = $"{application.ApplicationReference}/{upload.FileName}";

            var lifecycleRepo = applicationLifecycleRepository ?? applicationRepo as IApplicationRepository;
            if (lifecycleRepo is not null)
            {
                var mutation = await lifecycleRepo.ExecuteWhileMutableAsync(
                    applicationId,
                    allowSubmittedOrDeleted: isAdmin,
                    async ct =>
                    {
                        await fileStorageService.DeleteAsync(storagePath, ct);
                        fileFactory.DeleteFile(upload);
                        await fileRepository.RemoveAsync(upload, ct);
                        await unitOfWork.CommitAsync(ct);
                        return true;
                    },
                    cancellationToken);

                switch (mutation.Outcome)
                {
                    case ApplicationLifecycleOutcome.SubmittedNotAllowed:
                        return Result<bool>.Conflict("Cannot delete files from a submitted application");
                    case ApplicationLifecycleOutcome.Deleted:
                    case ApplicationLifecycleOutcome.NotFound:
                        return Result<bool>.NotFound("Application not found");
                }
            }
            else
            {
                await fileStorageService.DeleteAsync(storagePath, cancellationToken);
                fileFactory.DeleteFile(upload);
                await fileRepository.RemoveAsync(upload, cancellationToken);
                await unitOfWork.CommitAsync(cancellationToken);
            }

            return Result<bool>.Success(true);
        }
        catch (Exception e)
        {
            return Result<bool>.Failure(e.Message);
        }
    }
} 
