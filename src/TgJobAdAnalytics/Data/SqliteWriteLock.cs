namespace TgJobAdAnalytics.Data;

/// <summary>
/// Serializes import writes to the application's SQLite database within this process.
/// </summary>
internal static class SqliteWriteLock
{
    /// <summary>
    /// Waits for the writer slot. Dispose the lease after the write transaction is disposed.
    /// </summary>
    public static async Task<IDisposable> Acquire(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        return new Lease();
    }


    private sealed class Lease : IDisposable
    {
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _gate.Release();
        }


        private int _released;
    }


    private static readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);
}
