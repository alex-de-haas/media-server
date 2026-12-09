using MediaServer.Api.Hosty;

namespace MediaServer.Api.Configuration;

/// <summary>Recovers credentials retired by a failed delete or an interrupted rotation.</summary>
internal sealed class JackettCredentialCleanupWorker(IServiceScopeFactory scopes, IHostyCoreClient core,
    TimeProvider time, ILogger<JackettCredentialCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!core.IsEnabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<JackettSettingsService>().ReconcileCredentialsAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                // Core/DB exception text can carry request details. Leave healthy connections
                // running and retry from a fresh list; deleting a missing secret is idempotent.
                logger.LogWarning("Jackett credential cleanup failed ({ExceptionType}); retrying later.", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
        }
    }
}
