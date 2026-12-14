using System.Collections.Concurrent;
using System.Net;
using Imposter.Abstractions;
using MediaServer.Api.Catalogs;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Discovery;
using MediaServer.Api.Hosty;
using MediaServer.Api.Tests.Pipeline;
using MediaServer.Api.Torrents;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests.Discovery;

public sealed class JackettClientTests
{
    private static readonly JackettConnection All = new(new Uri("https://jackett.example/proxy/"), "fixture-key", true, [], "original");

    [Fact]
    public async Task Discovery_uses_the_configured_list_and_only_returns_real_tracker_names_and_ids()
    {
        var fixture = new Fixture { Indexers = """
            <indexer id="one" configured="false"><title>Hidden</title></indexer>
            <indexer id="one" configured="true"><title>First tracker</title><link>https://tracker.example/</link></indexer>
            <indexer id="one" configured="true"><title>Duplicate</title></indexer>
            <indexer id="two-eight"/><indexer id="all"/><indexer id="../other"/><indexer id="tag:media"/>
            """ };
        var jackett = new JackettClient(new HttpClient(fixture));
        var trackers = await jackett.ListTrackersAsync(All.BaseUrl, All.ApiKey, default);
        Assert.Equal([new JackettTracker("one", "First tracker"), new JackettTracker("two-eight", "two-eight")], trackers);
        var request = Assert.Single(fixture.Requests);
        Assert.Equal("https://jackett.example/proxy/api/v2.0/indexers/all/results/torznab/api", request.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(request.Query);
        Assert.Equal("indexers", query["t"].ToString());
        Assert.Equal("true", query["configured"].ToString());
        Assert.Equal(All.ApiKey, query["apikey"].ToString());
    }

    [Fact]
    public async Task All_discovers_new_trackers_and_selection_changes_apply_to_the_next_search_and_grab()
    {
        var fixture = new Fixture();
        var jackett = new JackettClient(new HttpClient(fixture));
        Task<SourceSearchResult> Search(JackettConnection connection) =>
            jackett.SearchAsync(connection, "Fixture Movie", 2001, null, null, default);
        Assert.False((await Search(All)).Configured);
        fixture.Indexers = Entry("alpha", "Alpha") + Entry("beta", "Beta");
        var both = await Search(All);
        Assert.True(both.Configured);
        Assert.Equal(["Alpha", "Beta"], both.Releases.Select(r => r.Source));
        Assert.Empty(both.FailedTrackers);
        var beta = both.Releases[1];

        fixture.Indexers += Entry("new-one", "New");
        Assert.Equal(3, (await Search(All)).Releases.Count);
        fixture.Requests.Clear();
        var selected = All with { All = false, SelectedIds = ["beta"] };
        Assert.Equal(beta, Assert.Single((await Search(selected)).Releases));
        Assert.Equal(2, fixture.Requests.Count);
        Assert.All(fixture.Requests, request => Assert.DoesNotContain("/alpha/", request.AbsolutePath));

        var payload = await jackett.ResolveAsync(selected, beta, default);
        Assert.NotEmpty(payload.TorrentFileBase64!);
        Assert.Equal(new Uri("https://jackett.example/proxy/download/beta"), fixture.Requests.Last());
        fixture.Requests.Clear();
        await Assert.ThrowsAsync<ReleaseSourceChangedException>(() => jackett.ResolveAsync(selected, both.Releases[0], default));
        await Assert.ThrowsAsync<ReleaseSourceChangedException>(() => jackett.ResolveAsync(All with { Revision = "new-key" }, beta, default));
        await Assert.ThrowsAsync<ReleaseSourceChangedException>(() => jackett.ResolveAsync(All, beta with { Origin = null }, default));
        Assert.False((await Search(selected with { SelectedIds = [] })).Configured);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task A_broken_or_removed_tracker_does_not_hide_results_from_healthy_trackers()
    {
        var fixture = new Fixture { Indexers = Entry("alpha", "Alpha") + Entry("broken", "Unavailable") };
        var jackett = new JackettClient(new HttpClient(fixture));
        var selected = All with { All = false, SelectedIds = ["missing", "alpha", "broken"] };
        var result = await jackett.SearchAsync(selected, "Movie", null, null, null, default);
        Assert.Equal("Alpha", Assert.Single(result.Releases).Source);
        Assert.Equal(["missing", "Unavailable"], result.FailedTrackers);
        await Assert.ThrowsAsync<ContentSourceException>(() =>
            jackett.SearchAsync(selected with { SelectedIds = ["broken"] }, "Movie", null, null, null, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Switching_from_legacy_to_named_trackers_applies_to_search_and_download(bool textOnly)
    {
        using var harness = new PipelineTestHarness();
        using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TORZNAB_URL"] = "https://jackett.example/legacy/api.php",
            ["TORZNAB_API_KEY"] = "legacy-key",
        }).Build();
        var fixture = new Fixture { Indexers = Entry("alpha", "Alpha") + Entry("archive", "Film Archive") };
        var jackett = new JackettClient(new HttpClient(fixture));
        var secrets = IHostyCoreSecrets.Imposter();
        secrets.GetSecretAsync(Arg<string>.Any(), Arg<CancellationToken>.Any()).Returns(Task.FromResult(All.ApiKey));
        secrets.SetSecretAsync(Arg<string>.Any(), All.ApiKey, Arg<CancellationToken>.Any()).Returns(Task.CompletedTask);
        var settings = new JackettSettingsService(db, secrets.Instance(), jackett, config, NullLogger<JackettSettingsService>.Instance);
        var source = new ConfiguredContentSource(jackett, settings, config);
        const string query = "Titles & extras";
        Task<SourceSearchResult> Search() => textOnly
            ? source.SearchTextAsync(query, default)
            : source.SearchAsync(query, null, null, null, default);
        var legacy = Assert.Single((await Search()).Releases);
        Assert.All(fixture.Requests, uri => Assert.Equal("/legacy/api.php", uri.AbsolutePath));
        await settings.SaveAsync(new(All.BaseUrl.AbsoluteUri, All.ApiKey, true, []), default);
        Assert.Equal(["Alpha", "Film Archive"], (await Search()).Releases.Select(r => r.Source));
        await Assert.ThrowsAsync<ReleaseSourceChangedException>(() => source.ResolveAsync(legacy, default));

        await settings.SaveAsync(new(All.BaseUrl.AbsoluteUri, null, false, ["archive"]), default);
        var selections = new ReleaseSelections(TimeProvider.System);
        var response = textOnly
            ? await DiscoveryEndpoints.SearchText(query, source, selections, default)
            : await DiscoveryEndpoints.Search(query, null, null, null, source, selections, default);
        var release = Assert.Single(Assert.IsType<Ok<SearchReleasesResponse>>(response).Value!.Releases);
        Assert.Equal("Film Archive", release.Source);
        if (textOnly)
        {
            Assert.All(fixture.Requests.Select(uri => QueryHelpers.ParseQuery(uri.Query)).Where(args => args["t"] == "search"),
                args =>
                {
                    Assert.Equal(query, args["q"].ToString());
                    Assert.False(args.ContainsKey("cat"));
                });
        }

        var catalog = new Catalog { Name = "Movies", Type = CatalogType.Movie, Root = harness.Root };
        db.Catalogs.Add(catalog);
        await db.SaveChangesAsync();
        var grab = await DiscoveryEndpoints.Grab(release.Id, new(catalog.Id), source, selections,
            scope.ServiceProvider.GetRequiredService<CatalogService>(), scope.ServiceProvider.GetRequiredService<TorrentService>(), default);
        var download = await db.Downloads.FindAsync(Assert.IsType<Created<GrabReleaseResponse>>(grab).Value!.DownloadId);
        Assert.Equal(Fixture.ArchiveMagnet, download!.SourceUri);
        Assert.Equal("/proxy/download/archive", fixture.Requests.Last().AbsolutePath);
    }

    private static string Entry(string id, string name) =>
        $"<indexer id='{id}' configured='true'><title>{name}</title><caps><searching><search available='yes'/></searching></caps></indexer>";

    private sealed class Fixture : HttpMessageHandler
    {
        public const string ArchiveMagnet = "magnet:?xt=urn:btih:0000000000000000000000000000000000000001";
        public string Indexers { get; set; } = "";
        public ConcurrentQueue<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue(uri);
            Assert.Equal("jackett.example", uri.Host);
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath == "/legacy/api.php")
            {
                Assert.Equal("legacy-key", query["apikey"].ToString());
                return query["t"] == "caps" ? Xml("<caps><searching><search available='yes'/></searching></caps>")
                    : Xml("<rss><channel><item><title>Legacy</title><link>/proxy/download/old</link></item></channel></rss>");
            }
            if (uri.AbsolutePath.StartsWith("/proxy/download/", StringComparison.Ordinal))
            {
                Assert.Empty(query);
                if (uri.AbsolutePath == "/proxy/download/archive")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(ArchiveMagnet) } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("d4:infodee") });
            }
            Assert.Equal(All.ApiKey, query["apikey"].ToString());
            if (query["t"] == "indexers")
                return Xml($"<indexers>{Indexers}</indexers>");
            var id = uri.Segments[5].TrimEnd('/');
            Assert.Equal("search", query["t"].ToString());
            if (id == "broken") return Xml("<error code='900' description='raw provider details'/>");
            return Xml($"<rss><channel><item><title>Film</title><link>/proxy/download/{id}</link></item></channel></rss>");
        }

        private static Task<HttpResponseMessage> Xml(string value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) });
    }
}
