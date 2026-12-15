namespace GovUK.Dfe.FlexForms.Domain.Tenancy;

/// <summary>
/// Seals and opens the handoff assertion a platform SuperAdmin's handed-off Web session uses as its subject token
/// for <c>POST v1/tokens/exchange</c>. Only the API can read one: it is encrypted and authenticated with the API's
/// own Data Protection key ring, under a purpose nothing else uses.
/// </summary>
public interface IPlatformHandoffAssertionProtector
{
    string Protect(PlatformHandoffAssertion assertion);

    /// <summary>The assertion, or null when the value was not sealed by this API (tampered, foreign or garbled).</summary>
    PlatformHandoffAssertion? Unprotect(string protectedAssertion);
}

/// <param name="Version">Payload version, currently 1.</param>
/// <param name="TenantId">The only tenant the assertion may be exchanged in.</param>
/// <param name="Email">The SuperAdmin it was issued to.</param>
/// <param name="IssuedAtUtc">When the handoff code was redeemed.</param>
/// <param name="ExpiresAtUtc">After this the assertion is refused and the handed-off session ends.</param>
/// <param name="Id">Unique id, for logs.</param>
public sealed record PlatformHandoffAssertion(
    int Version,
    Guid TenantId,
    string Email,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Id);
