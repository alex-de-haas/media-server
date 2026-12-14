using System.Text.Json;
using Imposter.Abstractions;
using MediaServer.Api.Catalogs;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Discovery;
using MediaServer.Api.Hosty;
using MediaServer.Api.Tests.Jellyfin;
using MediaServer.Api.Tests.Pipeline;
using MediaServer.Api.Torrents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

[assembly: GenerateImposter(typeof(IContentSource))]

namespace MediaServer.Api.Tests.Discovery;

public sealed class DiscoveryEndpointTests
{
    private static readonly FoundRelease Release = new("A Movie 1080p", "Fixture", "1080p", 1234, 9,
        new Uri("https://indexer.example/download?ticket=private-fixture"))
    {
        DetailsUri = new Uri("https://tracker.example/topic/42"),
    };

    [Fact]
    public async Task Discovery_requires_admin_for_search_and_grab()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(IContentSource.Imposter().Instance());
        builder.Services.AddSingleton<ReleaseSelections>(_ => throw new NotSupportedException());
        builder.Services.AddScoped<CatalogService>(_ => throw new NotSupportedException());
        builder.Services.AddScoped<TorrentService>(_ => throw new NotSupportedException());
        await using var app = builder.Build();
        app.MapDiscoveryEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToArray();
        Assert.Equal(3, endpoints.Length);
        Assert.All(endpoints, endpoint => Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
            policy => policy.Policy == AppRoles.AdminPolicy));
    }

    [Fact]
    public async Task Free_text_search_creates_a_selection_that_can_be_added_to_a_series_catalog()
    {
        var source = IContentSource.Imposter();
        const string query = "Сериал S01E02 & friends";
        source.SearchTextAsync(query, Arg<CancellationToken>.Any())
            .Returns(Task.FromResult(new SourceSearchResult(true, [Release], [])));
        source.ResolveAsync(Release, Arg<CancellationToken>.Any())
            .Returns(Task.FromResult(new ReleasePayload("magnet:?xt=urn:btih:0000000000000000000000000000000000000001", null)));
        var selections = new ReleaseSelections(TimeProvider.System);
        Task<IResult> Search(string? text) => DiscoveryEndpoints.SearchText(text, source.Instance(), selections, default);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Search(null)).StatusCode);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Search("  ")).StatusCode);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Search(new string('x', 513))).StatusCode);
        var response = Assert.IsType<Ok<SearchReleasesResponse>>(await Search($" {query} ")).Value!;
        var activityId = Assert.Single(response.Releases).Id;
        var movieId = Assert.Single(selections.Remember([Release])).Id;
        Assert.NotEqual(movieId, activityId);
        Assert.Same(selections.Find(movieId)!.GrabGate, selections.Find(activityId)!.GrabGate);
        Assert.Equal(activityId, Assert.Single(Assert.IsType<Ok<SearchReleasesResponse>>(await Search(query)).Value!.Releases).Id);

        using var harness = new PipelineTestHarness();
        using var scope = harness.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var catalog = new Catalog { Name = "TV", Type = CatalogType.Series, Root = harness.Root };
        database.Catalogs.Add(catalog);
        await database.SaveChangesAsync();

        Task<IResult> Grab(Guid id) => DiscoveryEndpoints.Grab(id, new(catalog.Id), source.Instance(), selections,
            scope.ServiceProvider.GetRequiredService<CatalogService>(), scope.ServiceProvider.GetRequiredService<TorrentService>(), default);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Grab(movieId)).StatusCode);
        var added = Assert.IsType<Created<GrabReleaseResponse>>(await Grab(activityId)).Value!;
        var download = await database.Downloads.SingleAsync();
        Assert.Equal((added.DownloadId, catalog.Id), (download.Id, download.CatalogId));
        Assert.Equal(added, Assert.IsType<Ok<GrabReleaseResponse>>(await Grab(activityId)).Value);
    }

    [Fact]
    public async Task A_selected_result_is_opaque_and_adds_one_download_through_intake()
    {
        var source = IContentSource.Imposter();
        source.SearchAsync("A Movie", 2000, 123, "tt0133093", Arg<CancellationToken>.Any())
            .Returns(Task.FromResult(new SourceSearchResult(true, [Release], ["Unavailable tracker"])));
        var signal = new TaskCompletionSource<ReleasePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ResolveAsync(Release, Arg<CancellationToken>.Any()).Returns((FoundRelease _, CancellationToken _) =>
        {
            resolving.TrySetResult();
            return signal.Task;
        });

        var selections = new ReleaseSelections(TimeProvider.System);
        var response = await DiscoveryEndpoints.Search(" A Movie ", 2000, 123, "tt0133093", source.Instance(), selections, default);
        var search = Assert.IsType<Ok<SearchReleasesResponse>>(response).Value!;
        var release = Assert.Single(search.Releases);
        Assert.Equal("Unavailable tracker", Assert.Single(search.FailedTrackers));
        Assert.DoesNotContain("private-fixture", JsonSerializer.Serialize(search));
        Assert.Equal(Release.Seeders, release.Seeders);
        Assert.Equal("https://tracker.example/topic/42", release.DetailsUrl);

        using var harness = new PipelineTestHarness();
        using var scope = harness.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var torrents = scope.ServiceProvider.GetRequiredService<TorrentService>();
        var catalog = new Catalog { Name = "Movies", Type = CatalogType.Movie, Root = harness.Root, DefaultKeepSeeding = true };
        database.Catalogs.Add(catalog);
        await database.SaveChangesAsync();

        Task<IResult> Grab(Guid catalogId) =>
            DiscoveryEndpoints.Grab(release.Id, new(catalogId), source.Instance(), selections, scope.ServiceProvider.GetRequiredService<CatalogService>(), torrents, default);
        var first = Grab(catalog.Id);
        await resolving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var retry = Grab(catalog.Id);
        Assert.False(retry.IsCompleted);
        signal.SetResult(new("magnet:?xt=urn:btih:0000000000000000000000000000000000000001", null));
        var created = Assert.IsType<Created<GrabReleaseResponse>>(await first).Value!;
        Assert.Equal(created, Assert.IsType<Ok<GrabReleaseResponse>>(await retry).Value);
        Assert.Equal(409, Assert.IsType<ProblemHttpResult>(await Grab(Guid.NewGuid())).StatusCode);
        var download = await database.Downloads.SingleAsync();
        Assert.Equal(created.DownloadId, download.Id);
        Assert.True(download.KeepSeeding);
        Assert.Equal(download.Id, (await database.IngestItems.SingleAsync()).DownloadId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Regrabbing_a_removed_download_or_failed_ingest_starts_a_new_download(bool deleteFirst)
    {
        using var harness = new PipelineTestHarness();
        using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var torrents = scope.ServiceProvider.GetRequiredService<TorrentService>();
        var catalogs = scope.ServiceProvider.GetRequiredService<CatalogService>();
        var firstCatalog = new Catalog { Name = "Movies", Type = CatalogType.Movie, Root = harness.Root };
        var otherCatalog = new Catalog { Name = "Other movies", Type = CatalogType.Movie,
            Root = Directory.CreateDirectory(Path.Combine(harness.Root, "Other")).FullName };
        db.Catalogs.AddRange(firstCatalog, otherCatalog);
        await db.SaveChangesAsync();

        var source = IContentSource.Imposter();
        source.ResolveAsync(Release, Arg<CancellationToken>.Any())
            .Returns(Task.FromResult(new ReleasePayload("magnet:?xt=urn:btih:0000000000000000000000000000000000000001", null)));
        var selections = new ReleaseSelections(TimeProvider.System);
        async Task<Guid> SearchAndGrab(Guid catalogId)
        {
            var resultId = Assert.Single(selections.Remember([Release])).Id;
            var grab = await DiscoveryEndpoints.Grab(resultId, new(catalogId), source.Instance(), selections, catalogs, torrents, default);
            return Assert.IsType<Created<GrabReleaseResponse>>(grab).Value!.DownloadId;
        }

        var firstId = await SearchAndGrab(firstCatalog.Id);
        var destination = firstCatalog;
        if (deleteFirst)
        {
            var deletion = scope.ServiceProvider.GetRequiredService<DownloadDeletionService>();
            Assert.True(await deletion.DeleteAsync(firstId, deleteFiles: true, default));
            destination = otherCatalog;
        }
        else
        {
            (await db.IngestItems.SingleAsync()).Status = IngestStatus.Failed;
            await db.SaveChangesAsync();
        }

        var newId = await SearchAndGrab(destination.Id);
        Assert.NotEqual(firstId, newId);
        var remaining = await db.Downloads.SingleAsync();
        Assert.Equal((newId, destination.Id), (remaining.Id, remaining.CatalogId));
        Assert.True(await torrents.IsActivelyManagedAsync(newId, default));
    }

    [Fact]
    public async Task Grab_requires_a_writable_movie_catalog_before_resolving_the_provider_link()
    {
        var source = IContentSource.Imposter().Instance();
        var selections = new ReleaseSelections(TimeProvider.System);
        var id = Assert.Single(selections.Remember([Release])).Id;
        using var harness = new PipelineTestHarness();
        using var scope = harness.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var torrents = scope.ServiceProvider.GetRequiredService<TorrentService>();
        var catalog = new Catalog { Name = "Series", Type = CatalogType.Series, Root = harness.Root };
        database.Catalogs.Add(catalog);
        await database.SaveChangesAsync();
        Task<IResult> Grab(Guid resultId) =>
            DiscoveryEndpoints.Grab(resultId, new(catalog.Id), source, selections, scope.ServiceProvider.GetRequiredService<CatalogService>(), torrents, default);
        Assert.Equal(410, Assert.IsType<ProblemHttpResult>(await Grab(Guid.NewGuid())).StatusCode);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Grab(id)).StatusCode);
        catalog.Type = CatalogType.Movie;
        catalog.ReadOnly = true;
        await database.SaveChangesAsync();
        await Assert.ThrowsAsync<ReadOnlyCatalogException>(() => Grab(id));
        Assert.Empty(await database.Downloads.ToListAsync());
    }

    [Fact]
    public async Task Grab_refuses_a_lost_mount_before_lookup_and_rechecks_after_fetching_the_torrent()
    {
        using var harness = new PipelineTestHarness(services => services.AddSingleton(new MediaServerSettings
        {
            CatalogMountRoots = [new CatalogMount("movies", Path.GetTempPath())],
        }));
        using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var catalogs = scope.ServiceProvider.GetRequiredService<CatalogService>();
        var torrents = scope.ServiceProvider.GetRequiredService<TorrentService>();
        var catalog = new Catalog { Name = "Movies", Type = CatalogType.Movie, Root = harness.Root,
            MountLabel = "absent", MountRelativePath = Path.GetFileName(harness.Root) };
        db.Catalogs.Add(catalog);
        await db.SaveChangesAsync();

        var selections = new ReleaseSelections(TimeProvider.System);
        var id = Assert.Single(selections.Remember([Release])).Id;
        var source = IContentSource.Imposter();
        var resolved = 0;
        source.ResolveAsync(Release, Arg<CancellationToken>.Any()).Returns(async (FoundRelease _, CancellationToken ct) =>
        {
            resolved++;
            catalog.OfflineSince = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return new ReleasePayload("magnet:?xt=urn:btih:0000000000000000000000000000000000000001", null);
        });
        async Task AssertConflict() => Assert.Equal(409, Assert.IsType<ProblemHttpResult>(
            await DiscoveryEndpoints.Grab(id, new(catalog.Id), source.Instance(), selections, catalogs, torrents, default)).StatusCode);
        await AssertConflict();
        Assert.Equal(0, resolved);
        catalog.MountLabel = "movies";
        catalog.OfflineSince = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await AssertConflict();
        Assert.Equal(0, resolved);
        catalog.OfflineSince = null;
        await db.SaveChangesAsync();
        await AssertConflict();
        Assert.Equal(1, resolved);
        Assert.Empty(await db.Downloads.ToListAsync());
    }

    [Fact]
    public async Task Search_distinguishes_unconfigured_source_from_bad_input_and_provider_failure()
    {
        var selections = new ReleaseSelections(TimeProvider.System);
        var source = IContentSource.Imposter();
        source.SearchAsync("Movie", Arg<int?>.Any(), Arg<int?>.Any(), Arg<string?>.Any(), Arg<CancellationToken>.Any())
            .Returns(Task.FromResult(new SourceSearchResult(false, [], [])));
        Task<IResult> Search(string title, string? imdbId = null) =>
            DiscoveryEndpoints.Search(title, null, null, imdbId, source.Instance(), selections, default);
        var disabled = Assert.IsType<Ok<SearchReleasesResponse>>(await Search("Movie")).Value!;
        Assert.False(disabled.Configured);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Search("  ")).StatusCode);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Search("Movie", "nm0133093")).StatusCode);
        Assert.Equal(400, Assert.IsType<ProblemHttpResult>(await Search("Movie", "tt013309a")).StatusCode);
        source.SearchAsync("Another Movie", Arg<int?>.Any(), Arg<int?>.Any(), Arg<string?>.Any(), Arg<CancellationToken>.Any())
            .Returns(Task.FromException<SourceSearchResult>(new ContentSourceException("The source is unavailable.")));
        Assert.Equal(502, Assert.IsType<ProblemHttpResult>(await Search("Another Movie")).StatusCode);
    }

    [Fact]
    public void Handles_deduplicate_releases_expire_and_evict_oldest_entries()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var selections = new ReleaseSelections(clock);
        Guid Remember(FoundRelease release) => Assert.Single(selections.Remember([release, release])).Id;
        var oldest = Remember(Release);
        Assert.Equal(oldest, Remember(Release));
        Guid newest = default;
        for (var i = 0; i < ReleaseSelections.Capacity; i++)
            newest = Remember(Release with { DownloadUri = new Uri($"https://indexer.example/download/{i}") });
        Assert.Null(selections.Find(oldest));
        Assert.NotNull(selections.Find(newest));
        clock.Advance(ReleaseSelections.Lifetime);
        Assert.Null(selections.Find(newest));
    }

    [Fact]
    public void Handles_keep_their_source_when_another_connection_or_tracker_returns_the_same_link()
    {
        var selections = new ReleaseSelections(TimeProvider.System);
        var first = Release with { Origin = new ReleaseOrigin("a", "demo") };
        var next = Release with { Origin = new ReleaseOrigin("b", "demo") };
        var other = Release with { Origin = new ReleaseOrigin("b", "other") };
        Guid Id(FoundRelease release) => Assert.Single(selections.Remember([release])).Id;
        var previousId = Id(first);
        var nextId = Id(next);
        Assert.NotEqual(previousId, nextId);
        Assert.NotEqual(nextId, Id(other));
        Assert.Equal(nextId, Id(next));
        Assert.Equal(first, selections.Find(previousId)!.Release);
    }
}
