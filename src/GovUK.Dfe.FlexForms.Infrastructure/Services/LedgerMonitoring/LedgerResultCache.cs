namespace GovUK.Dfe.FlexForms.Infrastructure.Services.LedgerMonitoring;

/// <summary>
/// Per-replica cache for one kind of Ledger monitoring result, keyed by a short string (for example a range).
/// Concurrent callers for the same key share one read, and a caller that goes away does not cancel it,
/// so a busy dashboard costs one outside call per key per cache period.
/// </summary>
internal sealed class LedgerResultCache<T>(Func<T, DateTimeOffset> generatedAt, int maxKeys = 8)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, T> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<T>> _building = new(StringComparer.Ordinal);

    public Task<T> GetAsync(string key, TimeSpan maxAge, Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        Task<T> build;
        lock (_gate)
        {
            if (_values.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - generatedAt(cached) < maxAge)
                return Task.FromResult(cached);

            if (!_building.TryGetValue(key, out build!))
            {
                build = ReadAndStoreAsync(key, read);
                _building[key] = build;
            }
        }

        return build.WaitAsync(cancellationToken);
    }

    private async Task<T> ReadAndStoreAsync(string key, Func<CancellationToken, Task<T>> read)
    {
        await Task.Yield();
        try
        {
            var value = await read(CancellationToken.None);
            lock (_gate)
            {
                if (!_values.ContainsKey(key) && _values.Count >= maxKeys)
                {
                    var oldest = _values.MinBy(kv => generatedAt(kv.Value)).Key;
                    _values.Remove(oldest);
                }
                _values[key] = value;
            }
            return value;
        }
        finally
        {
            lock (_gate)
            {
                _building.Remove(key);
            }
        }
    }
}
