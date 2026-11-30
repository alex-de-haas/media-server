namespace MediaServer.Api.Jellyfin;

/// <summary>Requests share the cache while reading or fetching. An owner review or sweep takes it exclusively.</summary>
internal sealed class ArtworkCacheAccess
{
    private readonly SemaphoreSlim admission = new(1, 1);
    private int readers;

    internal async ValueTask<IDisposable> ReadAsync(CancellationToken ct)
    {
        await admission.WaitAsync(ct);
        try { Interlocked.Increment(ref readers); }
        finally { admission.Release(); }
        return new Claim(() => Interlocked.Decrement(ref readers));
    }

    internal IDisposable? TryMaintain()
    {
        if (!admission.Wait(0)) return null;
        if (Volatile.Read(ref readers) == 0) return new Claim(() => admission.Release());
        admission.Release();
        return null;
    }

    private sealed class Claim(Action release) : IDisposable
    {
        private Action? releaseAction = release;
        public void Dispose() => Interlocked.Exchange(ref releaseAction, null)?.Invoke();
    }
}
