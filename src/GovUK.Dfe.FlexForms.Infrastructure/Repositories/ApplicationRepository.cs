using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using Microsoft.EntityFrameworkCore;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;

namespace GovUK.Dfe.FlexForms.Infrastructure.Repositories;

public sealed class ApplicationRepository(ExternalApplicationsContext dbContext)
    : EaRepository<Application>(dbContext), IApplicationRepository
{
    public async Task<ApplicationResponse?> GetLatestResponseAsync(
        ApplicationId applicationId,
        CancellationToken cancellationToken) =>
        await DbContext.ApplicationResponses
            .AsNoTracking()
            .Where(r => r.ApplicationId == applicationId)
            .OrderByDescending(r => r.CreatedOn)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<ApplicationId, ApplicationResponse>> GetLatestResponsesAsync(
        IReadOnlyCollection<ApplicationId> applicationIds,
        CancellationToken cancellationToken)
    {
        if (applicationIds is null || applicationIds.Count == 0)
            return new Dictionary<ApplicationId, ApplicationResponse>();

        var responses = await LatestResponsesQuery(applicationIds.Distinct().ToList())
            .ToListAsync(cancellationToken);

        // Responses saved at the same instant can both be newest; keep one per application.
        return responses
            .GroupBy(r => r.ApplicationId)
            .ToDictionary(g => g.Key, g => g.First());
    }

    /// <summary>
    /// Every save appends a full copy of the answers, so only the newest response per application is read.
    /// </summary>
    internal IQueryable<ApplicationResponse> LatestResponsesQuery(List<ApplicationId> ids) =>
        DbContext.ApplicationResponses
            .AsNoTracking()
            .Where(r => ids.Contains(r.ApplicationId))
            .Where(r => !DbContext.ApplicationResponses.Any(newer =>
                newer.ApplicationId == r.ApplicationId && newer.CreatedOn > r.CreatedOn))
            .OrderByDescending(r => r.CreatedOn);

    public async Task<AppendResponseResult> AppendResponseVersionAsync(
        ApplicationId applicationId,
        ApplicationResponse response,
        DateTime lastModifiedOn,
        UserId lastModifiedBy,
        CancellationToken cancellationToken,
        Func<ResponseVersionAppended, CancellationToken, Task>? beforeCommit = null,
        bool allowSubmittedOrDeleted = false)
    {
        string applicationReference;
        TemplateId? templateId;
        await using (var tx = await DbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                // Update last-modified tracking and bump the revision without loading the Application aggregate graph.
                // For non-admins, the status predicate enforces Deleted and Submitted immutability atomically on
                // the write-locked row, preventing a concurrent Submit or Delete from being overwritten.
                var updateQuery = DbContext.Applications.Where(a => a.Id == applicationId);
                if (!allowSubmittedOrDeleted)
                {
                    updateQuery = updateQuery.Where(a =>
                        a.Status != ApplicationStatus.Deleted
                        && a.DeletedOn == null
                        && a.Status != ApplicationStatus.Submitted);
                }

                var updated = await updateQuery.ExecuteUpdateAsync(setters => setters
                        .SetProperty(a => a.Status, a => a.Status == ApplicationStatus.Submitted || a.Status == ApplicationStatus.Deleted ? a.Status : ApplicationStatus.InProgress)
                        .SetProperty(a => a.LastModifiedOn, lastModifiedOn)
                        .SetProperty(a => a.LastModifiedBy, lastModifiedBy)
                        .SetProperty(a => a.SourceRevision, a => a.SourceRevision + 1),
                    cancellationToken);

                if (updated == 0)
                {
                    var current = await DbContext.Applications
                        .AsNoTracking()
                        .Where(a => a.Id == applicationId)
                        .Select(a => new { a.Status, a.DeletedOn })
                        .SingleOrDefaultAsync(cancellationToken);

                    await tx.RollbackAsync(cancellationToken);

                    if (current is null)
                        return new AppendResponseResult(AppendResponseOutcome.NotFound);

                    if (!allowSubmittedOrDeleted && (current.Status == ApplicationStatus.Deleted || current.DeletedOn is not null))
                        return new AppendResponseResult(AppendResponseOutcome.Deleted);

                    if (!allowSubmittedOrDeleted && current.Status == ApplicationStatus.Submitted)
                        return new AppendResponseResult(AppendResponseOutcome.SubmittedNotAllowed);

                    return new AppendResponseResult(AppendResponseOutcome.NotFound);
                }

                var application = await DbContext.Applications
                    .AsNoTracking()
                    .Where(a => a.Id == applicationId)
                    .Select(a => new
                    {
                        a.ApplicationReference,
                        a.TemplateVersionId,
                        TemplateId = a.TemplateVersion != null ? a.TemplateVersion.TemplateId : null,
                        a.SourceRevision
                    })
                    .SingleAsync(cancellationToken);

                applicationReference = application.ApplicationReference;
                templateId = application.TemplateId;
                response.AssignCreatedAtRevision(application.SourceRevision);
                DbContext.ApplicationResponses.Add(response);

                if (beforeCommit is not null)
                {
                    await beforeCommit(
                        new ResponseVersionAppended(
                            applicationId,
                            response.Id!,
                            application.SourceRevision,
                            application.TemplateVersionId,
                            application.TemplateId),
                        cancellationToken);
                }

                await DbContext.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                DbContext.ClearDeferredDomainEvents();
                throw;
            }
        }

        await DbContext.DispatchDeferredDomainEventsAsync(cancellationToken);

        return new AppendResponseResult(
            AppendResponseOutcome.Appended,
            applicationReference,
            response,
            templateId);
    }

    public async Task<ApplicationLifecycleMutationResult<T>> ExecuteWhileMutableAsync<T>(
        ApplicationId applicationId,
        bool allowSubmittedOrDeleted,
        Func<CancellationToken, Task<T>> mutation,
        CancellationToken cancellationToken)
    {
        T value;
        await using (var tx = await DbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                var lockQuery = DbContext.Applications.Where(a => a.Id == applicationId);
                if (!allowSubmittedOrDeleted)
                {
                    lockQuery = lockQuery.Where(a =>
                        a.Status != ApplicationStatus.Deleted
                        && a.DeletedOn == null
                        && a.Status != ApplicationStatus.Submitted);
                }

                // Acquires an exclusive row lock on the Application row without altering its Status or SourceRevision,
                // serializing file and contributor mutations against concurrent Submit/Delete transitions.
                var locked = await lockQuery.ExecuteUpdateAsync(
                    setters => setters.SetProperty(a => a.LastModifiedOn, a => a.LastModifiedOn),
                    cancellationToken);

                if (locked == 0)
                {
                    var current = await DbContext.Applications
                        .AsNoTracking()
                        .Where(a => a.Id == applicationId)
                        .Select(a => new { a.Status, a.DeletedOn })
                        .SingleOrDefaultAsync(cancellationToken);

                    await tx.RollbackAsync(cancellationToken);

                    if (current is null)
                        return new ApplicationLifecycleMutationResult<T>(ApplicationLifecycleOutcome.NotFound);

                    if (!allowSubmittedOrDeleted && (current.Status == ApplicationStatus.Deleted || current.DeletedOn is not null))
                        return new ApplicationLifecycleMutationResult<T>(ApplicationLifecycleOutcome.Deleted);

                    if (!allowSubmittedOrDeleted && current.Status == ApplicationStatus.Submitted)
                        return new ApplicationLifecycleMutationResult<T>(ApplicationLifecycleOutcome.SubmittedNotAllowed);

                    return new ApplicationLifecycleMutationResult<T>(ApplicationLifecycleOutcome.NotFound);
                }

                value = await mutation(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                DbContext.ClearDeferredDomainEvents();
                throw;
            }
        }

        // Dispatch domain events only after tx is committed and disposed (CurrentTransaction == null)
        // so external side effects (emails, ClamAV scan requests) never fire for uncommitted data.
        await DbContext.DispatchDeferredDomainEventsAsync(cancellationToken);

        return new ApplicationLifecycleMutationResult<T>(ApplicationLifecycleOutcome.Succeeded, value);
    }
}


