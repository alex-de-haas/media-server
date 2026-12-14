using MediaServer.Api.Catalogs;
using MediaServer.Api.Data;
using MediaServer.Api.Hosty;
using MediaServer.Api.Torrents;

namespace MediaServer.Api.Discovery;

internal sealed record SearchReleasesResponse(bool Configured, IReadOnlyList<ReleaseResult> Releases, IReadOnlyList<string> FailedTrackers);
internal sealed record GrabReleaseRequest(Guid CatalogId);
internal sealed record GrabReleaseResponse(Guid DownloadId);

internal static class DiscoveryEndpoints
{
    internal static void MapDiscoveryEndpoints(this IEndpointRouteBuilder routes)
    {
        var releases = routes.MapGroup("/api/discovery/releases").RequireAuthorization(AppRoles.AdminPolicy);
        releases.MapGet("/", Search);
        releases.MapGet("/search", SearchText);
        releases.MapPost("/{id:guid}/grab", Grab).AddEndpointFilter<TorrentConflictFilter>();
    }

    internal static async Task<IResult> Search(string? title, int? year, int? tmdbId, string? imdbId, IContentSource source,
        ReleaseSelections selections, CancellationToken ct)
    {
        title = title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 512 || year is < 1 or > 9999 || tmdbId is <= 0)
            return Results.Problem("Supply a movie title and valid optional year and TMDb ID.", statusCode: 400);
        if (imdbId is not null && (imdbId.Length > 32 || !imdbId.StartsWith("tt", StringComparison.Ordinal)
            || MovieIdentity.ImdbDigits(imdbId) is null))
            return Results.Problem("Supply an IMDb title ID such as tt0133093.", statusCode: 400);

        return await SearchAsync(() => source.SearchAsync(title, year, tmdbId, imdbId, ct), selections, movieOnly: true);
    }

    internal static async Task<IResult> SearchText(string? q, IContentSource source, ReleaseSelections selections, CancellationToken ct)
    {
        q = q?.Trim();
        if (string.IsNullOrEmpty(q) || q.Length > 512)
            return Results.Problem("Enter a search query of up to 512 characters.", statusCode: 400);

        return await SearchAsync(() => source.SearchTextAsync(q, ct), selections, movieOnly: false);
    }

    private static async Task<IResult> SearchAsync(Func<Task<SourceSearchResult>> search, ReleaseSelections selections,
        bool movieOnly)
    {
        try
        {
            var matches = await search();
            return Results.Ok(new SearchReleasesResponse(matches.Configured,
                selections.Remember(matches.Releases, movieOnly), matches.FailedTrackers));
        }
        catch (ContentSourceException exception)
        {
            return Results.Problem(exception.Message, statusCode: 502);
        }
    }

    internal static async Task<IResult> Grab(Guid id, GrabReleaseRequest request, IContentSource source,
        ReleaseSelections selections, CatalogService catalogs, TorrentService torrents, CancellationToken ct)
    {
        var selection = selections.Find(id);
        if (selection is null)
            return Results.Problem("This release selection has expired. Search again to refresh the results.", statusCode: 410);

        await selection.GrabGate.WaitAsync(ct);
        try
        {
            if (selection.Grabbed is { } previous && await torrents.IsActivelyManagedAsync(previous.DownloadId, ct))
            {
                if (previous.CatalogId != request.CatalogId)
                    return Results.Problem("This release was already added to another catalog.", statusCode: 409);
                return Results.Ok(new GrabReleaseResponse(previous.DownloadId));
            }

            if (await CheckDestinationAsync(request.CatalogId, selection.MovieOnly, catalogs, ct) is { } invalid) return invalid;

            var payload = await source.ResolveAsync(selection.Release, ct);
            // A catalog can go offline while the provider is serving its .torrent.
            if (await CheckDestinationAsync(request.CatalogId, selection.MovieOnly, catalogs, ct) is { } unavailable) return unavailable;
            var added = await torrents.AddAsync(new AddTorrentRequest(request.CatalogId, payload.Magnet, payload.TorrentFileBase64, null), ct);
            selection.Grabbed = (request.CatalogId, added.Id);
            return Results.Created($"/api/torrents/{added.Id}", new GrabReleaseResponse(added.Id));
        }
        catch (ReleaseSourceChangedException)
        {
            return Results.Problem("Indexer settings have changed. Search again to refresh the results.", statusCode: 410);
        }
        catch (ContentSourceException exception)
        {
            return Results.Problem(exception.Message, statusCode: 502);
        }
        finally
        {
            selection.GrabGate.Release();
        }
    }

    private static async Task<IResult?> CheckDestinationAsync(Guid id, bool movieOnly, CatalogService catalogs, CancellationToken ct)
    {
        var catalog = await catalogs.GetAsync(id, ct);
        if (catalog is null || (movieOnly && catalog.Type != CatalogType.Movie))
            return Results.Problem(movieOnly ? "Choose a writable movie catalog for this release."
                : "Choose a writable catalog for this release.", statusCode: 400);
        if (catalog.ReadOnly) throw new ReadOnlyCatalogException(catalog.Name);
        if (!catalog.Online || catalog.Unanchored)
            return Results.Problem("The selected catalog is offline or its mount is unavailable.", statusCode: 409);
        return null;
    }
}
