using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.TenantAdmin;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;

namespace GovUK.Dfe.FlexForms.Application.PlatformLedger;

/// <summary>
/// Pure rules that turn a <see cref="PlatformLedgerSnapshot"/> into the Ledger's DTOs: per-tenant
/// configuration checks (drawn from the known sign-in and data pitfalls) and the activity series.
/// </summary>
public static class LedgerAssessment
{
    public const string Pass = "Pass";
    public const string Warn = "Warn";
    public const string Fail = "Fail";

    public static readonly IReadOnlyList<string> Ranges = ["24h", "7d", "30d"];

    /// <summary>Default cache age; a manual refresh accepts a snapshot no older than <see cref="RefreshMaxAge"/>.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RefreshMaxAge = TimeSpan.FromSeconds(10);

    public static TimeSpan MaxAge(bool refresh) => refresh ? RefreshMaxAge : DefaultMaxAge;

    /// <summary>The <c>Range</c> an overview for a custom date range reports.</summary>
    public const string CustomRange = "custom";

    /// <summary>Longest custom range, in days (inclusive of both ends).</summary>
    public const int MaxCustomRangeDays = 366;

    /// <summary>
    /// Custom ranges are mostly history that no longer changes, so they are cached longer than the snapshot.
    /// A manual refresh still accepts nothing older than <see cref="RefreshMaxAge"/>.
    /// </summary>
    public static readonly TimeSpan CustomRangeMaxAge = TimeSpan.FromMinutes(5);

    public static TimeSpan CustomMaxAge(bool refresh) => refresh ? RefreshMaxAge : CustomRangeMaxAge;

    /// <summary>
    /// Null when <paramref name="from"/>..<paramref name="to"/> (UTC days, both inclusive) is a valid custom range,
    /// otherwise the message to return.
    /// </summary>
    public static string? ValidateCustomRange(DateOnly? from, DateOnly? to, DateOnly todayUtc)
    {
        if (from is null || to is null)
            return "A custom range needs both a from and a to date.";
        if (from > to)
            return "The from date must be on or before the to date.";
        if (to > todayUtc)
            return "The to date cannot be in the future.";
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxCustomRangeDays)
            return $"A custom range can be at most {MaxCustomRangeDays} days.";
        return null;
    }

    /// <summary>
    /// The UTC window to read for a custom range: the range itself plus the same number of days before it,
    /// for the comparison with the previous period.
    /// </summary>
    public static (DateTime FromUtc, DateTime ToUtcExclusive) CustomReadWindow(DateOnly from, DateOnly to)
    {
        var days = to.DayNumber - from.DayNumber + 1;
        return (ToUtc(from.AddDays(-days)), ToUtc(to.AddDays(1)));
    }

    /// <summary>
    /// Overview for a custom date range: platform totals from the snapshot, created and submitted per day
    /// from <paramref name="activity"/>, compared with the same number of days immediately before.
    /// </summary>
    public static LedgerOverviewDto CustomOverview(
        DateOnly from,
        DateOnly to,
        LedgerActivity activity,
        PlatformLedgerSnapshot snapshot,
        IReadOnlyCollection<TenantConfiguration> tenants)
    {
        var days = to.DayNumber - from.DayNumber + 1;
        var buckets = Enumerable.Range(0, days).Select(i => ToUtc(from.AddDays(i))).ToList();
        var previous = Enumerable.Range(0, days).Select(i => ToUtc(from.AddDays(i - days))).ToList();

        var created = Sum(activity.Tenants.Values.SelectMany(t => t.CreatedByDay));
        var submitted = Sum(activity.Tenants.Values.SelectMany(t => t.SubmittedByDay));

        var series = buckets
            .Select(b => new LedgerTimePointDto(new DateTimeOffset(b, TimeSpan.Zero), created.GetValueOrDefault(b), submitted.GetValueOrDefault(b)))
            .ToList();

        var available = snapshot.Tenants.Values.Where(t => t.DataAvailable).ToList();
        var unavailable = new HashSet<Guid>(activity.UnavailableTenantIds);
        unavailable.UnionWith(snapshot.Tenants.Values.Where(t => !t.DataAvailable).Select(t => t.TenantId));

        return new LedgerOverviewDto(
            CustomRange,
            activity.GeneratedAtUtc,
            tenants.Count,
            available.Sum(ActiveMembers),
            available.Sum(TenantAdmins),
            available.Sum(s => s.Templates.Count),
            available.Sum(s => s.Templates.Count(t => t.IsLive)),
            series.Sum(p => p.Created),
            series.Sum(p => p.Submitted),
            previous.Sum(b => created.GetValueOrDefault(b)),
            previous.Sum(b => submitted.GetValueOrDefault(b)),
            series,
            tenants.Where(t => unavailable.Contains(t.Id))
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    private static DateTime ToUtc(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    public static int ActiveMembers(LedgerTenantStats stats) =>
        stats.Memberships.Where(m => m.IsActive).Sum(m => m.Count);

    public static int TenantAdmins(LedgerTenantStats stats) =>
        stats.Memberships
            .Where(m => m.IsActive && string.Equals(m.RoleName, RoleNames.Admin, StringComparison.OrdinalIgnoreCase))
            .Sum(m => m.Count);

    /// <summary>
    /// Configuration and data checks for one tenant, in display order. Checks that need data are skipped
    /// when the tenant's database could not be read (the database check fails instead).
    /// </summary>
    public static IReadOnlyList<TenantHealthCheckDto> Checks(
        TenantConfiguration tenant,
        IReadOnlyList<string> hostnames,
        LedgerTenantStats stats)
    {
        var checks = new List<TenantHealthCheckDto>
        {
            stats.DataAvailable
                ? new("database", "Database reachable", Pass, "Counts loaded")
                : new("database", "Database reachable", Fail,
                    "Could not read this tenant's EA database. Its numbers are missing from the Ledger."),

            hostnames.Count > 0
                ? new("hostname", "Hostname mapping", Pass, string.Join(", ", hostnames))
                : new("hostname", "Hostname mapping", Fail,
                    "No hostname is mapped, so Web cannot resolve this tenant. Add one in TenantHostnames."),

            AuthSchemeCheck(tenant),
            AzureAdCheck(tenant),
            TokenRefreshCheck(stats.TokenRefresh),
        };

        if (stats.DataAvailable)
        {
            var admins = TenantAdmins(stats);
            checks.Add(admins > 0
                ? new("tenant-admin", "Has a tenant admin", Pass, $"{admins} active admin(s)")
                : new("tenant-admin", "Has a tenant admin", Fail,
                    "No active member has the tenant Admin role, so nobody in the tenant can manage users or templates. Assign one in User Manager."));

            var live = stats.Templates.Count(t => t.IsLive);
            checks.Add(live > 0
                ? new("live-template", "Live template", Pass, $"{live} of {stats.Templates.Count} live")
                : new("live-template", "Live template", Warn,
                    "No template is live, so applicants have nothing to start. Publish one in Template Manager."));

            checks.Add(stats.FilesPendingOverThirtyMinutes == 0
                ? new("file-scans", "File scans", Pass, "No file has waited over 30 minutes")
                : new("file-scans", "File scans", Warn,
                    $"{stats.FilesPendingOverThirtyMinutes} file(s) have waited over 30 minutes for a scan or validation result. Check the file scanner and the file-scanner-requests queue."));
        }

        return checks;
    }

    public static IReadOnlyList<LedgerIssueDto> Issues(IEnumerable<TenantHealthCheckDto> checks) =>
        checks
            .Where(c => c.Status != Pass)
            .OrderBy(c => c.Status == Fail ? 0 : 1)
            .Select(c => new LedgerIssueDto(c.Status, c.Code, IssueTitle(c), c.Detail))
            .ToList();

    public static string Overall(IEnumerable<TenantHealthCheckDto> checks)
    {
        var list = checks.ToList();
        return list.Any(c => c.Status == Fail) ? Fail
            : list.Any(c => c.Status == Warn) ? Warn
            : Pass;
    }

    private static string IssueTitle(TenantHealthCheckDto check) => check.Code switch
    {
        "database" => "Tenant database could not be read",
        "hostname" => "No hostname mapped",
        "auth-scheme" => "No interactive sign-in scheme",
        "azuread" => "AzureAd setting incomplete",
        "token-refresh" => check.Status == Fail ? "TokenRefresh:TokenEndpoint is blank" : "Token refresh endpoint not in tenant settings",
        "tenant-admin" => "Tenant has no admin",
        "live-template" => "No live template",
        "file-scans" => "Files waiting for a scan",
        _ => check.Label
    };

    private static TenantHealthCheckDto AuthSchemeCheck(TenantConfiguration tenant)
    {
        var scheme = TenantInteractiveAuthSchemeResolver.ResolveSchemeName(tenant.Settings);
        return string.IsNullOrWhiteSpace(scheme)
            ? new("auth-scheme", "Interactive auth scheme", Fail, "No interactive sign-in scheme resolves from the tenant settings.")
            : new("auth-scheme", "Interactive auth scheme", Pass, $"Active scheme: {scheme}");
    }

    /// <summary>
    /// Token exchange only accepts Web's service token when the tenant has an AzureAd provider with an
    /// issuer (or Entra tenant id) and an audience (or client id). See known pitfall 34.
    /// </summary>
    private static TenantHealthCheckDto AzureAdCheck(TenantConfiguration tenant)
    {
        var settings = tenant.Settings;
        var hasAudience = !string.IsNullOrWhiteSpace(settings["AzureAd:Audience"])
            || !string.IsNullOrWhiteSpace(settings["AzureAd:ClientId"]);
        var hasIssuer = !string.IsNullOrWhiteSpace(settings["AzureAd:Issuer"])
            || !string.IsNullOrWhiteSpace(settings["AzureAd:TenantId"]);

        return hasAudience && hasIssuer
            ? new("azuread", "AzureAd service audience", Pass, "Issuer and audience set")
            : new("azuread", "AzureAd service audience", Fail,
                "AzureAd needs a TenantId (or Issuer) and a ClientId (or Audience) on Api or Shared. Without it token exchange rejects Web, so nobody can sign in.");
    }

    private static TenantHealthCheckDto TokenRefreshCheck(LedgerTokenRefreshState state) => state switch
    {
        LedgerTokenRefreshState.Configured =>
            new("token-refresh", "Token refresh endpoint", Pass, "Set in the tenant's Web settings"),
        LedgerTokenRefreshState.Blank =>
            new("token-refresh", "Token refresh endpoint", Fail,
                "TokenRefresh:TokenEndpoint is present but blank. Web keeps the blank value and fails to start sign-in for this tenant. Set it or remove the key (Target Web)."),
        LedgerTokenRefreshState.NotInTenantSettings =>
            new("token-refresh", "Token refresh endpoint", Warn,
                "Neither TokenRefresh:TokenEndpoint nor DfESignIn:Authority is in the tenant's Web settings. Unless Web's host configuration supplies one, sign-in fails."),
        _ =>
            new("token-refresh", "Token refresh endpoint", Warn, "The tenant's Web settings could not be read."),
    };

    /// <summary>
    /// Buckets for a range, oldest first: 24 hours for <c>24h</c>, otherwise one per UTC day ending today.
    /// </summary>
    public static IReadOnlyList<DateTime> Buckets(string range, DateTime nowUtc, bool previous = false)
    {
        if (range == "24h")
        {
            var hour = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
            var end = previous ? hour.AddHours(-24) : hour;
            return Enumerable.Range(0, 24).Select(i => end.AddHours(i - 23)).ToList();
        }

        var days = range == "30d" ? 30 : 7;
        var today = DateTime.SpecifyKind(nowUtc.Date, DateTimeKind.Utc);
        var last = previous ? today.AddDays(-days) : today;
        return Enumerable.Range(0, days).Select(i => last.AddDays(i - (days - 1))).ToList();
    }

    public static LedgerOverviewDto Overview(
        string range,
        PlatformLedgerSnapshot snapshot,
        IReadOnlyCollection<TenantConfiguration> tenants,
        DateTime nowUtc)
    {
        var available = snapshot.Tenants.Values.Where(t => t.DataAvailable).ToList();
        var hourly = range == "24h";

        IEnumerable<LedgerBucketCount> Created(LedgerTenantStats s) => hourly ? s.CreatedByHour : s.CreatedByDay;
        IEnumerable<LedgerBucketCount> Submitted(LedgerTenantStats s) => hourly ? s.SubmittedByHour : s.SubmittedByDay;

        var created = Sum(available.SelectMany(Created));
        var submitted = Sum(available.SelectMany(Submitted));

        var buckets = Buckets(range, nowUtc);
        var previous = Buckets(range, nowUtc, previous: true);

        var series = buckets
            .Select(b => new LedgerTimePointDto(
                new DateTimeOffset(b, TimeSpan.Zero),
                created.GetValueOrDefault(b),
                submitted.GetValueOrDefault(b)))
            .ToList();

        return new LedgerOverviewDto(
            range,
            snapshot.GeneratedAtUtc,
            tenants.Count,
            available.Sum(ActiveMembers),
            available.Sum(TenantAdmins),
            available.Sum(s => s.Templates.Count),
            available.Sum(s => s.Templates.Count(t => t.IsLive)),
            series.Sum(p => p.Created),
            series.Sum(p => p.Submitted),
            previous.Sum(b => created.GetValueOrDefault(b)),
            previous.Sum(b => submitted.GetValueOrDefault(b)),
            series,
            tenants.Where(t => snapshot.Tenants.TryGetValue(t.Id, out var s) && !s.DataAvailable)
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    /// <summary>Applications created per day for the last 14 UTC days, oldest first.</summary>
    public static IReadOnlyList<int> DailyLast14(LedgerTenantStats stats, DateTime nowUtc)
    {
        var byDay = Sum(stats.CreatedByDay);
        var today = DateTime.SpecifyKind(nowUtc.Date, DateTimeKind.Utc);
        return Enumerable.Range(0, 14).Select(i => byDay.GetValueOrDefault(today.AddDays(i - 13))).ToList();
    }

    public static int CreatedLast30Days(LedgerTenantStats stats, DateTime nowUtc)
    {
        var since = DateTime.SpecifyKind(nowUtc.Date, DateTimeKind.Utc).AddDays(-29);
        return stats.CreatedByDay.Where(b => b.BucketStartUtc >= since).Sum(b => b.Count);
    }

    public static IReadOnlyList<LedgerCountDto> ApplicationsByStatus(LedgerTenantStats stats) =>
        new[] { ApplicationStatus.Created, ApplicationStatus.InProgress, ApplicationStatus.Submitted, ApplicationStatus.Deleted }
            .Select(s => new LedgerCountDto(StatusLabel(s), stats.ApplicationsByStatus.GetValueOrDefault(s)))
            .ToList();

    public static IReadOnlyList<LedgerCountDto> FilesByStatus(LedgerTenantStats stats) =>
        new[] { FileValidationStatus.NotRequired, FileValidationStatus.Pending, FileValidationStatus.Passed, FileValidationStatus.Failed }
            .Select(s => new LedgerCountDto(FileLabel(s), stats.FilesByStatus.GetValueOrDefault(s)))
            .ToList();

    public static IReadOnlyList<LedgerCountDto> MembersByRole(LedgerTenantStats stats) =>
        stats.Memberships
            .Where(m => m.IsActive)
            .GroupBy(m => m.RoleName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new LedgerCountDto(g.Key, g.Sum(m => m.Count)))
            .OrderByDescending(c => string.Equals(c.Label, RoleNames.Admin, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.Count)
            .ToList();

    private static string StatusLabel(ApplicationStatus status) => status switch
    {
        ApplicationStatus.Created => "Created",
        ApplicationStatus.InProgress => "In progress",
        ApplicationStatus.Submitted => "Submitted",
        ApplicationStatus.Deleted => "Deleted",
        _ => status.ToString()
    };

    private static string FileLabel(FileValidationStatus status) => status switch
    {
        FileValidationStatus.NotRequired => "No check needed",
        FileValidationStatus.Pending => "Pending",
        FileValidationStatus.Passed => "Passed",
        FileValidationStatus.Failed => "Failed",
        _ => status.ToString()
    };

    private static Dictionary<DateTime, int> Sum(IEnumerable<LedgerBucketCount> counts) =>
        counts.GroupBy(c => c.BucketStartUtc).ToDictionary(g => g.Key, g => g.Sum(c => c.Count));
}
