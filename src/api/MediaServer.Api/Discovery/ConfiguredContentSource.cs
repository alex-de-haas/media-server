using MediaServer.Api.Configuration;
using MediaServer.Api.Hosty;

namespace MediaServer.Api.Discovery;

internal sealed class ConfiguredContentSource(JackettClient jackett, JackettSettingsService settings,
    IConfiguration configuration) : IContentSource
{
    public async Task<SourceSearchResult> SearchAsync(string title, int? year, int? tmdbId, string? imdbId, CancellationToken ct)
    {
        var connection = await ReadConnectionAsync(ct);
        if (connection != null)
            return await jackett.SearchAsync(connection, title, year, tmdbId, imdbId, ct);

        var legacy = jackett.LegacySource(configuration);
        return legacy.IsConfigured
            ? new(true, await legacy.SearchAsync(title, year, tmdbId, imdbId, ct), [])
            : new(false, [], []);
    }

    public async Task<ReleasePayload> ResolveAsync(FoundRelease release, CancellationToken ct)
    {
        var connection = await ReadConnectionAsync(ct);
        if (connection != null) return await jackett.ResolveAsync(connection, release, ct);
        if (release.Origin != null) throw new ReleaseSourceChangedException();
        return await jackett.LegacySource(configuration).ResolveAsync(release, ct);
    }

    private async Task<JackettConnection?> ReadConnectionAsync(CancellationToken ct)
    {
        try { return await settings.GetConnectionAsync(ct); }
        catch (CoreSecretsUnavailableException)
        {
            throw new ContentSourceException("The saved Jackett key is unavailable. Check Indexers in Settings.");
        }
    }
}
