using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;

namespace GovUK.Dfe.FlexForms.Domain.Services;

/// <summary>
/// Read-only, cross-tenant counts for the SuperAdmin Ledger dashboard. Reads every tenant EA database
/// (shared and isolated), one database at a time per connection, and never writes.
/// Implementations cache the result so dashboard refreshes do not hit the databases on every request.
/// </summary>
public interface IPlatformLedgerSnapshotSource
{
    /// <summary>
    /// Returns the cached snapshot when it is younger than <paramref name="maxAge"/>, otherwise builds a new one.
    /// Concurrent callers share one build.
    /// </summary>
    Task<PlatformLedgerSnapshot> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applications created and submitted per UTC day for every tenant between <paramref name="fromUtc"/>
    /// (inclusive) and <paramref name="toUtcExclusive"/>, for a custom date range. Cached per range for
    /// <paramref name="maxAge"/>; concurrent callers asking for the same range share one read.
    /// </summary>
    Task<LedgerActivity> GetActivityAsync(
        DateTime fromUtc,
        DateTime toUtcExclusive,
        TimeSpan maxAge,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Daily application activity for a custom range. Tenants whose database could not be read are in
/// <see cref="UnavailableTenantIds"/> and have no entry in <see cref="Tenants"/>.
/// </summary>
public sealed record LedgerActivity(
    DateTimeOffset GeneratedAtUtc,
    DateTime FromUtc,
    DateTime ToUtcExclusive,
    IReadOnlyDictionary<Guid, LedgerTenantActivity> Tenants,
    IReadOnlyList<Guid> UnavailableTenantIds);

/// <summary>Applications created, and submitted (by <c>LastModifiedOn</c>), per UTC day for one tenant.</summary>
public sealed record LedgerTenantActivity(
    Guid TenantId,
    IReadOnlyList<LedgerBucketCount> CreatedByDay,
    IReadOnlyList<LedgerBucketCount> SubmittedByDay);

/// <summary>
/// One point-in-time read of every tenant database.
/// </summary>
public sealed record PlatformLedgerSnapshot(
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<LedgerDatabaseSnapshot> Databases,
    IReadOnlyDictionary<Guid, LedgerTenantStats> Tenants);

/// <summary>
/// Reachability of one EA database. <see cref="Error"/> is a short, non-sensitive reason.
/// </summary>
public sealed record LedgerDatabaseSnapshot(
    int Number,
    IReadOnlyList<Guid> TenantIds,
    bool Reachable,
    int? LatencyMs,
    int? PendingOutboxMessages,
    DateTime? OldestOutboxMessageUtc,
    string? Error,
    string? LastMigration = null,
    int? PendingMigrations = null);

/// <summary>A count for one UTC bucket (a day or an hour).</summary>
public sealed record LedgerBucketCount(DateTime BucketStartUtc, int Count);

/// <summary>Tenant memberships with one role name and active flag.</summary>
public sealed record LedgerMembershipCount(string RoleName, bool IsActive, int Count);

/// <summary>A template owned by a tenant.</summary>
public sealed record LedgerTemplateStats(
    Guid TemplateId,
    string Name,
    bool IsLive,
    int VersionCount,
    string? LatestVersion,
    int OpenApplications);

/// <summary>
/// What the tenant's Web settings say about token refresh. Web crashes when
/// <c>TokenRefresh:TokenEndpoint</c> resolves empty.
/// </summary>
public enum LedgerTokenRefreshState
{
    /// <summary>The Web settings could not be read.</summary>
    Unknown = 0,

    /// <summary><c>TokenRefresh:TokenEndpoint</c> or <c>DfESignIn:Authority</c> is set.</summary>
    Configured = 1,

    /// <summary>Neither is set, so Web falls back to its host configuration.</summary>
    NotInTenantSettings = 2,

    /// <summary><c>TokenRefresh:TokenEndpoint</c> is present but blank, which Web does not replace.</summary>
    Blank = 3
}

/// <summary>
/// Counts for one tenant. When <see cref="DataAvailable"/> is false every count is empty.
/// Applications belong to a tenant through their template's <c>TenantId</c>; applications on
/// legacy templates with no tenant are not counted against any tenant.
/// </summary>
/// <param name="CreatedByDay">Applications created per UTC day for the last 60 days.</param>
/// <param name="SubmittedByDay">Submitted applications per UTC day of submission (<c>LastModifiedOn</c>) for the last 60 days.</param>
/// <param name="CreatedByHour">Applications created per UTC hour for the last 48 hours.</param>
/// <param name="SubmittedByHour">Submitted applications per UTC hour of submission for the last 48 hours.</param>
public sealed record LedgerTenantStats(
    Guid TenantId,
    bool DataAvailable,
    IReadOnlyList<LedgerMembershipCount> Memberships,
    IReadOnlyList<LedgerTemplateStats> Templates,
    IReadOnlyDictionary<ApplicationStatus, int> ApplicationsByStatus,
    IReadOnlyList<LedgerBucketCount> CreatedByDay,
    IReadOnlyList<LedgerBucketCount> SubmittedByDay,
    IReadOnlyList<LedgerBucketCount> CreatedByHour,
    IReadOnlyList<LedgerBucketCount> SubmittedByHour,
    DateTime? LastActivityUtc,
    IReadOnlyDictionary<FileValidationStatus, int> FilesByStatus,
    int FilesPendingOverThirtyMinutes,
    long FileStorageBytes,
    LedgerTokenRefreshState TokenRefresh)
{
    public static LedgerTenantStats Unavailable(Guid tenantId, LedgerTokenRefreshState tokenRefresh) => new(
        tenantId,
        DataAvailable: false,
        [],
        [],
        new Dictionary<ApplicationStatus, int>(),
        [],
        [],
        [],
        [],
        null,
        new Dictionary<FileValidationStatus, int>(),
        0,
        0,
        tokenRefresh);
}
