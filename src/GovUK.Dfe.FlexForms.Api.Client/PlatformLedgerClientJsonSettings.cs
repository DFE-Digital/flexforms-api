using System.Text.Json;

namespace GovUK.Dfe.FlexForms.Api.Client;

/// <summary>
/// Ensures Ledger DTOs deserialize camelCase JSON from the API
/// (same pattern as <see cref="RolesClient"/>).
/// </summary>
public partial class PlatformLedgerClient
{
    static partial void UpdateJsonSerializerSettings(JsonSerializerOptions settings)
    {
        settings.PropertyNameCaseInsensitive = true;
    }
}
