using System.Net;
using System.Text.Json;
using Imposter.Abstractions;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Discovery;
using MediaServer.Api.Hosty;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests.Configuration;

public sealed class JackettSettingsServiceTests : IDisposable
{
    private const string Address = "https://jackett.example/proxy";
    private const string FixtureKey = "fixture-original";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Dictionary<string, string> _keys = [];
    private readonly IHostyCoreSecrets _secrets;
    private readonly HttpClient _http;
    private readonly DirectoryHandler _directory = new();
    private bool _failSecretWrite;
    private string? _undeletableKey;
    private Func<Task>? _afterSecretWrite;

    public JackettSettingsServiceTests()
    {
        _connection.Open();
        _http = new HttpClient(_directory);
        var secrets = IHostyCoreSecrets.Imposter();
        secrets.GetSecretAsync(Arg<string>.Any(), Arg<CancellationToken>.Any())
            .Returns((string name, CancellationToken _) => Task.FromResult(_keys.GetValueOrDefault(name)!));
        secrets.SetSecretAsync(Arg<string>.Any(), Arg<string>.Any(), Arg<CancellationToken>.Any())
            .Returns((string name, string key, CancellationToken _) =>
            {
                _keys[name] = key;
                if (_failSecretWrite) throw new CoreSecretsUnavailableException("Uncertain write.");
                return _afterSecretWrite?.Invoke() ?? Task.CompletedTask;
            });
        secrets.DeleteSecretAsync(Arg<string>.Any(), Arg<CancellationToken>.Any())
            .Returns((string name, CancellationToken _) =>
            {
                if (name == _undeletableKey) throw new CoreSecretsUnavailableException("Temporary delete failure.");
                _keys.Remove(name);
                return Task.CompletedTask;
            });
        secrets.ListSecretKeysAsync(Arg<CancellationToken>.Any())
            .Returns((CancellationToken _) => Task.FromResult<IReadOnlyList<string>>(_keys.Keys.ToArray()));
        _secrets = secrets.Instance();
    }

    private MediaServerDbContext OpenDatabase() =>
        new(new DbContextOptionsBuilder<MediaServerDbContext>().UseSqlite(_connection).Options);

    private JackettSettingsService Service(MediaServerDbContext db) => new(db, _secrets, new JackettClient(_http),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["TORZNAB_URL"] = "https://legacy.example/api",
        }).Build(), NullLogger<JackettSettingsService>.Instance);

    [Fact]
    public async Task Migration_preserves_existing_settings_and_selection_survives_new_context()
    {
        await using (var db = OpenDatabase())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261119090644_AddTranscodeEncoderQuality");
            await new AppSettingsService(db).UpdateCustomReleaseGroupsAsync(["Existing group"], default);
            await db.Database.MigrateAsync();
            var service = Service(db);
            Assert.Null(await service.GetConnectionAsync(default));
            Assert.True((await service.ReadAsync(default)).LegacyConfigured);

            var saved = await service.SaveAsync(new(Address, FixtureKey, false, ["left", "LEFT", "right"]), default);
            Assert.Equal(["left", "right"], saved.SelectedIds);
            Assert.True(saved.HasApiKey);
            Assert.DoesNotContain(FixtureKey, JsonSerializer.Serialize(saved));
            Assert.DoesNotContain(FixtureKey, JsonSerializer.Serialize(await db.JackettSettings.AsNoTracking().SingleAsync()));
        }
        await using var reopened = OpenDatabase();
        Assert.Equal(["Existing group"], await new AppSettingsService(reopened).GetCustomReleaseGroupsAsync(default));
        var connection = Assert.IsType<JackettConnection>(await Service(reopened).GetConnectionAsync(default));
        Assert.Equal(Address + "/", connection.BaseUrl.AbsoluteUri);
        Assert.Equal(["left", "right"], connection.SelectedIds);
        Assert.Equal(FixtureKey, connection.ApiKey);
        Assert.False(connection.All);
    }

    [Fact]
    public async Task Retains_key_only_for_same_address_and_rotates_after_successful_test()
    {
        await using var db = OpenDatabase();
        await db.Database.MigrateAsync();
        var service = Service(db);
        await service.SaveAsync(new(Address, FixtureKey, true, []), default);
        var first = (await service.GetConnectionAsync(default))!;
        await service.SaveAsync(new(Address + "/", null, false, []), default);
        Assert.Equal(first.Revision, (await service.GetConnectionAsync(default))!.Revision);

        var directory = await service.DiscoverAsync(new(Address, null), default);
        Assert.Equal("Left tracker", Assert.Single(directory.Indexers).Name);
        var calls = _directory.Calls;
        await Assert.ThrowsAsync<InvalidJackettSettingsException>(() => service.DiscoverAsync(new(Address + "-other", ""), default));
        await Assert.ThrowsAsync<InvalidJackettSettingsException>(() => service.SaveAsync(new(Address + "-other", null, true, []), default));
        Assert.Equal(calls, _directory.Calls);

        _directory.Status = HttpStatusCode.Forbidden;
        await Assert.ThrowsAsync<ContentSourceException>(() => service.SaveAsync(new(Address, "fixture-bad", true, []), default));
        Assert.Equal(first.Revision, (await service.GetConnectionAsync(default))!.Revision);
        _directory.Status = HttpStatusCode.OK;
        await service.SaveAsync(new(Address + "-new", "fixture-new", true, []), default);
        var second = (await service.GetConnectionAsync(default))!;
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Equal("fixture-new", Assert.Single(_keys).Value);
    }

    [Fact]
    public async Task Database_failure_discards_the_staged_key_and_preserves_the_original()
    {
        await using var db = OpenDatabase();
        await db.Database.MigrateAsync();
        var service = Service(db);
        await service.SaveAsync(new(Address, FixtureKey, true, []), default);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_update BEFORE UPDATE ON JackettSettings BEGIN SELECT RAISE(ABORT, 'fixture failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.SaveAsync(new("https://new.example/", "fixture-next", true, []), default));
        Assert.Equal(FixtureKey, Assert.Single(_keys).Value);
        await using var reopened = OpenDatabase();
        Assert.Equal(Address + "/", (await Service(reopened).ReadAsync(default)).BaseUrl);
    }

    [Fact]
    public async Task Failed_Core_write_keeps_previous_address_and_key_active()
    {
        await using (var db = OpenDatabase())
        {
            await db.Database.MigrateAsync();
            var service = Service(db);
            await service.SaveAsync(new(Address, FixtureKey, true, []), default);
            _failSecretWrite = true;
            await Assert.ThrowsAsync<CoreSecretsUnavailableException>(() =>
                service.SaveAsync(new("https://new.example/", "fixture-next", false, ["left"]), default));
        }
        await using var reopened = OpenDatabase();
        var current = (await Service(reopened).GetConnectionAsync(default))!;
        Assert.Equal(Address + "/", current.BaseUrl.AbsoluteUri);
        Assert.Equal(FixtureKey, Assert.Single(_keys).Value);
        Assert.True(current.All);
    }

    [Fact]
    public async Task Reconciliation_after_restart_retries_failed_deletes_and_recovers_an_interrupted_save()
    {
        await using (var db = OpenDatabase())
        {
            await db.Database.MigrateAsync();
            var service = Service(db);
            await service.SaveAsync(new(Address, FixtureKey, true, []), default);
            _undeletableKey = Assert.Single(_keys).Key;
            await service.SaveAsync(new(Address, "fixture-current", true, []), default);
            Assert.Equal(2, _keys.Count);
        }

        // Core accepted this write before the previous process exited, prior to SQLite commit.
        var abandoned = "jackett.connection." + Guid.NewGuid().ToString("N");
        _keys.Add(abandoned, "fixture-abandoned");
        var unrelated = new[] { "other.connection." + new string('a', 32), abandoned + ".backup",
            "jackett.connection.short", "jackett.connection." + new string('A', 32) };
        foreach (var name in unrelated) _keys.Add(name, "unrelated");

        await using var reopened = OpenDatabase();
        var restarted = Service(reopened);
        await Assert.ThrowsAsync<CoreSecretsUnavailableException>(() => restarted.ReconcileCredentialsAsync(default));
        _undeletableKey = null;
        await restarted.ReconcileCredentialsAsync(default);
        await restarted.ReconcileCredentialsAsync(default);
        Assert.All(unrelated, name => Assert.Equal("unrelated", _keys[name]));
        Assert.Equal("fixture-current", (await restarted.GetConnectionAsync(default))!.ApiKey);
        Assert.Equal(unrelated.Length + 1, _keys.Count);
    }

    [Fact]
    public async Task Reconciliation_spares_a_key_that_another_request_is_still_staging()
    {
        await using var writer = OpenDatabase();
        await writer.Database.MigrateAsync();
        var service = Service(writer);
        await service.SaveAsync(new(Address, FixtureKey, true, []), default);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _afterSecretWrite = () => { staged.TrySetResult(); return resume.Task; };
        var rotation = service.SaveAsync(new(Address, "fixture-staged", true, []), default);
        try
        {
            await staged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var observer = OpenDatabase();
            await Service(observer).ReconcileCredentialsAsync(default);
            Assert.Equal(2, _keys.Count);
        }
        finally
        {
            resume.TrySetResult();
            await rotation;
        }
        Assert.Equal("fixture-staged", (await service.GetConnectionAsync(default))!.ApiKey);
        Assert.Equal("fixture-staged", Assert.Single(_keys).Value);
    }

    [Theory]
    [InlineData("file:///tracker", "left")]
    [InlineData("https://user:pass@tracker.example/", "left")]
    [InlineData("https://tracker.example/?apikey=fixture", "left")]
    [InlineData(Address, "../other")]
    [InlineData(Address, "all")]
    public async Task Rejects_invalid_address_and_tracker_ids_before_contacting_Jackett(string address, string id)
    {
        await using var db = OpenDatabase();
        await Assert.ThrowsAsync<InvalidJackettSettingsException>(() =>
            Service(db).SaveAsync(new(address, FixtureKey, false, [id]), default));
        Assert.Equal(0, _directory.Calls);
        Assert.Empty(_keys);
    }

    [Fact]
    public async Task Indexer_settings_require_admin_for_read_discover_and_save()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddScoped<AppSettingsService>(_ => throw new NotSupportedException());
        builder.Services.AddScoped<JackettSettingsService>(_ => throw new NotSupportedException());
        await using var app = builder.Build();
        app.MapSettingsEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Where(e => e.RoutePattern.RawText!.StartsWith("/api/settings/indexers")).ToList();
        Assert.Equal(3, endpoints.Count);
        Assert.All(endpoints, e => Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(), p => p.Policy == AppRoles.AdminPolicy));
    }

    private sealed class DirectoryHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent("<indexers><indexer id='left'><title>Left tracker</title></indexer></indexers>"),
            });
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _connection.Dispose();
    }
}
