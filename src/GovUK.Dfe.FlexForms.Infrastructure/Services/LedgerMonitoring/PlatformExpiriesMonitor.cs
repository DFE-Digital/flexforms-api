using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Azure.Core;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Services;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Things that stop working on a known date, for the Ledger: TLS certificates on every tenant hostname, client
/// secrets and certificates of the tenants' Entra app registrations (Microsoft Graph), and the API's Data
/// Protection key ring. Read-only. Never returns a secret: only names, hints Entra itself shows, and dates.
/// </summary>
public sealed partial class PlatformExpiriesMonitor(
    HttpClient http,
    ILedgerAzureCredential credential,
    ITenantConfigurationProvider tenants,
    IServiceProvider services,
    IOptions<LedgerMonitoringOptions> options,
    ILogger<PlatformExpiriesMonitor> logger) : IPlatformExpiriesMonitor
{
    internal const string GraphScope = "https://graph.microsoft.com/.default";
    internal const string GraphBase = "https://graph.microsoft.com/v1.0";

    /// <summary>Data Protection renews its key 2 days before expiry; a key this close to expiry means renewal is failing.</summary>
    public static readonly TimeSpan KeyRingFail = TimeSpan.FromDays(2);
    public static readonly TimeSpan KeyRingWarn = TimeSpan.FromDays(7);

    private readonly LedgerResultCache<LedgerExpiriesDto> _cache = new(d => d.GeneratedAtUtc, 1);

    public Task<LedgerExpiriesDto> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        _cache.GetAsync("all", maxAge, ReadAsync, cancellationToken);

    internal async Task<LedgerExpiriesDto> ReadAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var certificates = ReadCertificatesAsync(now, cancellationToken);
        var apps = ReadAppRegistrationsAsync(now, cancellationToken);
        var keys = Task.FromResult(ReadKeyRing(now));
        await Task.WhenAll(certificates, apps, keys);

        var sources = new List<LedgerSourceStateDto>();
        var items = new List<LedgerExpiryDto>();
        foreach (var (state, found) in new[] { await certificates, await apps, await keys })
        {
            sources.Add(state);
            items.AddRange(found);
        }

        return new LedgerExpiriesDto(now, sources, items
            .OrderBy(i => i.Status == LedgerMonitoringAssessment.Fail ? 0 : i.Status == LedgerMonitoringAssessment.Warn ? 1 : 2)
            .ThenBy(i => i.ExpiresUtc ?? DateTimeOffset.MinValue)
            .ToList());
    }

    internal LedgerExpiryDto Item(string kind, string name, string? detail, DateTimeOffset? expires, DateTimeOffset now, bool invalid = false)
    {
        var settings = options.Value.Expiries;
        int? days = expires is { } e ? (int)Math.Floor((e - now).TotalDays) : null;
        var status = invalid || expires is null || days < settings.FailDays ? LedgerMonitoringAssessment.Fail
            : days < settings.WarnDays ? LedgerMonitoringAssessment.Warn
            : LedgerMonitoringAssessment.Pass;
        return new LedgerExpiryDto(kind, name, detail, expires, days, status);
    }

    // ---------- TLS certificates ----------

    internal IReadOnlyList<string> Hostnames()
    {
        var hosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in tenants.GetAllTenants())
        {
            foreach (var origin in tenant.FrontendOrigins)
            {
                if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && !uri.IsLoopback
                    && !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                    hosts.Add(uri.Host);
            }
        }
        foreach (var host in options.Value.Expiries.Hostnames.Where(h => !string.IsNullOrWhiteSpace(h)))
            hosts.Add(host.Trim());
        return hosts.ToList();
    }

    private async Task<(LedgerSourceStateDto, IReadOnlyList<LedgerExpiryDto>)> ReadCertificatesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var hosts = Hostnames();
        if (hosts.Count == 0)
            return (new LedgerSourceStateDto("TLS certificates", "NotConfigured", "No https tenant origins or Ledger:Monitoring:Expiries:Hostnames."), []);

        using var limit = new SemaphoreSlim(8);
        var items = await Task.WhenAll(hosts.Select(async host =>
        {
            await limit.WaitAsync(cancellationToken);
            try { return await ReadCertificateAsync(host, now, cancellationToken); }
            finally { limit.Release(); }
        }));
        return (new LedgerSourceStateDto("TLS certificates", "Ok", null), items);
    }

    private async Task<LedgerExpiryDto> ReadCertificateAsync(string host, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60)));
        X509Certificate2? certificate = null;
        var errors = SslPolicyErrors.None;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, 443, timeout.Token);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, policy) =>
            {
                // Record what the server presented; this check only reads dates, it sends no data.
                if (cert is not null) certificate = new X509Certificate2(cert);
                errors = policy;
                return true;
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            if (certificate is null)
            {
                // Expected when a tenant origin has no DNS or is down: one line, not an exception record per page load.
                var reason = ConnectFailure(ex);
                LogCertificateFailed(host, reason);
                return new LedgerExpiryDto("Certificate", host, reason, null, null, LedgerMonitoringAssessment.Fail);
            }
        }

        using (certificate)
        {
            if (certificate is null) return new LedgerExpiryDto("Certificate", host, "No certificate presented.", null, null, LedgerMonitoringAssessment.Fail);
            var issuer = certificate.GetNameInfo(X509NameType.SimpleName, true);
            var invalid = errors != SslPolicyErrors.None;
            return Item("Certificate", host, (invalid ? $"Not trusted ({errors}). " : "") + $"Issued by {issuer}",
                new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero), now, invalid);
        }
    }

    // ---------- Entra app registrations ----------

    internal IReadOnlyList<(string ClientId, string Owner)> ClientIds()
    {
        var found = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var tenant in tenants.GetAllTenants())
        {
            var id = tenant.Settings["AzureAd:ClientId"];
            if (!Guid.TryParse(id, out _)) continue;
            if (!found.TryGetValue(id!, out var owners)) found[id!] = owners = [];
            owners.Add(tenant.Name);
        }
        return found.Select(kv => (kv.Key, string.Join(", ", kv.Value.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)))).ToList();
    }

    private async Task<(LedgerSourceStateDto, IReadOnlyList<LedgerExpiryDto>)> ReadAppRegistrationsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string name = "Entra app registrations";
        if (!options.Value.Expiries.AppRegistrations)
            return (new LedgerSourceStateDto(name, "NotConfigured", "Off. Set Ledger:Monitoring:Expiries:AppRegistrations to true once the API's identity has the Graph permission Application.Read.All."), []);

        var clients = ClientIds();
        if (clients.Count == 0)
            return (new LedgerSourceStateDto(name, "NotConfigured", "No tenant has an AzureAd ClientId."), []);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 60) * 2));
        string token;
        try
        {
            token = (await credential.Credential.GetTokenAsync(new TokenRequestContext([GraphScope]), timeout.Token)).Token;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogReadFailed(ex, name);
            return (new LedgerSourceStateDto(name, "Unavailable", "The API could not get a Microsoft Graph token."), []);
        }

        var items = new List<LedgerExpiryDto>();
        var missing = new List<string>();
        foreach (var (clientId, owner) in clients)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"{GraphBase}/applications(appId='{clientId}')?$select=displayName,passwordCredentials,keyCredentials");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.SendAsync(request, timeout.Token);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return (new LedgerSourceStateDto(name, "Forbidden",
                        "Microsoft Graph refused the API's identity. It needs the application permission Application.Read.All (an Entra admin grants it)."), []);
                }
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // Registered in another directory than the API's identity: Graph cannot see it from here.
                    missing.Add(owner);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    items.Add(new LedgerExpiryDto("ClientSecret", owner, $"Microsoft Graph answered HTTP {(int)response.StatusCode}.", null, null, LedgerMonitoringAssessment.Fail));
                    continue;
                }

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                items.AddRange(Credentials(doc.RootElement, owner, now));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                LogReadFailed(ex, name);
                items.Add(new LedgerExpiryDto("ClientSecret", owner, "Could not be read.", null, null, LedgerMonitoringAssessment.Fail));
            }
        }

        var detail = missing.Count == 0 ? null
            : $"Not in the API's directory, so not checked: {string.Join("; ", missing)}.";
        return (new LedgerSourceStateDto(name, "Ok", detail), items);
    }

    /// <summary>One row per client secret and certificate of an application returned by Microsoft Graph.</summary>
    internal IEnumerable<LedgerExpiryDto> Credentials(JsonElement application, string owner, DateTimeOffset now)
    {
        var display = application.TryGetProperty("displayName", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        var name = display is null ? owner : $"{display} ({owner})";

        foreach (var (property, kind) in new[] { ("passwordCredentials", "ClientSecret"), ("keyCredentials", "Certificate") })
        {
            if (!application.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var c in list.EnumerateArray())
            {
                DateTimeOffset? end = c.TryGetProperty("endDateTime", out var e) && e.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(e.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime() : null;
                var label = c.TryGetProperty("displayName", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                // Entra shows the first characters of a secret as a hint; that is all that is returned here.
                var hint = c.TryGetProperty("hint", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() + "…" : null;
                yield return Item(kind, name, string.Join(" · ", new[] { label, hint }.Where(s => !string.IsNullOrWhiteSpace(s))), end, now);
            }
        }
    }

    // ---------- Data Protection ----------

    private (LedgerSourceStateDto, IReadOnlyList<LedgerExpiryDto>) ReadKeyRing(DateTimeOffset now)
    {
        const string name = "Data Protection keys";
        var manager = services.GetService<IKeyManager>();
        if (manager is null) return (new LedgerSourceStateDto(name, "NotConfigured", "The API has no Data Protection key manager."), []);
        try
        {
            var newest = manager.GetAllKeys().Where(k => !k.IsRevoked).MaxBy(k => k.ExpirationDate);
            if (newest is null)
                return (new LedgerSourceStateDto(name, "Ok", null), [new LedgerExpiryDto("DataProtectionKey", "API key ring", "No usable key.", null, null, LedgerMonitoringAssessment.Fail)]);

            var left = newest.ExpirationDate - now;
            var status = left < KeyRingFail ? LedgerMonitoringAssessment.Fail : left < KeyRingWarn ? LedgerMonitoringAssessment.Warn : LedgerMonitoringAssessment.Pass;
            return (new LedgerSourceStateDto(name, "Ok", null), [new LedgerExpiryDto("DataProtectionKey", "API key ring",
                "Renews itself 2 days before expiry; a key this close means renewal is failing.", newest.ExpirationDate,
                (int)Math.Floor(left.TotalDays), status)]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogReadFailed(ex, name);
            return (new LedgerSourceStateDto(name, "Unavailable", "The key ring could not be read."), []);
        }
    }

    /// <summary>Why a certificate could not be read, in words fit for the Ledger card.</summary>
    internal static string ConnectFailure(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } =>
            "Name not found in DNS.",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "Connection refused.",
        SocketException { SocketErrorCode: SocketError.TimedOut } or OperationCanceledException => "Did not answer in time.",
        SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable } => "Host not reachable.",
        System.Security.Authentication.AuthenticationException => "TLS handshake failed.",
        IOException => "Connection closed during the TLS handshake.",
        _ => "Could not connect.",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: TLS certificate for {Host} could not be read: {Reason}")]
    private partial void LogCertificateFailed(string host, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ledger: expiry source {Source} could not be read")]
    private partial void LogReadFailed(Exception ex, string source);
}
