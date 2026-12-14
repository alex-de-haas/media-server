using Imposter.Abstractions;
using MediaServer.Api.Catalogs;
using MediaServer.Api.Data;
using MediaServer.Api.Library;
using MediaServer.Api.Probe;
using MediaServer.Api.Tests.Jellyfin;
using MediaServer.Api.Transcoding;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests.Transcoding;

public sealed class TranscodeRecoveryTests : IDisposable
{
    private readonly JellyfinDatabase _database = new();
    private readonly TestTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly string _root = Directory.CreateTempSubdirectory("transcode-recovery-").FullName;
    private readonly Guid _source = Guid.NewGuid(), _item = Guid.NewGuid(), _catalog = Guid.NewGuid();
    private readonly ServiceProvider _services;
    private readonly ITranscodeEngine _engine;
    private int _failures, _probes;
    private Action? _duringProbe;
    private MediaServerDbContext Db => _database.Context;

    public TranscodeRecoveryTests()
    {
        Db.Catalogs.Add(new Catalog { Id = _catalog, Name = "Movies", Root = _root });
        Db.MediaItems.Add(new MediaItem { Id = _item, CatalogId = _catalog, PublicId = "movie", Title = "Film" });
        Db.MediaSources.Add(new MediaSource { Id = _source, MediaItemId = _item, Path = "in.mkv", Container = "mkv" });
        Db.SaveChanges();

        var probe = IMediaProbe.Imposter();
        probe.ProbeAsync(Arg<string>.Any(), Arg<CancellationToken>.Any()).Returns((string path, CancellationToken ct) =>
        {
            if (++_probes <= _failures) throw new IOException("Temporary import failure");
            _duringProbe?.Invoke();
            return Task.FromResult(new ProbeResult("mkv", 10, null, 50, []));
        });
        var engine = ITranscodeEngine.Imposter();
        engine.GetProgressAsync(Arg<string>.Any(), Arg<CancellationToken>.Any())
            .Returns((string id, CancellationToken ct) => Task.FromResult(new JobSnapshot(id, "Film", "Completed", true, 100, 0, 0, 0, null)));
        _engine = engine.Instance();
        _services = new ServiceCollection()
            .AddLogging()
            .AddScoped(_ => _database.Create())
            .AddSingleton<ICatalogPathSandbox, CatalogPathSandbox>()
            .AddSingleton(probe.Instance())
            .AddScoped<TranscodeOutputImporter>()
            .AddScoped<ExtractOutputImporter>()
            .BuildServiceProvider();
    }

    private TranscodeCoordinator Coordinator(ITranscodeEngine? engine = null) =>
        new(engine ?? _engine, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TranscodeCoordinator>.Instance, _clock);

    private static TranscodeService Commands(MediaServerDbContext db, ITranscodeEngine engine) =>
        new(db, engine, new CatalogPathSandbox(), new(), new LibraryMoveGuard(db, new LibraryMoveQueue()),
            NullLogger<TranscodeService>.Instance);

    private TranscodeJob Seed(TranscodeJobKind kind, string path)
    {
        var job = new TranscodeJob
        {
            Id = Guid.NewGuid(), EngineJobId = Guid.NewGuid().ToString("N"), Kind = kind, MediaSourceId = _source,
            CatalogId = _catalog, MediaItemId = _item, State = TranscodeJobState.Running, InputPath = "in.mkv",
            VideoCodec = "copy", HardwareAcceleration = "none", CreatedAt = _clock.GetUtcNow(),
        };
        if (kind == TranscodeJobKind.Convert) job.OutputPath = path;
        else job.Outputs.Add(new TranscodeJobOutput { Id = Guid.NewGuid(), RelativePath = path, StreamType = StreamType.Audio });
        File.WriteAllText(Path.Combine(_root, path), "output");
        Db.TranscodeJobs.Add(job);
        Db.SaveChanges();
        return job;
    }

    [Theory]
    [InlineData(TranscodeJobKind.Convert)]
    [InlineData(TranscodeJobKind.Extract)]
    public async Task Failed_probe_retries_once_after_restart_without_engine_snapshot(TranscodeJobKind kind)
    {
        var seeded = Seed(kind, "out.mkv");
        _failures = 1;
        using (var first = Coordinator()) await first.ReconcileAsync(default);
        var pending = await Db.TranscodeJobs.AsNoTracking().SingleAsync();
        Assert.Equal(TranscodeJobState.Running, pending.State);
        Assert.Equal(_clock.GetUtcNow().AddSeconds(5), pending.ImportDueAt);
        Assert.False(pending.OutputImported);
        Assert.Null(pending.CompletedAt);
        using var requestDb = _database.Create();
        var commands = Commands(requestDb, _engine);
        await Assert.ThrowsAsync<LibraryFileBusyException>(() => commands.CancelAsync(seeded.Id, default));
        await Assert.ThrowsAsync<LibraryFileBusyException>(() => commands.RemoveAsync(seeded.Id, true, default));
        using var restarted = Coordinator(new DisabledTranscodeEngine());
        await restarted.ReconcileAsync(default);
        Assert.Equal(1, _probes);
        _clock.Advance(TimeSpan.FromSeconds(5));
        await restarted.ReconcileAsync(default);
        await restarted.ReconcileAsync(default);
        var done = await Db.TranscodeJobs.AsNoTracking().SingleAsync();
        Assert.True(done.OutputImported);
        Assert.Null(done.ImportDueAt);
        Assert.Equal(TranscodeJobState.Completed, done.State);
        Assert.Equal(2, _probes);
        if (kind == TranscodeJobKind.Convert)
            Assert.Equal(seeded.Id, (await Db.MediaSources.SingleAsync(s => s.Path == "out.mkv")).Id);
        else
            Assert.Equal(seeded.Outputs.Single().Id, (await Db.MediaStreams.SingleAsync(s => s.IsExternal)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_cancel_response_cannot_overwrite_a_pending_or_committed_import(bool retry)
    {
        var job = Seed(TranscodeJobKind.Convert, "out.mkv");
        _failures = retry ? 1 : 0;
        using var coordinator = Coordinator();
        var engine = ITranscodeEngine.Imposter();
        // The completion arrives while the cancellation HTTP request is in flight.
        engine.CancelAsync(Arg<string>.Any(), Arg<CancellationToken>.Any())
            .Returns((string id, CancellationToken ct) => coordinator.ReconcileAsync(ct));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var requestDb = _database.Create();
        var commands = Commands(requestDb, engine.Instance());
        if (retry)
        {
            await Assert.ThrowsAsync<LibraryFileBusyException>(() => commands.CancelAsync(job.Id, deadline.Token));
            var pending = await Db.TranscodeJobs.AsNoTracking().SingleAsync();
            Assert.Equal(TranscodeJobState.Running, pending.State);
            Assert.NotNull(pending.ImportDueAt);
            _clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.ReconcileAsync(deadline.Token);
        }
        else Assert.True(await commands.CancelAsync(job.Id, deadline.Token));

        var saved = await Db.TranscodeJobs.AsNoTracking().SingleAsync();
        Assert.Equal(TranscodeJobState.Completed, saved.State);
        Assert.True(saved.OutputImported);
        Assert.Null(saved.ImportDueAt);
        using var removeDb = _database.Create();
        Assert.True(await Commands(removeDb, new RecordingTranscodeEngine()).RemoveAsync(job.Id, false, deadline.Token));
    }

    [Fact]
    public async Task Late_completion_cannot_schedule_import_after_cancellation()
    {
        var job = Seed(TranscodeJobKind.Extract, "out.mka");
        using var requestDb = _database.Create();
        var commands = Commands(requestDb, new RecordingTranscodeEngine());
        var engine = ITranscodeEngine.Imposter();
        engine.GetProgressAsync(Arg<string>.Any(), Arg<CancellationToken>.Any())
            .Returns(async (string id, CancellationToken ct) =>
            {
                Assert.True(await commands.CancelAsync(job.Id, ct));
                return new JobSnapshot(id, "Film", "Completed", true, 100, 0, 0, 0, null);
            });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var coordinator = Coordinator(engine.Instance());
        await coordinator.ReconcileAsync(deadline.Token);
        var saved = await Db.TranscodeJobs.AsNoTracking().SingleAsync();
        Assert.Equal(TranscodeJobState.Cancelled, saved.State);
        Assert.Null(saved.ImportDueAt);
        Assert.Equal(0, _probes);
        using var removeDb = _database.Create();
        Assert.True(await Commands(removeDb, new RecordingTranscodeEngine()).RemoveAsync(job.Id, false, deadline.Token));
    }

    [Fact]
    public async Task Completion_event_during_timer_import_cannot_duplicate_a_version()
    {
        var job = Seed(TranscodeJobKind.Convert, "out.mkv");
        Seed(TranscodeJobKind.Convert, "active.mkv");
        var nextPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingTranscodeEngine();
        engine.ReadSnapshot = id =>
        {
            if (id == job.EngineJobId) return new(id, "Film", "Completed", true, 100, 0, 0, 0, null);
            if (_probes > 0) nextPass.TrySetResult();
            return new(id, "Other", "Running", false, 1, 0, 0, 0, null);
        };
        _duringProbe = () => engine.NotifyCompletion(job.EngineJobId);
        using var coordinator = Coordinator(engine);
        await coordinator.StartAsync(default);
        try { await nextPass.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { await coordinator.StopAsync(default); }
        Assert.Equal(1, _probes);
        Assert.Equal(job.Id, (await Db.MediaSources.SingleAsync(s => s.Path == "out.mkv")).Id);
        Assert.True((await Db.TranscodeJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).OutputImported);
    }

    [Fact]
    public async Task Persistent_failures_use_backoff_and_eventually_stop()
    {
        Seed(TranscodeJobKind.Convert, "out.mkv");
        _failures = 10;
        using var coordinator = Coordinator();
        foreach (var seconds in new[] { 5, 10, 20, 40 })
        {
            await coordinator.ReconcileAsync(default);
            Assert.Equal(_clock.GetUtcNow().AddSeconds(seconds), (await Db.TranscodeJobs.AsNoTracking().SingleAsync()).ImportDueAt);
            _clock.Advance(TimeSpan.FromSeconds(seconds));
        }
        await coordinator.ReconcileAsync(default);
        _clock.Advance(TimeSpan.FromDays(1));
        await coordinator.ReconcileAsync(default);
        Assert.Equal(5, _probes);
        var failed = await Db.TranscodeJobs.AsNoTracking().SingleAsync();
        Assert.Equal(TranscodeJobState.Failed, failed.State);
        Assert.Null(failed.ImportDueAt);
        Assert.NotNull(failed.Error);
    }

    [Fact]
    public async Task Migration_marks_matching_outputs_without_restoring_removed_versions_or_tracks()
    {
        var version = Seed(TranscodeJobKind.Convert, "existing.mkv");
        var track = Seed(TranscodeJobKind.Extract, "existing.mka");
        var removedVersion = Seed(TranscodeJobKind.Convert, "removed.mkv");
        var removedTrack = Seed(TranscodeJobKind.Extract, "removed.mka");
        Db.MediaSources.Add(new MediaSource { Id = Guid.NewGuid(), MediaItemId = _item, Path = "existing.mkv", Container = "mkv" });
        Db.MediaStreams.Add(new MediaStream { Id = Guid.NewGuid(), MediaSourceId = _source, IsExternal = true, ExternalPath = "existing.mka" });
        var oldSource = new MediaSource { Id = Guid.NewGuid(), MediaItemId = _item, Path = "removed.mkv", Container = "mkv" };
        var oldStream = new MediaStream { Id = Guid.NewGuid(), MediaSourceId = _source, IsExternal = true, ExternalPath = "removed.mka" };
        Db.AddRange(oldSource, oldStream);
        foreach (var job in new[] { version, track, removedVersion, removedTrack })
        {
            job.State = TranscodeJobState.Completed;
            job.CompletedAt = _clock.GetUtcNow();
        }
        await Db.SaveChangesAsync();
        // The user removed the library entries and kept the files on disk.
        Db.RemoveRange(oldSource, oldStream);
        await Db.SaveChangesAsync();
        Db.ChangeTracker.Clear();
        var migrator = Db.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261209103134_AddJackettSettings");
        await migrator.MigrateAsync("20261214075240_PersistTranscodeImport");
        var migrated = await Db.TranscodeJobs.AsNoTracking().ToDictionaryAsync(j => j.Id);
        Assert.True(migrated[version.Id].OutputImported);
        Assert.True(migrated[track.Id].OutputImported);
        foreach (var removed in new[] { removedVersion, removedTrack })
        {
            var historical = migrated[removed.Id];
            Assert.Equal(TranscodeJobState.Completed, historical.State);
            Assert.Equal(removed.CompletedAt, historical.CompletedAt);
            Assert.False(historical.OutputImported);
            Assert.Null(historical.ImportDueAt);
        }
        using var coordinator = Coordinator(new DisabledTranscodeEngine());
        await coordinator.ReconcileAsync(default);
        Assert.Equal(0, _probes);
        Assert.Equal(2, await Db.MediaSources.CountAsync());
        Assert.Equal(1, await Db.MediaStreams.CountAsync());
    }

    public void Dispose()
    {
        _services.Dispose();
        _database.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
