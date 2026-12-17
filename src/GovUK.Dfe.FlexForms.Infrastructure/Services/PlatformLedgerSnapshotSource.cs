using System.Diagnostics;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using GovUK.Dfe.FlexForms.Infrastructure.Database;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services;

/// <summary>
/// Builds the SuperAdmin Ledger snapshot. Tenants are grouped by EA connection string, so tenants that
/// share a database cost one set of grouped <c>COUNT</c> queries. Each database is read in its own DI scope
/// with the tenant context set (the EA DbContext takes its connection from the current tenant), with no
/// change tracking, a time limit, and at most <see cref="MaxParallelDatabases"/> databases at once.
/// A database that fails is reported as unreachable; it never fails the whole snapshot.
/// The result is cached in memory per replica; concurrent callers share one build.
/// </summary>
public sealed class PlatformLedgerSnapshotSource(
    IServiceScopeFactory scopeFactory,
    ITenantConfigurationProvider tenantProvider,
    ILogger<PlatformLedgerSnapshotSource> logger) : IPlatformLedgerSnapshotSource
{
    private const string ConnectionStringName = "DefaultConnection";
    internal const int MaxParallelDatabases = 4;
    internal static readonly TimeSpan DatabaseTimeout = TimeSpan.FromSeconds(20);
    internal const int DayWindow = 60;
    internal const int HourWindow = 48;

    /// <summary>Custom-range results kept per replica; the oldest is dropped beyond this.</summary>
    internal const int MaxCachedRanges = 16;

    private readonly object _gate = new();
    private PlatformLedgerSnapshot? _cached;
    private Task<PlatformLedgerSnapshot>? _building;

    // Custom ranges: one cache entry and at most one running read per range. Every range read shares
    // one throttle, so several people picking different ranges still use at most MaxParallelDatabases
    // connections between them.
    private readonly Dictionary<(DateTime From, DateTime To), LedgerActivity> _activity = new();
    private readonly Dictionary<(DateTime From, DateTime To), Task<LedgerActivity>> _activityBuilding = new();
    private readonly SemaphoreSlim _activityThrottle = new(MaxParallelDatabases);

    public Task<PlatformLedgerSnapshot> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        Task<PlatformLedgerSnapshot> build;
        lock (_gate)
        {
            if (_cached is { } cached && DateTimeOffset.UtcNow - cached.GeneratedAtUtc < maxAge)
                return Task.FromResult(cached);

            // Join a build that is already running rather than starting another.
            _building ??= BuildAndStoreAsync();
            build = _building;
        }

        // The shared build is not cancelled by one caller going away; that caller just stops waiting.
        return build.WaitAsync(cancellationToken);
    }

    private async Task<PlatformLedgerSnapshot> BuildAndStoreAsync()
    {
        try
        {
            var snapshot = await BuildAsync(CancellationToken.None);
            lock (_gate)
            {
                _cached = snapshot;
            }
            return snapshot;
        }
        finally
        {
            lock (_gate)
            {
                _building = null;
            }
        }
    }

    internal async Task<PlatformLedgerSnapshot> BuildAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var tenants = tenantProvider.GetAllTenants();
        var groups = GroupByDatabase(tenants);

        using var throttle = new SemaphoreSlim(MaxParallelDatabases);
        var reads = groups.Select(async (group, index) =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                return await ReadDatabaseAsync(index + 1, group, now, cancellationToken);
            }
            finally
            {
                throttle.Release();
            }
        }).ToList();

        var results = await Task.WhenAll(reads);

        var stats = new Dictionary<Guid, LedgerTenantStats>();
        foreach (var result in results)
        {
            foreach (var tenantStats in result.Tenants)
                stats[tenantStats.TenantId] = tenantStats;
        }

        logger.LogInformation(
            "Built Ledger snapshot for {TenantCount} tenants across {DatabaseCount} databases in {ElapsedMs} ms",
            tenants.Count, groups.Count, started.ElapsedMilliseconds);

        return new PlatformLedgerSnapshot(
            DateTimeOffset.UtcNow,
            results.Select(r => r.Database).ToList(),
            stats);
    }

    /// <summary>
    /// Tenants grouped by EA connection string. Tenants without their own connection string form one group,
    /// read through whatever the DI registration gives them (in production that throws and the group is
    /// reported unreachable).
    /// </summary>
    private static List<List<TenantConfiguration>> GroupByDatabase(IReadOnlyCollection<TenantConfiguration> tenants) =>
        tenants
            .Select(t => (Tenant: t, Connection: t.GetConnectionString(ConnectionStringName) ?? string.Empty))
            .GroupBy(x => x.Connection, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Select(x => x.Tenant).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList())
            .OrderBy(g => g[0].Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public Task<LedgerActivity> GetActivityAsync(
        DateTime fromUtc,
        DateTime toUtcExclusive,
        TimeSpan maxAge,
        CancellationToken cancellationToken = default)
    {
        var key = (DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), DateTime.SpecifyKind(toUtcExclusive, DateTimeKind.Utc));
        Task<LedgerActivity> build;
        lock (_gate)
        {
            if (_activity.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.GeneratedAtUtc < maxAge)
                return Task.FromResult(cached);

            if (!_activityBuilding.TryGetValue(key, out build!))
            {
                build = BuildAndStoreActivityAsync(key);
                _activityBuilding[key] = build;
            }
        }

        return build.WaitAsync(cancellationToken);
    }

    private async Task<LedgerActivity> BuildAndStoreActivityAsync((DateTime From, DateTime To) key)
    {
        // Leave the caller's lock before doing any work.
        await Task.Yield();
        try
        {
            var activity = await BuildActivityAsync(key.From, key.To, CancellationToken.None);
            lock (_gate)
            {
                _activity[key] = activity;
                while (_activity.Count > MaxCachedRanges)
                    _activity.Remove(_activity.MinBy(e => e.Value.GeneratedAtUtc).Key);
            }
            return activity;
        }
        finally
        {
            lock (_gate)
            {
                _activityBuilding.Remove(key);
            }
        }
    }

    internal async Task<LedgerActivity> BuildActivityAsync(DateTime fromUtc, DateTime toUtcExclusive, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var groups = GroupByDatabase(tenantProvider.GetAllTenants());

        var reads = groups.Select(async (group, index) =>
        {
            await _activityThrottle.WaitAsync(cancellationToken);
            try
            {
                return await ReadActivityAsync(index + 1, group, fromUtc, toUtcExclusive, cancellationToken);
            }
            finally
            {
                _activityThrottle.Release();
            }
        }).ToList();

        var results = await Task.WhenAll(reads);

        var tenants = new Dictionary<Guid, LedgerTenantActivity>();
        var unavailable = new List<Guid>();
        foreach (var (group, result) in groups.Zip(results))
        {
            if (result is null)
            {
                unavailable.AddRange(group.Select(t => t.Id));
                continue;
            }

            foreach (var activity in result)
                tenants[activity.TenantId] = activity;
        }

        logger.LogInformation(
            "Read Ledger activity {From:yyyy-MM-dd} to {To:yyyy-MM-dd} across {DatabaseCount} databases in {ElapsedMs} ms",
            fromUtc, toUtcExclusive, groups.Count, started.ElapsedMilliseconds);

        return new LedgerActivity(DateTimeOffset.UtcNow, fromUtc, toUtcExclusive, tenants, unavailable);
    }

    /// <summary>Daily created and submitted counts for one database's tenants, or null when it cannot be read.</summary>
    private async Task<IReadOnlyList<LedgerTenantActivity>?> ReadActivityAsync(
        int number,
        IReadOnlyList<TenantConfiguration> group,
        DateTime fromUtc,
        DateTime toUtcExclusive,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DatabaseTimeout);

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().CurrentTenant = group[0];
            var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();

            var created = await db.Applications.AsNoTracking()
                .Where(a => a.CreatedOn >= fromUtc && a.CreatedOn < toUtcExclusive)
                .GroupBy(a => new { a.TemplateVersion!.Template!.TenantId, Day = a.CreatedOn.Date })
                .Select(g => new { g.Key.TenantId, g.Key.Day, Count = g.Count() })
                .ToListAsync(timeout.Token);

            var submitted = await db.Applications.AsNoTracking()
                .Where(a => a.Status == ApplicationStatus.Submitted
                    && a.LastModifiedOn >= fromUtc && a.LastModifiedOn < toUtcExclusive)
                .GroupBy(a => new { a.TemplateVersion!.Template!.TenantId, Day = a.LastModifiedOn!.Value.Date })
                .Select(g => new { g.Key.TenantId, g.Key.Day, Count = g.Count() })
                .ToListAsync(timeout.Token);

            return group.Select(t => new LedgerTenantActivity(
                    t.Id,
                    created.Where(x => x.TenantId == t.Id).Select(x => new LedgerBucketCount(Utc(x.Day), x.Count)).ToList(),
                    submitted.Where(x => x.TenantId == t.Id).Select(x => new LedgerBucketCount(Utc(x.Day), x.Count)).ToList()))
                .ToList();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Ledger activity read of database {DatabaseNumber} timed out after {Timeout}", number, DatabaseTimeout);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Ledger activity read of database {DatabaseNumber} failed", number);
            return null;
        }
    }

    private async Task<(LedgerDatabaseSnapshot Database, IReadOnlyList<LedgerTenantStats> Tenants)> ReadDatabaseAsync(
        int number,
        IReadOnlyList<TenantConfiguration> group,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var tenantIds = group.Select(t => t.Id).ToList();
        var tokenRefresh = new Dictionary<Guid, LedgerTokenRefreshState>();
        foreach (var tenant in group)
            tokenRefresh[tenant.Id] = await ReadTokenRefreshStateAsync(tenant.Id, cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DatabaseTimeout);

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().CurrentTenant = group[0];
            var db = scope.ServiceProvider.GetRequiredService<ExternalApplicationsContext>();

            var ping = Stopwatch.StartNew();
            if (!await db.Database.CanConnectAsync(timeout.Token))
            {
                return Unreachable(number, tenantIds, tokenRefresh, "Could not connect");
            }
            var latencyMs = (int)ping.ElapsedMilliseconds;

            var stats = await ReadTenantStatsAsync(db, tenantIds, tokenRefresh, now, timeout.Token);
            var (pending, oldest) = await ReadOutboxAsync(db, number, timeout.Token);
            var (lastMigration, pendingMigrations) = await ReadMigrationsAsync(db, number, timeout.Token);

            return (new LedgerDatabaseSnapshot(number, tenantIds, true, latencyMs, pending, oldest, null, lastMigration, pendingMigrations), stats);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Ledger read of database {DatabaseNumber} timed out after {Timeout}", number, DatabaseTimeout);
            return Unreachable(number, tenantIds, tokenRefresh, "Timed out");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Log the detail; return only a generic reason so no server name reaches the dashboard.
            logger.LogError(ex, "Ledger read of database {DatabaseNumber} failed", number);
            return Unreachable(number, tenantIds, tokenRefresh, "Query failed");
        }
    }

    /// <summary>
    /// The newest migration applied to this database and how many this build has that it lacks. Every tenant
    /// database, isolated ones included, must be migrated; a pending count here means one was missed.
    /// </summary>
    private async Task<(string? Last, int? Pending)> ReadMigrationsAsync(ExternalApplicationsContext db, int number, CancellationToken ct)
    {
        try
        {
            var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var known = db.Database.GetMigrations().ToList();
            return (applied.Order(StringComparer.Ordinal).LastOrDefault(), known.Count(m => !applied.Contains(m)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ledger could not read the migrations of database {DatabaseNumber}", number);
            return (null, null);
        }
    }

    private static (LedgerDatabaseSnapshot, IReadOnlyList<LedgerTenantStats>) Unreachable(
        int number,
        IReadOnlyList<Guid> tenantIds,
        IReadOnlyDictionary<Guid, LedgerTokenRefreshState> tokenRefresh,
        string reason) =>
        (new LedgerDatabaseSnapshot(number, tenantIds, false, null, null, null, reason),
            tenantIds.Select(id => LedgerTenantStats.Unavailable(id, tokenRefresh[id])).ToList());

    private static async Task<IReadOnlyList<LedgerTenantStats>> ReadTenantStatsAsync(
        ExternalApplicationsContext db,
        IReadOnlyList<Guid> tenantIds,
        IReadOnlyDictionary<Guid, LedgerTokenRefreshState> tokenRefresh,
        DateTime now,
        CancellationToken ct)
    {
        // Every query groups the whole database by tenant; rows for tenants outside this group are ignored.
        var memberships = await db.TenantMemberships.AsNoTracking()
            .GroupBy(m => new { m.TenantId, RoleName = m.Role!.Name, m.IsActive })
            .Select(g => new { g.Key.TenantId, g.Key.RoleName, g.Key.IsActive, Count = g.Count() })
            .ToListAsync(ct);

        var templates = await db.Templates.AsNoTracking()
            .Where(t => t.TenantId != null)
            .Select(t => new { TemplateId = t.Id!.Value, t.Name, TenantId = t.TenantId!.Value, t.IsLive })
            .ToListAsync(ct);

        var versions = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Template!.TenantId != null)
            .Select(v => new { TemplateId = v.TemplateId.Value, v.VersionNumber, v.CreatedOn })
            .ToListAsync(ct);

        var byStatus = await db.Applications.AsNoTracking()
            .GroupBy(a => new { a.TemplateVersion!.Template!.TenantId, a.Status })
            .Select(g => new { g.Key.TenantId, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);

        var openByTemplate = await db.Applications.AsNoTracking()
            .Where(a => a.Status == null
                || (a.Status != ApplicationStatus.Submitted && a.Status != ApplicationStatus.Deleted))
            .GroupBy(a => a.TemplateVersion!.TemplateId)
            .Select(g => new { TemplateId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var daySince = now.Date.AddDays(-(DayWindow - 1));
        var createdByDay = await db.Applications.AsNoTracking()
            .Where(a => a.CreatedOn >= daySince)
            .GroupBy(a => new { a.TemplateVersion!.Template!.TenantId, Day = a.CreatedOn.Date })
            .Select(g => new { g.Key.TenantId, g.Key.Day, Count = g.Count() })
            .ToListAsync(ct);

        var submittedByDay = await db.Applications.AsNoTracking()
            .Where(a => a.Status == ApplicationStatus.Submitted && a.LastModifiedOn >= daySince)
            .GroupBy(a => new { a.TemplateVersion!.Template!.TenantId, Day = a.LastModifiedOn!.Value.Date })
            .Select(g => new { g.Key.TenantId, g.Key.Day, Count = g.Count() })
            .ToListAsync(ct);

        var hourSince = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc)
            .AddHours(-(HourWindow - 1));
        var createdByHour = await db.Applications.AsNoTracking()
            .Where(a => a.CreatedOn >= hourSince)
            .GroupBy(a => new { a.TemplateVersion!.Template!.TenantId, Day = a.CreatedOn.Date, a.CreatedOn.Hour })
            .Select(g => new { g.Key.TenantId, g.Key.Day, g.Key.Hour, Count = g.Count() })
            .ToListAsync(ct);

        var submittedByHour = await db.Applications.AsNoTracking()
            .Where(a => a.Status == ApplicationStatus.Submitted && a.LastModifiedOn >= hourSince)
            .GroupBy(a => new
            {
                a.TemplateVersion!.Template!.TenantId,
                Day = a.LastModifiedOn!.Value.Date,
                a.LastModifiedOn!.Value.Hour
            })
            .Select(g => new { g.Key.TenantId, g.Key.Day, g.Key.Hour, Count = g.Count() })
            .ToListAsync(ct);

        var lastActivity = await db.Applications.AsNoTracking()
            .GroupBy(a => a.TemplateVersion!.Template!.TenantId)
            .Select(g => new { TenantId = g.Key, Created = g.Max(a => a.CreatedOn), Modified = g.Max(a => a.LastModifiedOn) })
            .ToListAsync(ct);

        var files = await db.Files.AsNoTracking()
            .GroupBy(f => new { f.Application!.TemplateVersion!.Template!.TenantId, f.ValidationStatus })
            .Select(g => new { g.Key.TenantId, g.Key.ValidationStatus, Count = g.Count(), Bytes = g.Sum(f => f.FileSize) })
            .ToListAsync(ct);

        var pendingSince = now.AddMinutes(-30);
        var stuckFiles = await db.Files.AsNoTracking()
            .Where(f => f.ValidationStatus == FileValidationStatus.Pending && f.UploadedOn < pendingSince)
            .GroupBy(f => f.Application!.TemplateVersion!.Template!.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var openCounts = openByTemplate.ToDictionary(x => x.TemplateId.Value, x => x.Count);
        var versionsByTemplate = versions.GroupBy(v => v.TemplateId).ToDictionary(g => g.Key, g => g.ToList());

        return tenantIds.Select(tenantId =>
        {
            var tenantTemplates = templates
                .Where(t => t.TenantId == tenantId)
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .Select(t =>
                {
                    var tv = versionsByTemplate.GetValueOrDefault(t.TemplateId) ?? [];
                    return new LedgerTemplateStats(
                        t.TemplateId,
                        t.Name,
                        t.IsLive,
                        tv.Count,
                        tv.OrderByDescending(v => v.CreatedOn).Select(v => v.VersionNumber).FirstOrDefault(),
                        openCounts.GetValueOrDefault(t.TemplateId));
                })
                .ToList();

            var activity = lastActivity.FirstOrDefault(x => x.TenantId == tenantId);
            DateTime? last = activity is null
                ? null
                : activity.Modified is { } modified && modified > activity.Created ? modified : activity.Created;

            return new LedgerTenantStats(
                tenantId,
                DataAvailable: true,
                memberships.Where(m => m.TenantId == tenantId)
                    .Select(m => new LedgerMembershipCount(m.RoleName, m.IsActive, m.Count)).ToList(),
                tenantTemplates,
                byStatus.Where(x => x.TenantId == tenantId)
                    .GroupBy(x => x.Status ?? ApplicationStatus.Created)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Count)),
                createdByDay.Where(x => x.TenantId == tenantId)
                    .Select(x => new LedgerBucketCount(Utc(x.Day), x.Count)).ToList(),
                submittedByDay.Where(x => x.TenantId == tenantId)
                    .Select(x => new LedgerBucketCount(Utc(x.Day), x.Count)).ToList(),
                createdByHour.Where(x => x.TenantId == tenantId)
                    .Select(x => new LedgerBucketCount(Utc(x.Day).AddHours(x.Hour), x.Count)).ToList(),
                submittedByHour.Where(x => x.TenantId == tenantId)
                    .Select(x => new LedgerBucketCount(Utc(x.Day).AddHours(x.Hour), x.Count)).ToList(),
                last is { } l ? Utc(l) : null,
                files.Where(x => x.TenantId == tenantId)
                    .GroupBy(x => x.ValidationStatus)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Count)),
                stuckFiles.Where(x => x.TenantId == tenantId).Sum(x => x.Count),
                files.Where(x => x.TenantId == tenantId).Sum(x => x.Bytes),
                tokenRefresh[tenantId]);
        }).ToList();
    }

    private async Task<(int? Pending, DateTime? Oldest)> ReadOutboxAsync(
        ExternalApplicationsContext db,
        int number,
        CancellationToken ct)
    {
        try
        {
            var outbox = db.Set<OutboxMessage>().AsNoTracking();
            var pending = await outbox.CountAsync(ct);
            DateTime? oldest = pending == 0 ? null : await outbox.MinAsync(m => (DateTime?)m.SentTime, ct);
            return (pending, oldest is { } o ? Utc(o) : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A database missing the outbox tables has not had the EA migrations (known pitfall 5).
            logger.LogWarning(ex, "Could not read the outbox of database {DatabaseNumber}", number);
            return (null, null);
        }
    }

    private async Task<LedgerTokenRefreshState> ReadTokenRefreshStateAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var reader = scope.ServiceProvider.GetService<ITenantSettingsReader>();
            if (reader is null)
                return LedgerTokenRefreshState.Unknown;

            var web = await reader.GetConfigurationAsync(tenantId, "Web", ct);
            return web is null ? LedgerTokenRefreshState.Unknown : ClassifyTokenRefresh(web.Configuration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read Web settings for tenant {TenantId}", tenantId);
            return LedgerTokenRefreshState.Unknown;
        }
    }

    /// <summary>
    /// Mirrors Web's <c>TenantTokenRefreshOptionsAccessor</c>: a blank <c>TokenRefresh:TokenEndpoint</c> is kept
    /// (it is only filled from <c>DfESignIn:Authority</c> when null), so it fails validation.
    /// </summary>
    public static LedgerTokenRefreshState ClassifyTokenRefresh(IReadOnlyDictionary<string, string?> settings)
    {
        string? Find(string key, out bool present)
        {
            foreach (var (k, v) in settings)
            {
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    present = true;
                    return v;
                }
            }

            present = false;
            return null;
        }

        var endpoint = Find("TokenRefresh:TokenEndpoint", out var endpointPresent);
        if (endpointPresent && string.IsNullOrWhiteSpace(endpoint))
            return LedgerTokenRefreshState.Blank;

        var authority = Find("DfESignIn:Authority", out _);
        return !string.IsNullOrWhiteSpace(endpoint) || !string.IsNullOrWhiteSpace(authority)
            ? LedgerTokenRefreshState.Configured
            : LedgerTokenRefreshState.NotInTenantSettings;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
