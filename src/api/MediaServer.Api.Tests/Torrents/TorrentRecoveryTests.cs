using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MediaServer.Api.Data;
using MediaServer.Api.Pipeline;
using MediaServer.Api.Tests.Jellyfin;
using MediaServer.Api.Tests.Pipeline;
using MediaServer.Api.Torrents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests.Torrents;

public sealed class TorrentRecoveryTests
{
    private static readonly DateTimeOffset Added = DateTimeOffset.UnixEpoch;
    private static TorrentSnapshot Snapshot(string hash, int percent, int elapsed = 1) =>
        new(hash, hash, percent == 100 ? "Seeding" : "Downloading", percent == 100, percent,
            0, 0, 0, 0, 10, AddedAt: Added, ElapsedSeconds: elapsed);

    private static string Frame(string type, TorrentSnapshot snapshot) =>
        "data: " + JsonSerializer.Serialize(new { type, infoHash = snapshot.InfoHash, snapshot }) + "\n\n";

    // A final event lets the test wait for all buffered frames without sleeping.
    private const string Done = "data: {\"type\":\"errored\",\"infoHash\":\"done\"}\n\n";

    private static RemoteTorrentEngine Create(Responses handler)
    {
        var client = new RemoteTorrentEngine(new HttpClient(handler) { BaseAddress = new Uri("http://engine.local/") },
            new(), NullLogger<RemoteTorrentEngine>.Instance);
        client.DownloadErrored += (_, hash) => { if (hash == "done") handler.Drained.TrySetResult(); };
        return client;
    }

    [Fact]
    public async Task Reconnect_recovers_completion_and_removal_before_replaying_buffered_progress()
    {
        var active = Snapshot("movie", 40);
        var gone = Snapshot("gone", 30);
        var complete = Snapshot("MOVIE", 100, 4);
        var handler = new Responses(
            connection => connection < 2 ? [active, gone, Snapshot("other", 20)] : [complete, Snapshot("other", 50, 5)],
            connection => connection == 1 ? Frame("metadata-received", gone) :
                Frame("progress", active) + Frame("completed", complete) + Frame("completed", gone with { Complete = true }) +
                Frame("progress", Snapshot("other", 80, 8)) + Frame("progress", Snapshot("other", 60, 6)) + Done);
        using var engine = Create(handler);
        var completions = new List<(string Hash, string? Path)>();
        engine.DownloadCompleted += (_, hash) => completions.Add((hash, engine.GetFiles(hash).FirstOrDefault()?.RelativePath));
        await engine.StartAsync(default);
        try
        {
            await handler.Drained.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, handler.Connections);
            Assert.Equal(3, handler.Lists);
            Assert.Equal(3, handler.VpnReads);
            Assert.Equal(3, handler.DhtReads);
            Assert.Equal(("movie", "movie.mkv"), Assert.Single(completions));
            Assert.True(engine.GetSnapshot("movie")?.Complete);
            Assert.Equal(80, engine.GetSnapshot("other")!.PercentComplete);
            Assert.Null(engine.GetSnapshot("gone"));
            Assert.Empty(engine.GetFiles("gone"));
            Assert.Equal(2, handler.FileReads);
        }
        finally { await engine.StopAsync(default); }
    }

    private static async Task<Guid> SeedDownloadAsync(JellyfinDatabase database, string hash)
    {
        var catalog = Guid.NewGuid();
        var download = Guid.NewGuid();
        var item = Guid.NewGuid();
        database.Context.Catalogs.Add(new Catalog { Id = catalog, Name = "Movies", Root = Path.GetTempPath() });
        database.Context.Downloads.Add(new Download
        {
            Id = download, CatalogId = catalog, InfoHash = hash, SavePath = Path.GetTempPath(),
            State = DownloadState.Downloading, AddedAt = Added
        });
        database.Context.IngestItems.Add(new IngestItem
        {
            Id = item, CatalogId = catalog, DownloadId = download, Stage = IngestStage.Download,
            Status = IngestStatus.Pending, CreatedAt = Added, UpdatedAt = Added
        });
        await database.Context.SaveChangesAsync();
        return item;
    }

    [Fact]
    public async Task Timer_and_recovered_completion_wait_for_files_and_enqueue_ingest_once()
    {
        using var database = new JellyfinDatabase();
        var item = await SeedDownloadAsync(database, "movie");
        var queue = new PipelineQueue();
        using var services = new ServiceCollection().AddScoped(_ => database.Create())
            .AddScoped<DownloadFileService>().AddSingleton<IPipelineQueue>(queue).BuildServiceProvider();
        var handler = new Responses(_ => [Snapshot("movie", 100)], _ => Done) { HoldList = true };
        using var engine = Create(handler);
        using var coordinator = new TorrentCoordinator(engine, services.GetRequiredService<IServiceScopeFactory>(),
            new NullRealtimeNotifier(), NullLogger<TorrentCoordinator>.Instance);
        await engine.StartAsync(default);
        try
        {
            await handler.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.HandleCompletedAsync("movie");
            Assert.Equal(DownloadState.Downloading, database.Context.Downloads.AsNoTracking().Single().State);
            handler.ResumeList.TrySetResult();
            await handler.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.HandleCompletedAsync("movie");
            await coordinator.HandleCompletedAsync("movie");
            Assert.Equal(DownloadState.Completed, database.Context.Downloads.AsNoTracking().Single().State);
            Assert.Single(database.Context.SourceFiles);
            queue.Enqueue(Guid.Empty);
            await using var messages = queue.DequeueAllAsync(default).GetAsyncEnumerator();
            Assert.True(await messages.MoveNextAsync());
            Assert.Equal(item, messages.Current);
            Assert.True(await messages.MoveNextAsync());
            Assert.Equal(Guid.Empty, messages.Current);
        }
        finally { await engine.StopAsync(default); }
    }

    [Fact]
    public async Task Delayed_completion_cannot_finish_a_replacement_with_the_same_hash_and_known_files()
    {
        using var database = new JellyfinDatabase();
        var queue = new PipelineQueue();
        using var services = new ServiceCollection().AddScoped(_ => database.Create())
            .AddScoped<DownloadFileService>().AddSingleton<IPipelineQueue>(queue).BuildServiceProvider();
        using var engine = Create(new Responses(_ => [Snapshot("new", 100)], _ => Done));
        using var coordinator = new TorrentCoordinator(engine, services.GetRequiredService<IServiceScopeFactory>(),
            new NullRealtimeNotifier(), NullLogger<TorrentCoordinator>.Instance);
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DownloadCompleted += (_, hash) => completed.TrySetResult(hash);
        await engine.StartAsync(default);
        string oldHash;
        try { oldHash = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { await engine.StopAsync(default); }

        // The event is already queued. Its handler starts after the same hash has been re-added.
        await engine.RemoveAsync(oldHash, false, default);
        await SeedDownloadAsync(database, oldHash);
        await engine.AddAsync(new TorrentSource.Magnet("magnet:?xt=urn:btih:0123456789012345678901234567890123456789"),
            Path.Combine(Path.GetTempPath(), ".incoming", "replacement"), true, default);
        Assert.False(engine.GetSnapshot(oldHash)!.Complete);
        Assert.Single(engine.GetFiles(oldHash));
        await coordinator.HandleCompletedAsync(oldHash);
        var replacement = await database.Context.Downloads.AsNoTracking().SingleAsync();
        Assert.Equal(DownloadState.Downloading, replacement.State);
        Assert.Null(replacement.CompletedAt);
        Assert.Empty(database.Context.SourceFiles);
        queue.Enqueue(Guid.Empty);
        await using var messages = queue.DequeueAllAsync(default).GetAsyncEnumerator();
        Assert.True(await messages.MoveNextAsync());
        Assert.Equal(Guid.Empty, messages.Current);
    }

    [Fact]
    public async Task A_slow_list_cannot_undo_a_concurrent_delete_or_add()
    {
        var old = Snapshot("old", 50);
        var handler = new Responses(_ => [old], _ => Frame("progress", old) + Done) { HoldList = true };
        using var engine = Create(handler);
        await engine.StartAsync(default);
        try
        {
            await handler.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await engine.RemoveAsync("old", false, default);
            await engine.AddAsync(new TorrentSource.Magnet("magnet:?xt=urn:btih:0123456789012345678901234567890123456789"),
                Path.Combine(Path.GetTempPath(), ".incoming", "test"), true, default);
            handler.ResumeList.TrySetResult();
            await handler.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("new", Assert.Single(engine.GetAllSnapshots()).InfoHash);
            Assert.Equal("new.mkv", Assert.Single(engine.GetFiles("new")).RelativePath);
            Assert.Null(engine.GetSnapshot("old"));
        }
        finally { await engine.StopAsync(default); }
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_roster_and_a_complete_frame_retries_files()
    {
        var complete = Snapshot("movie", 100);
        var handler = new Responses(connection => connection == 0 ? [Snapshot("keep", 10)] : null,
            _ => Frame("completed", complete) + Frame("progress", complete) + Frame("completed", complete) + Done)
        { FailFirstFileRead = true };
        using var engine = Create(handler);
        var completions = new List<int>();
        engine.DownloadCompleted += (_, hash) => completions.Add(engine.GetFiles(hash).Count);
        await engine.StartAsync(default);
        try
        {
            await handler.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(10, engine.GetSnapshot("keep")!.PercentComplete);
            Assert.Equal(1, Assert.Single(completions));
            Assert.Equal(2, handler.FileReads);
        }
        finally { await engine.StopAsync(default); }
    }

    [Fact]
    public void Repeated_lists_and_late_files_belong_to_only_one_registration()
    {
        var roster = new TorrentRoster();
        var original = Snapshot("h", 100, 10);
        var first = Assert.Single(roster.Reconcile([original], roster.Revision));
        Assert.True(roster.TryComplete(first));
        Assert.Empty(roster.Reconcile([original], roster.Revision));
        var replacement = Snapshot("h", 5) with { AddedAt = Added.AddMinutes(1) };
        roster.Reconcile([replacement], roster.Revision);
        Assert.False(roster.StoreFiles(first, [new(0, "wrong", 1)]));
        Assert.Null(roster.Observe("h", original));
        Assert.Empty(roster.Files("h"));
        Assert.Equal(5, roster.Get("h")!.PercentComplete);
        Assert.Single(roster.Reconcile([replacement with { Complete = true, PercentComplete = 100 }], roster.Revision));
    }

    [Fact]
    public void Delete_and_readd_reject_buffered_completion_from_the_previous_registration()
    {
        var roster = new TorrentRoster();
        var original = Snapshot("hash", 40);
        roster.Reconcile([original], roster.Revision);
        var beforeRemoval = roster.Revision;
        roster.Remove("hash");
        Assert.Null(roster.Register(original, beforeRemoval));
        var descriptor = original with { AddedAt = null, ElapsedSeconds = null, PercentComplete = 0 };
        var replacement = roster.Register(descriptor, roster.Revision);
        Assert.NotNull(replacement);
        Assert.Null(roster.Observe("hash", original with { Complete = true, PercentComplete = 100 }));
        Assert.Equal(descriptor, roster.Get("hash"));
        Assert.Same(replacement, roster.Observe("hash", original with { AddedAt = Added.AddHours(1) }));
        roster.Remove("hash");
        roster.Reconcile([], roster.Revision);
        Assert.Null(roster.Observe("hash", original));
        Assert.NotNull(roster.Observe("hash", original with { AddedAt = Added.AddHours(2) }));
    }

    [Fact]
    public void A_bad_or_legacy_list_cannot_clear_or_rewind_an_existing_download()
    {
        var roster = new TorrentRoster();
        var done = Snapshot("movie", 100) with { AddedAt = null, ElapsedSeconds = null };
        roster.Reconcile([done], roster.Revision);
        Assert.Throws<InvalidDataException>(() => roster.Reconcile([Snapshot("bad", 10), Snapshot("BAD", 30)], roster.Revision));
        Assert.Null(roster.Observe("movie", done with { Complete = false, PercentComplete = 40 }));
        Assert.Equal(done, Assert.Single(roster.All()));
    }

    private sealed class Responses(Func<int, TorrentSnapshot[]?> list, Func<int, string> frames) : HttpMessageHandler
    {
        public int Connections, Lists, VpnReads, DhtReads, FileReads;
        public bool HoldList, FailFirstFileRead;
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeList { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            if (request.Method == HttpMethod.Post)
                return Json(new TorrentDescriptor("new", "New", null, false, []));
            switch (path)
            {
                case "/events":
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(frames(++Connections), Encoding.UTF8, "text/event-stream")
                    };
                case "/downloads":
                    Lists++;
                    var items = list(Connections);
                    if (HoldList && Connections > 0)
                    {
                        ListStarted.TrySetResult();
                        await ResumeList.Task.WaitAsync(ct);
                    }
                    return items is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(items);
                case "/vpn": VpnReads++; return Json<VpnStatus?>(null);
                case "/dht": DhtReads++; return Json<DhtStatus?>(null);
                default:
                    if (!path.EndsWith("/files", StringComparison.Ordinal)) throw new InvalidOperationException(path);
                    if (++FileReads == 1 && FailFirstFileRead) return new(HttpStatusCode.ServiceUnavailable);
                    return Json(new[] { new TorrentFileInfo(0, path.Split('/')[2] + ".mkv", 10) });
            }
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
