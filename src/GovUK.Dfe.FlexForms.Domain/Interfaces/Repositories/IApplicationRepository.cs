using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.ValueObjects;
using ApplicationId = GovUK.Dfe.FlexForms.Domain.ValueObjects.ApplicationId;

namespace GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;

/// <summary>
/// Aggregate-root repository for <see cref="Application"/>.
/// </summary>
public interface IApplicationRepository : IEaRepository<Application>
{
    /// <summary>
    /// Returns the latest response for the given application, or null when none exist.
    /// </summary>
    Task<ApplicationResponse?> GetLatestResponseAsync(
        ApplicationId applicationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the latest response for each application id (apps with no responses are omitted).
    /// </summary>
    Task<IReadOnlyDictionary<ApplicationId, ApplicationResponse>> GetLatestResponsesAsync(
        IReadOnlyCollection<ApplicationId> applicationIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Appends a new response version to an application and updates last-modified tracking,
    /// without loading the full aggregate graph (e.g. historic responses).
    /// Atomically increments <see cref="Application.SourceRevision"/> and stamps the response with it.
    /// <paramref name="beforeCommit"/> runs inside the same transaction, before anything is saved,
    /// so work it enlists (e.g. outbox messages) commits or rolls back with the response.
    /// Enforces deleted and submitted immutability atomically in the SQL update predicate when
    /// <paramref name="allowSubmittedOrDeleted"/> is <see langword="false"/> so a concurrent
    /// submission or deletion cannot be overwritten by a non-admin save.
    /// </summary>
    Task<AppendResponseResult> AppendResponseVersionAsync(
        ApplicationId applicationId,
        ApplicationResponse response,
        DateTime lastModifiedOn,
        UserId lastModifiedBy,
        CancellationToken cancellationToken,
        Func<ResponseVersionAppended, CancellationToken, Task>? beforeCommit = null,
        bool allowSubmittedOrDeleted = false);

    /// <summary>
    /// Executes <paramref name="mutation"/> inside a database transaction after atomically validating
    /// and write-locking the <see cref="Application"/> row against concurrent submission or deletion
    /// (when <paramref name="allowSubmittedOrDeleted"/> is <see langword="false"/>).
    /// </summary>
    Task<ApplicationLifecycleMutationResult<T>> ExecuteWhileMutableAsync<T>(
        ApplicationId applicationId,
        bool allowSubmittedOrDeleted,
        Func<CancellationToken, Task<T>> mutation,
        CancellationToken cancellationToken);
}

public enum AppendResponseOutcome
{
    Appended,
    NotFound,
    Deleted,
    SubmittedNotAllowed
}

public sealed record AppendResponseResult(
    AppendResponseOutcome Outcome,
    string? ApplicationReference = null,
    ApplicationResponse? Response = null,
    TemplateId? TemplateId = null);

public enum ApplicationLifecycleOutcome
{
    Succeeded,
    NotFound,
    Deleted,
    SubmittedNotAllowed
}

public sealed record ApplicationLifecycleMutationResult<T>(
    ApplicationLifecycleOutcome Outcome,
    T? Value = default);

/// <summary>A response version appended by <see cref="IApplicationRepository.AppendResponseVersionAsync"/>, before commit.</summary>
public sealed record ResponseVersionAppended(
    ApplicationId ApplicationId,
    ResponseId ResponseId,
    long SourceRevision,
    TemplateVersionId TemplateVersionId,
    TemplateId? TemplateId);
