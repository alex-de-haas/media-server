using MediaServer.Api.Catalogs;
using MediaServer.Api.Data;
using MediaServer.Api.Hosty;
using MediaServer.Api.Remux;
using MediaServer.Api.Tests.Probe;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static MediaServer.Api.Tests.Remux.RemuxContainerBuilders;

namespace MediaServer.Api.Tests.Remux;

public sealed class RemuxIndexServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly MediaServerDbContext _database;
    private readonly string _root = Directory.CreateTempSubdirectory("remux-service-tests").FullName;
    private readonly RemuxIndexStore _store;
    private readonly Guid _catalogId = Guid.NewGuid();

    public RemuxIndexServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _database = new MediaServerDbContext(
            new DbContextOptionsBuilder<MediaServerDbContext>().UseSqlite(_connection).Options);
        _database.Database.Migrate();

        Directory.CreateDirectory(Path.Combine(_root, "library"));
        _database.Catalogs.Add(new Catalog
        {
            Id = _catalogId,
            Name = "Movies",
            Type = CatalogType.Movie,
            Root = Path.Combine(_root, "library"),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        _database.SaveChanges();

        _store = new RemuxIndexStore(_root, NullLogger<RemuxIndexStore>.Instance);
    }

    private RemuxIndexService Service() =>
        new(_database, new CatalogPathSandbox(), _store, NullLogger<RemuxIndexService>.Instance);

    /// <summary>A one-track Matroska file that the indexer can actually walk.</summary>
    private static byte[] TinyMatroska() =>
        ContainerBuilders.Matroska(
            ContainerBuilders.Info(1000),
            ContainerBuilders.Ebml(0x1654AE6B,
                TrackEntry(1, 1, "V_MPEGH/ISO/HEVC", codecPrivate: [0x01], width: 8, height: 8)),
            Cluster(0, SimpleBlock(1, 0, keyframe: true, Frame(16, 0xAB))));

    private Guid SeedSource(
        string relativePath = "film.mkv",
        string container = "mkv",
        bool published = true,
        bool removed = false,
        bool onDisk = true,
        byte[]? content = null)
    {
        if (onDisk)
        {
            var absolute = Path.Combine(_root, "library", relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllBytes(absolute, content ?? TinyMatroska());
        }

        var itemId = Guid.NewGuid();
        _database.MediaItems.Add(new MediaItem
        {
            Id = itemId,
            PublicId = published ? Guid.NewGuid().ToString("N") : null,
            CatalogId = _catalogId,
            RemovedAt = removed ? DateTimeOffset.UtcNow : null,
            Kind = MediaKind.Movie,
            Title = "Film",
        });

        var sourceId = Guid.NewGuid();
        _database.MediaSources.Add(new MediaSource
        {
            Id = sourceId,
            MediaItemId = itemId,
            Container = container,
            Path = relativePath,
            SizeBytes = 1,
            DurationTicks = 1,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _database.SaveChanges();
        return sourceId;
    }

    private string AbsolutePath(string relativePath = "film.mkv") =>
        Path.Combine(_root, "library", relativePath);

    [Fact]
    public async Task Storage_cleanup_keeps_offline_owners_and_rebuilds_a_reviewed_real_index()
    {
        if (!RemuxIndexIdentity.IsSupported) return;
        var service = Service();
        var playable = SeedSource();
        var offline = SeedSource("offline.mkv");
        foreach (var candidate in await service.PendingAsync(10, default))
            Assert.True(await service.BuildAsync(candidate, default));

        var original = await File.ReadAllBytesAsync(AbsolutePath());
        var retained = await File.ReadAllBytesAsync(_store.PathFor(offline));
        File.Move(AbsolutePath("offline.mkv"), AbsolutePath("unmounted.mkv"));
        var orphan = Guid.NewGuid();
        var valid = _store.Load(playable, AbsolutePath())!;
        _store.Save(orphan, AbsolutePath(), valid);
        var malformed = _store.PathFor(Guid.NewGuid());
        var invalidBytes = await File.ReadAllBytesAsync(_store.PathFor(orphan));
        Array.Fill(invalidBytes, (byte)0xff, 14, 8); // The timestamp cannot be decoded.
        await File.WriteAllBytesAsync(malformed, invalidBytes);
        var owner = Maintenance(service);
        var actor = new RemuxStorageActor("operator", "operator-session");
        var orphans = new RemuxStorageInput(RemuxStorageMaintenance.Orphans, "install", "cache", null, Guid.Empty);
        var referenced = new RemuxStorageInput(RemuxStorageMaintenance.Referenced, "install", "recoverable", null, Guid.Empty);
        var orphanReview = await owner.PreviewAsync(orphans, actor, default);
        Assert.Equal(1, orphanReview.EligibleFiles);
        using (_store.TryRead(playable))
            Assert.Equal(0, (await owner.PreviewAsync(referenced, actor, default)).EligibleFiles);
        using (_store.TryWrite(playable))
            Assert.Equal(0, (await owner.PreviewAsync(referenced, actor, default)).EligibleFiles);

        var review = await owner.PreviewAsync(referenced, actor, default);
        Assert.Equal(1, review.EligibleFiles);
        Assert.Equal(new FileInfo(_store.PathFor(playable)).Length, review.EligibleBytes);
        var later = Guid.NewGuid();
        _store.Save(later, AbsolutePath(), valid);
        var orphanApply = orphans with { RequestId = Guid.NewGuid(), PlanDigest = orphanReview.PlanDigest };
        var orphanResult = await owner.ApplyAsync(orphanApply, actor, _ => Task.CompletedTask, default);
        Assert.Equal(1, orphanResult.RemovedFiles);
        Assert.False(File.Exists(_store.PathFor(orphan)));
        Assert.True(File.Exists(malformed));
        Assert.True(File.Exists(_store.PathFor(later)));
        Assert.Equal(retained, await File.ReadAllBytesAsync(_store.PathFor(offline)));

        var apply = referenced with { RequestId = Guid.NewGuid(), PlanDigest = review.PlanDigest };
        var removed = await owner.ApplyAsync(apply, actor, _ => Task.CompletedTask, default);
        Assert.Equal(new RemuxStorageOutcome(referenced.GroupId, apply.RequestId, review.EligibleBytes, 1, 0), removed);
        Assert.Null(_store.Load(playable, AbsolutePath()));
        Assert.Equal(removed, await Maintenance(service).ApplyAsync(apply, actor, _ => Task.CompletedTask, default));

        var next = Assert.Single(await service.PendingAsync(10, default));
        Assert.Equal(playable, next.Key);
        Assert.True(await service.BuildAsync(next, default));
        Assert.True(_store.IsCurrent(playable, AbsolutePath()));
        Assert.Equal(original, await File.ReadAllBytesAsync(AbsolutePath()));
        Assert.Equal(2, await _database.MediaSources.CountAsync());
    }

    [Fact]
    public async Task Storage_cleanup_preserves_a_new_playback_reader_and_an_index_replaced_after_review()
    {
        if (!RemuxIndexIdentity.IsSupported) return;
        var first = SeedSource("first.mkv");
        var second = SeedSource("second.mkv");
        var service = Service();
        foreach (var candidate in await service.PendingAsync(10, default))
            Assert.True(await service.BuildAsync(candidate, default));
        var owner = Maintenance(service);
        var actor = new RemuxStorageActor("operator", "operator-session");
        var scope = new RemuxStorageInput(RemuxStorageMaintenance.Referenced, "install", "recoverable", null, Guid.Empty);
        var preview = await owner.PreviewAsync(scope, actor, default);
        Assert.Equal(2, preview.EligibleFiles);
        using var reading = _store.TryRead(first);
        Assert.NotNull(reading);
        var saved = _store.PathFor(second) + ".retained";
        File.Move(_store.PathFor(second), saved);
        File.Copy(saved, _store.PathFor(second));

        var result = await owner.ApplyAsync(scope with { RequestId = Guid.NewGuid(), PlanDigest = preview.PlanDigest },
            actor, _ => Task.CompletedTask, default);
        Assert.Equal(0, result.RemovedFiles);
        Assert.Equal(2, result.SkippedFiles);
        Assert.True(File.Exists(_store.PathFor(first)));
        Assert.Equal(await File.ReadAllBytesAsync(saved), await File.ReadAllBytesAsync(_store.PathFor(second)));
    }

    [Fact]
    public async Task Storage_cleanup_replays_a_detached_file_without_deleting_its_rebuild()
    {
        if (!RemuxIndexIdentity.IsSupported) return;
        var key = SeedSource();
        var service = Service();
        var candidate = Assert.Single(await service.PendingAsync(10, default));
        Assert.True(await service.BuildAsync(candidate, default));
        var owner = Maintenance(service);
        var actor = new RemuxStorageActor("operator", "operator-session");
        var scope = new RemuxStorageInput(RemuxStorageMaintenance.Referenced, "install", "recoverable", null, Guid.Empty);
        var preview = await owner.PreviewAsync(scope, actor, default);
        var request = scope with { RequestId = Guid.NewGuid(), PlanDigest = preview.PlanDigest };
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            owner.ApplyAsync(request, actor, _ => ++calls == 3 ? throw new OperationCanceledException() : Task.CompletedTask, default));
        Assert.False(File.Exists(_store.PathFor(key)));
        Assert.Single(Directory.GetFiles(_store.DirectoryPath, ".storage-cleanup-*"));
        Assert.True(await service.BuildAsync(candidate, default));

        var recovered = await Maintenance(service).ApplyAsync(request, actor, _ => Task.CompletedTask, default);
        Assert.Equal(1, recovered.RemovedFiles);
        Assert.Empty(Directory.GetFiles(_store.DirectoryPath, ".storage-cleanup-*"));
        Assert.True(_store.IsCurrent(key, AbsolutePath()));
    }

    [Fact]
    public async Task Storage_cleanup_rechecks_catalog_ownership_and_reuses_identical_reviews()
    {
        if (!RemuxIndexIdentity.IsSupported) return;
        var playable = SeedSource();
        var service = Service();
        var candidate = Assert.Single(await service.PendingAsync(10, default));
        Assert.True(await service.BuildAsync(candidate, default));
        var orphan = Guid.NewGuid();
        _store.Save(orphan, AbsolutePath(), _store.Load(playable, AbsolutePath())!);
        var owner = Maintenance(service);
        var actor = new RemuxStorageActor("operator", "operator-session");
        var referenced = new RemuxStorageInput(RemuxStorageMaintenance.Referenced, "install", "recoverable", null, Guid.Empty);
        var orphans = new RemuxStorageInput(RemuxStorageMaintenance.Orphans, "install", "cache", null, Guid.Empty);
        var reviewed = await owner.PreviewAsync(referenced, actor, default);
        Assert.Equal(reviewed, await owner.PreviewAsync(referenced, actor, default));
        var oldOrphans = await owner.PreviewAsync(orphans, actor, default);
        Assert.Equal(1, oldOrphans.EligibleFiles);
        Assert.True(File.Exists(Path.Combine(_root, "remux-storage-cleanup.sqlite")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "app-data")));

        _database.MediaStreams.Add(new MediaStream
        {
            Id = orphan, MediaSourceId = playable, StreamType = StreamType.Audio,
            Index = 1, IsExternal = true, ExternalPath = "temporarily-unavailable.mka",
        });
        await _database.SaveChangesAsync();
        File.Move(AbsolutePath(), AbsolutePath("offline.mkv"));

        foreach (var source in new[] { (referenced, reviewed), (orphans, oldOrphans) })
        {
            var request = source.Item1 with { RequestId = Guid.NewGuid(), PlanDigest = source.Item2.PlanDigest };
            var result = await owner.ApplyAsync(request, actor, _ => Task.CompletedTask, default);
            Assert.Equal(1, result.SkippedFiles);
            Assert.Equal(0, result.RemovedBytes);
        }
        Assert.True(File.Exists(_store.PathFor(playable)));
        Assert.True(File.Exists(_store.PathFor(orphan)));
    }

    [Fact]
    public async Task Artwork_review_fences_readers_and_preserves_unknown_replaced_and_recreated_images()
    {
        var app = new HostyOptions { AppId = "media.fixture", InstallationId = "install", CoreOrigin = "http://localhost",
            AppCacheDirOverride = _root, AppDataDir = Path.Combine(_root, "app-data") };
        Directory.CreateDirectory(app.AppDataDir);
        var images = Directory.CreateDirectory(Path.Combine(_root, "images")).FullName;
        var collection = new MovieCollection { Id = Guid.NewGuid(), Provider = "tmdb", ProviderId = "1", Name = "Fixture",
            PosterUrl = "https://images.test/fixture.jpg", UpdatedAt = DateTimeOffset.UtcNow };
        _database.MovieCollections.Add(collection); await _database.SaveChangesAsync();
        var names = MediaServer.Api.Jellyfin.JellyfinImageService.CollectionCacheNames(collection).Select(n => Path.Combine(images, n + ".jpg")).ToArray();
        foreach (var name in names) await File.WriteAllTextAsync(name, "poster");
        var unknown = Path.Combine(images, "operator.jpg"); await File.WriteAllTextAsync(unknown, "unique");
        var progress = new IndexingProgress(_store, new MediaServer.Api.Realtime.SseRealtimeNotifier(), TimeProvider.System);
        var owner = new RemuxStorageMaintenance(app, _store, null!, progress, new ReviewClock(), new(_database, app));
        var input = new RemuxStorageInput("artwork", "install", "cache", null, Guid.Empty);
        var actor = new RemuxStorageActor("admin", "principal");
        using (await app.ArtworkCache.ReadAsync(default))
            Assert.Equal("storage_owner_busy", (await Assert.ThrowsAsync<RemuxStorageException>(() => owner.PreviewAsync(input, actor, default))).Code);
        var preview = await owner.PreviewAsync(input, actor, default);
        Assert.Equal(2, preview.EligibleFiles);
        var apply = input with { PlanDigest = preview.PlanDigest, RequestId = Guid.NewGuid() };
        await File.WriteAllTextAsync(names[0], "replacement");
        var result = await owner.ApplyAsync(apply, actor, _ => Task.CompletedTask, default);
        Assert.Equal((1, 6L, 1), (result.RemovedFiles, result.RemovedBytes, result.SkippedFiles));
        Assert.False(File.Exists(names[1]));
        await File.WriteAllTextAsync(names[1], "redownload");
        Assert.Equal(result, await owner.ApplyAsync(apply, actor, _ => Task.CompletedTask, default));
        Assert.Equal("redownload", await File.ReadAllTextAsync(names[1]));
        Assert.Equal("replacement", await File.ReadAllTextAsync(names[0]));
        Assert.Equal("unique", await File.ReadAllTextAsync(unknown));
    }

    private sealed class ReviewClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    }

    private RemuxStorageMaintenance Maintenance(RemuxIndexService service)
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "app-data")).FullName;
        var hosty = new HostyOptions
        {
            AppId = "com.example.media-server", InstallationId = "install", AppDataDir = data,
            AppCacheDirOverride = _root, CoreOrigin = "http://127.0.0.1",
        };
        var progress = new IndexingProgress(_store, new MediaServer.Api.Realtime.SseRealtimeNotifier(), TimeProvider.System);
        return new(hosty, _store, service, progress, new ReviewClock());
    }

    [Fact]
    public async Task Build_publishes_lifecycle_and_detail_exposes_the_same_ready_snapshot()
    {
        var id = SeedSource();
        var notifier = new MediaServer.Api.Realtime.SseRealtimeNotifier();
        var progress = new IndexingProgress(_store, notifier, TimeProvider.System);
        var sandbox = new CatalogPathSandbox();
        var service = new RemuxIndexService(_database, sandbox, _store, NullLogger<RemuxIndexService>.Instance, progress);
        using var subscriber = notifier.Subscribe();
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));
        var library = new MediaServer.Api.Library.LibraryReadService(_database,
            new MediaServer.Api.Library.UserDataService(_database, TimeProvider.System),
            new MediaServer.Api.Configuration.MediaServerSettings(), progress, sandbox);
        var before = await library.GetDetailAsync(candidate.ItemId, null, CancellationToken.None);
        Assert.Equal("waiting", Assert.Single(before!.MediaSources).Indexing!.State);
        Assert.True(await service.BuildAsync(candidate, CancellationToken.None));
        var after = await library.GetDetailAsync(candidate.ItemId, null, CancellationToken.None);
        Assert.Equal("ready", Assert.Single(after!.MediaSources).Indexing!.State);
        var states = new List<string>();
        while (subscriber.Reader.TryRead(out var message))
        {
            using var json = System.Text.Json.JsonDocument.Parse(message.Data);
            states.Add(json.RootElement.GetProperty("indexing").GetProperty("state").GetString()!);
            Assert.Equal(id, json.RootElement.GetProperty("sourceId").GetGuid());
        }
        // A slow build can publish multiple indexing progress events; lifecycle transitions stay ordered.
        Assert.Equal(new[] { "indexing", "saving", "ready" },
            states.Where((state, index) => index == 0 || state != states[index - 1]));
    }

    [Fact]
    public async Task Cancelled_build_does_not_leave_a_running_indicator()
    {
        SeedSource();
        var progress = new IndexingProgress(_store, new MediaServer.Api.Realtime.SseRealtimeNotifier(), TimeProvider.System);
        var service = new RemuxIndexService(_database, new CatalogPathSandbox(), _store,
            NullLogger<RemuxIndexService>.Instance, progress);
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BuildAsync(candidate, cancelled.Token));
        Assert.Equal("waiting", progress.Read(candidate.Key, candidate.AbsolutePath, "mkv")!.State);
    }

    [Fact]
    public async Task Sidecar_candidates_keep_each_owner_and_skip_unpublished_or_removed_sources()
    {
        var first = SeedSource("first.mp4", container: "mp4");
        var second = SeedSource("second.mp4", container: "mp4");
        var hidden = SeedSource("hidden.mp4", container: "mp4", published: false);
        var removed = SeedSource("removed.mp4", container: "mp4", removed: true);
        var tracks = new Dictionary<Guid, Guid>();
        foreach (var sourceId in new[] { first, second, hidden, removed })
        {
            var trackId = Guid.NewGuid();
            var path = $"{trackId}.mka";
            await File.WriteAllBytesAsync(AbsolutePath(path), TinyMatroska());
            _database.MediaStreams.Add(new MediaStream
            {
                Id = trackId, MediaSourceId = sourceId, StreamType = StreamType.Audio,
                Index = 1, IsExternal = true, ExternalPath = path,
            });
            tracks.Add(sourceId, trackId);
        }
        await _database.SaveChangesAsync();

        var pending = await Service().PendingAsync(10, CancellationToken.None);

        Assert.Equal(2, pending.Count);
        foreach (var sourceId in new[] { first, second })
        {
            var candidate = Assert.Single(pending, candidate => candidate.SourceId == sourceId);
            Assert.Equal(tracks[sourceId], candidate.Key);
            Assert.Equal(tracks[sourceId], candidate.StreamId);
            Assert.Equal(_database.MediaSources.Single(source => source.Id == sourceId).MediaItemId, candidate.ItemId);
        }
    }

    [Fact]
    public async Task A_matroska_source_without_an_index_is_pending()
    {
        var id = SeedSource();

        var pending = await Service().PendingAsync(10, CancellationToken.None);

        Assert.Equal(id, Assert.Single(pending).Key);
    }

    [Fact]
    public async Task An_mp4_source_is_not_pending_because_it_has_nothing_to_gain()
    {
        SeedSource("film.mp4", container: "mp4");

        Assert.Empty(await Service().PendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task An_unpublished_item_is_not_pending()
    {
        SeedSource(published: false);

        Assert.Empty(await Service().PendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task A_tombstoned_item_is_not_pending()
    {
        SeedSource(removed: true);

        Assert.Empty(await Service().PendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task A_source_whose_file_is_gone_is_not_pending()
    {
        SeedSource(onDisk: false);

        Assert.Empty(await Service().PendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task A_source_that_already_has_a_current_index_is_not_pending()
    {
        var service = Service();
        SeedSource();
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));

        Assert.True(await service.BuildAsync(candidate, CancellationToken.None));

        Assert.Empty(await service.PendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task A_source_whose_file_changed_becomes_pending_again()
    {
        var service = Service();
        SeedSource();
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));
        await service.BuildAsync(candidate, CancellationToken.None);

        await File.WriteAllBytesAsync(
            AbsolutePath(), [.. TinyMatroska(), 0x00], CancellationToken.None);

        Assert.Single(await service.PendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Pending_stops_at_the_limit()
    {
        SeedSource("a.mkv");
        SeedSource("b.mkv");
        SeedSource("c.mkv");

        Assert.Equal(2, (await Service().PendingAsync(2, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Building_stores_something_the_store_will_hand_back()
    {
        var service = Service();
        var id = SeedSource();
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));

        Assert.True(await service.BuildAsync(candidate, CancellationToken.None));

        var index = _store.Load(id, AbsolutePath());
        Assert.NotNull(index);
        var track = Assert.Single(index.Tracks);
        Assert.Equal("V_MPEGH/ISO/HEVC", track.CodecId);
        Assert.Single(track.Samples);
    }

    [Fact]
    public async Task A_file_with_no_tracks_is_not_indexed()
    {
        var service = Service();
        var id = SeedSource(content: [0x00, 0x01, 0x02, 0x03]);
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));

        Assert.False(await service.BuildAsync(candidate, CancellationToken.None));

        Assert.Null(_store.Load(id, AbsolutePath()));
    }

    [Fact]
    public async Task Building_a_file_that_vanished_is_not_an_error()
    {
        var service = Service();
        SeedSource();
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));
        File.Delete(AbsolutePath());

        Assert.False(await service.BuildAsync(candidate, CancellationToken.None));
    }

    [Fact]
    public async Task Pruning_removes_indexes_whose_source_is_gone_and_keeps_the_rest()
    {
        var service = Service();
        var live = SeedSource();
        var candidate = Assert.Single(await service.PendingAsync(10, CancellationToken.None));
        await service.BuildAsync(candidate, CancellationToken.None);

        // An index left behind by a title deleted while the server was down.
        var orphan = Guid.NewGuid();
        _store.Save(orphan, AbsolutePath(), new MatroskaIndex { SourceLength = 1 });

        Assert.Equal(1, await service.PruneAsync(CancellationToken.None));

        Assert.Contains(live, _store.Stored());
        Assert.DoesNotContain(orphan, _store.Stored());
    }

    [Fact]
    public async Task Losing_only_the_index_cache_requeues_eligible_sources_without_touching_media_or_catalog()
    {
        var original = TinyMatroska();
        var id = SeedSource(content: original);
        SeedSource("direct.mp4", container: "mp4", content: [1, 2, 3]);
        var service = Service();
        var first = Assert.Single(await service.PendingAsync(8, CancellationToken.None));
        Assert.True(await service.BuildAsync(first, CancellationToken.None));
        Directory.Delete(Path.Combine(_root, "remux-index"), recursive: true);

        var restoredStore = new RemuxIndexStore(_root, NullLogger<RemuxIndexStore>.Instance);
        var restarted = new RemuxIndexService(_database, new CatalogPathSandbox(), restoredStore, NullLogger<RemuxIndexService>.Instance);
        var pending = Assert.Single(await restarted.PendingAsync(8, CancellationToken.None));
        Assert.Equal(id, pending.Key);
        Assert.True(await restarted.BuildAsync(pending, CancellationToken.None));
        Assert.True(restoredStore.IsCurrent(id, AbsolutePath()));
        Assert.Empty(await restarted.PendingAsync(8, CancellationToken.None));
        Assert.Equal(original, await File.ReadAllBytesAsync(AbsolutePath()));
        Assert.Equal(2, await _database.MediaSources.CountAsync());
    }

    [Fact]
    public async Task A_temporarily_unavailable_source_keeps_its_index_during_orphan_pruning()
    {
        var id = SeedSource(content: TinyMatroska());
        var service = Service();
        Assert.True(await service.BuildAsync(Assert.Single(await service.PendingAsync(8, CancellationToken.None)), CancellationToken.None));
        var library = Path.Combine(_root, "library");
        Directory.Move(library, library + "-offline");
        Assert.Empty(await service.PendingAsync(8, CancellationToken.None));
        Assert.Equal(0, await service.PruneAsync(CancellationToken.None));
        Assert.Contains(id, _store.Stored());
        Directory.Move(library + "-offline", library);
        Assert.True(_store.IsCurrent(id, AbsolutePath()));
    }

    public void Dispose()
    {
        _database.Dispose();
        _connection.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
