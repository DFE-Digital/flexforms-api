using System.Security.Cryptography;
using System.Text.Json;
using GovUK.Dfe.FlexForms.Domain.Tenancy;
using Microsoft.AspNetCore.DataProtection;

namespace GovUK.Dfe.FlexForms.Infrastructure.Services;

/// <summary>
/// Seals platform handoff assertions with the shared API Data Protection key ring under their own purpose, so they
/// cannot be confused with tenant settings, authenticator secrets or anything else the ring protects.
/// </summary>
public sealed class DataProtectionPlatformHandoffAssertionProtector(IDataProtectionProvider dataProtectionProvider)
    : IPlatformHandoffAssertionProtector
{
    private const string Purpose = "PlatformHandoffAssertion.v1";

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(Purpose);

    public string Protect(PlatformHandoffAssertion assertion)
    {
        ArgumentNullException.ThrowIfNull(assertion);
        return WebEncoders.Base64UrlEncode(_protector.Protect(JsonSerializer.SerializeToUtf8Bytes(assertion)));
    }

    public PlatformHandoffAssertion? Unprotect(string protectedAssertion)
    {
        if (string.IsNullOrWhiteSpace(protectedAssertion))
            return null;

        try
        {
            var bytes = _protector.Unprotect(WebEncoders.Base64UrlDecode(protectedAssertion));
            return JsonSerializer.Deserialize<PlatformHandoffAssertion>(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    private static class WebEncoders
    {
        public static string Base64UrlEncode(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static byte[] Base64UrlDecode(string value)
        {
            var s = value.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
