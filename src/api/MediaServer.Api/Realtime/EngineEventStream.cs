namespace MediaServer.Api.Realtime;

/// <summary>
/// One ordered reader per engine. Open the subscription before refreshing state so events
/// arriving during the refresh stay buffered until the client's cache is ready.
/// </summary>
internal sealed class EngineEventStream(
    HttpClient http,
    ILogger logger,
    Func<CancellationToken, Task> onConnected,
    Func<string, CancellationToken, Task> onEvent) : IDisposable
{
    private CancellationTokenSource? _stop = new();
    private Task? _loop;

    public void Start() => _loop = RunAsync(_stop!.Token);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop?.Cancel();
        if (_loop is null) return;
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // Best-effort shutdown.
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var response = await http.GetAsync("/events", HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await onConnected(ct);
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream);
                string? data = null;
                while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct) is { } line)
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var part = line[5..].TrimStart(' ');
                        data = data is null ? part : data + "\n" + part;
                    }
                    else if (line.Length == 0 && data is not null)
                    {
                        await onEvent(data, ct);
                        data = null;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Engine event stream dropped; reconnecting.");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    public void Dispose()
    {
        // The same instance can be disposed through several DI registrations.
        if (Interlocked.Exchange(ref _stop, null) is { } stop)
        {
            stop.Cancel();
            stop.Dispose();
        }
    }
}
