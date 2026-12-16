namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>Named HttpClients for the Ledger monitors.</summary>
public static class LedgerMonitoringHttp
{
    public const string AzureMonitor = "LedgerAzureMonitor";

    /// <summary>Health checks. Redirects are not followed, so a check only ever calls the configured URL.</summary>
    public const string Probes = "LedgerHealthProbes";
}
