using System.Net;
using System.Text;
using MediaServer.Api.Discovery;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace MediaServer.Api.Tests.Discovery;

public sealed class TorznabSourceTests
{
    private const string Endpoint = "https://indexer.example/api/v2.0/indexers/demo/results/torznab";
    private const string Magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567";
    private const string Caps = """
        <caps><limits max="50"/><searching>
          <search available="yes" supportedParams="q"/>
          <movie-search available="yes" supportedParams="tmdbid,imdbid,q,year"/>
        </searching><categories><category id="2000" name="Movies"/></categories></caps>
        """;
    private const string Empty = "<rss><channel><title>Example</title></channel></rss>";
    private const string Match = "<rss><channel><item><title>Film</title><link>/dl/film</link></item></channel></rss>";

    [Fact]
    public async Task Jackett_capabilities_and_movie_id_return_release_metadata_and_deduplicate_links()
    {
        var feed = $"""
            <rss xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel><title>Jackett</title>
              <item><title>Film.1080p.WEB-DL</title><jackettindexer id="demo">Demo</jackettindexer>
                <comments>https://tracker.example/topic/42?from=search&amp;sort=new</comments>
                <enclosure url="https://indexer.example/dl/demo?token=ticket" length="8192"/>
                <torznab:attr name="seeders" value="17"/></item>
              <item><title>Duplicate</title><link>https://indexer.example/dl/demo?token=ticket</link></item>
              <item><title>Magnet</title><torznab:attr name="magneturl" value="{Magnet}"/></item>
              <item><title>Unrelated host</title><enclosure url="https://other.example/x"/></item>
            </channel></rss>
            """;
        var (source, handler) = Source(Endpoint, Xml(Caps), Xml(feed));

        var results = await source.SearchAsync("Film", 2021, 123, "tt0000123", default);

        Assert.Collection(handler.Requests, caps =>
        {
            Assert.Equal("/api/v2.0/indexers/demo/results/torznab/api", caps.AbsolutePath);
            Assert.Equal("caps", Param(caps, "t"));
            Assert.Equal("test-key", Param(caps, "apikey"));
        }, search =>
        {
            Assert.Equal("movie", Param(search, "t"));
            Assert.Equal("123", Param(search, "tmdbid"));
            Assert.Null(Param(search, "imdbid"));
            Assert.Equal("50", Param(search, "limit"));
            Assert.Equal("2000", Param(search, "cat"));
        });
        Assert.Collection(results, item =>
        {
            Assert.Equal("Demo", item.Source);
            Assert.Equal("1080p", item.Quality);
            Assert.Equal(8192L, item.SizeBytes);
            Assert.Equal(17, item.Seeders);
            Assert.Equal("https://tracker.example/topic/42?from=search&sort=new", item.DetailsUri?.AbsoluteUri);
        }, item =>
        {
            Assert.Equal("Jackett", item.Source);
            Assert.Null(item.SizeBytes);
            Assert.Null(item.Seeders);
            Assert.Null(item.DetailsUri);
            Assert.Equal(Magnet, item.DownloadUri.OriginalString);
        });
    }

    [Theory]
    [InlineData("/topic/42")]
    [InlineData("file:///topic/42")]
    [InlineData("https://member:password@tracker.example/topic/42")]
    [InlineData("https://indexer.example/dl/film")]
    public async Task Unusable_details_links_keep_the_release_selectable(string details)
    {
        var feed = $"""
            <rss><channel><item><title>Film</title><link>/dl/film</link>
              <comments>{details}</comments></item></channel></rss>
            """;
        var (source, _) = Source(Endpoint, Xml(Caps), Xml(feed));

        var release = Assert.Single(await source.SearchAsync("Film", null, 123, null, default));

        Assert.Null(release.DetailsUri);
        Assert.Equal("https://indexer.example/dl/film", release.DownloadUri.AbsoluteUri);
    }

    [Fact]
    public async Task Empty_id_search_falls_back_to_supported_movie_title_and_year()
    {
        var (source, handler) = Source(Endpoint + "/api", Xml(Caps), Xml(Empty), Xml(Match));

        Assert.Single(await source.SearchAsync("Léon & Co", 1994, 101, null, default));

        Assert.Equal(3, handler.Requests.Count);
        var fallback = handler.Requests[2];
        Assert.Equal("movie", Param(fallback, "t"));
        Assert.Equal("Léon & Co", Param(fallback, "q"));
        Assert.Equal("1994", Param(fallback, "year"));
        Assert.Equal("2000", Param(fallback, "cat"));
        Assert.Null(Param(fallback, "tmdbid"));
    }

    [Fact]
    public async Task Imdb_only_source_receives_the_digits_of_the_title_id()
    {
        const string caps = "<caps><searching><movie-search available='yes' supportedParams='imdbid'/></searching></caps>";
        var (source, handler) = Source(Endpoint, Xml(caps), Xml(Empty));

        Assert.Empty(await source.SearchAsync("Film", 1993, 10, "tt0107290", default));
        var query = handler.Requests[1];
        Assert.Equal("movie", Param(query, "t"));
        Assert.Equal("0107290", Param(query, "imdbid"));
        Assert.Null(Param(query, "tmdbid"));
        Assert.Null(Param(query, "q"));
    }

    [Fact]
    public async Task Tries_tmdb_then_imdb_then_title_in_each_category_pass()
    {
        var (source, handler) = Source(Endpoint, Xml(Caps), Xml(Empty), Xml(Empty), Xml(Empty),
            Xml(Empty), Xml(Empty), Xml(Empty));
        Assert.Empty(await source.SearchAsync("Film", 1993, 10, "tt0107290", default));
        Assert.Equal("caps", Param(handler.Requests[0], "t"));
        var searches = handler.Requests.Skip(1).ToArray();
        Assert.Equal(new string?[] { "2000", "2000", "2000", null, null, null }, searches.Select(u => Param(u, "cat")));
        foreach (var pass in searches.Chunk(3))
        {
            Assert.Equal("10", Param(pass[0], "tmdbid"));
            Assert.Null(Param(pass[0], "q"));
            Assert.Null(Param(pass[1], "tmdbid"));
            Assert.Equal("0107290", Param(pass[1], "imdbid"));
            Assert.Null(Param(pass[2], "imdbid"));
            Assert.Equal("Film", Param(pass[2], "q"));
            Assert.Equal("1993", Param(pass[2], "year"));
        }
    }

    [Theory]
    [InlineData("<movie-search available='yes' supportedParams='imdbid'/>", "movie", "imdbid", "0107290")]
    [InlineData("<search available='yes'/>", "search", "q", "Film 1993")]
    public async Task Returns_release_from_indexer_that_only_finds_it_without_category(
        string mode, string type, string parameter, string value)
    {
        var caps = $"<caps><limits max='12'/><searching>{mode}</searching><categories><category id='2000'/></categories></caps>";
        var (source, handler) = Source(Endpoint, Xml(caps), Xml(Empty), Xml(Match));

        var release = Assert.Single(await source.SearchAsync("Film", 1993, 10, "tt0107290", default));

        Assert.Equal("Film", release.Title);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("2000", Param(handler.Requests[1], "cat"));
        Assert.Null(Param(handler.Requests[2], "cat"));
        Assert.All(handler.Requests.Skip(1), uri =>
        {
            Assert.Equal(type, Param(uri, "t"));
            Assert.Equal(value, Param(uri, parameter));
            Assert.Equal("12", Param(uri, "limit"));
        });
    }

    [Theory]
    [InlineData("tt0000000", null)]
    [InlineData("tt12", null)]
    [InlineData("tt１２３４５６７", null)]
    [InlineData("tt0123456&year=1990", null)]
    [InlineData("tt0012345", "0012345")]
    [InlineData("00012345", "00012345")]
    public void Normalizes_only_numeric_movie_ids(string id, string? expected) =>
        Assert.Equal(expected, MovieIdentity.ImdbDigits(id));

    [Fact]
    public async Task Free_text_search_sends_the_query_without_movie_filters()
    {
        var (source, handler) = Source(Endpoint, Xml(Caps), Xml(Match));
        const string text = "Сериал S01E02 & friends+extras";

        Assert.Single(await source.SearchAsync(text, null, null, null, default, textOnly: true));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("caps", Param(handler.Requests[0], "t"));
        var query = handler.Requests[1];
        Assert.Equal("search", Param(query, "t"));
        Assert.Equal(text, Param(query, "q"));
        Assert.Equal("50", Param(query, "limit"));
        Assert.Null(Param(query, "cat"));
        Assert.Null(Param(query, "year"));
    }

    [Fact]
    public async Task Generic_text_only_indexer_uses_its_explicit_endpoint_and_title_with_year()
    {
        var (source, handler) = Source("https://indexer.example/api.php",
            Xml("<caps><searching><search available='yes'/></searching></caps>"), Xml(Empty));

        await source.SearchAsync("Film", 2020, 123, "tt0000123", default);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(Param(handler.Requests[1], "cat"));
        Assert.Equal("/api.php", handler.Requests[0].AbsolutePath);
        Assert.Equal("search", Param(handler.Requests[1], "t"));
        Assert.Equal("Film 2020", Param(handler.Requests[1], "q"));
    }

    [Theory]
    [InlineData("<error code='100' description='sensitive upstream message'/>")]
    [InlineData("<!DOCTYPE rss [<!ENTITY key 'sensitive upstream message'>]><rss>&key;</rss>")]
    [InlineData("<html><body>sensitive upstream message</body></html>")]
    public async Task Rejects_upstream_errors_and_nonfeeds_without_disclosing_their_body(string body)
    {
        var (source, _) = Source(Endpoint, Xml(Caps), Xml(body));
        var error = await Assert.ThrowsAsync<ContentSourceException>(() => source.SearchAsync("Film", null, 1, null, default));
        Assert.DoesNotContain("sensitive upstream message", error.Message);
        Assert.DoesNotContain("test-key", error.Message);
    }

    [Fact]
    public async Task Same_origin_torrent_endpoint_can_serve_bytes_or_redirect_to_magnet()
    {
        var torrent = Encoding.ASCII.GetBytes("d4:infod4:name4:demoee");
        var (source, handler) = Source(Endpoint, Redirect("/files/demo"), new(HttpStatusCode.OK) { Content = new ByteArrayContent(torrent) },
            Redirect(Magnet));

        var file = await source.ResolveAsync(Found("https://indexer.example/download/demo"), default);
        Assert.Equal(torrent, Convert.FromBase64String(file.TorrentFileBase64!));
        Assert.Null(file.Magnet);
        var magnetRedirect = await source.ResolveAsync(Found("https://indexer.example/download/other"), default);
        var magnet = await source.ResolveAsync(Found(Magnet), default);
        Assert.Equal(new ReleasePayload(Magnet, null), magnetRedirect);
        Assert.Equal(magnetRedirect, magnet);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, u => Assert.Null(Param(u, "apikey")));
    }

    [Theory]
    [InlineData("https://unrelated.example/file")]
    [InlineData("http://indexer.example/file")]
    [InlineData("file:///download")]
    public async Task Redirects_outside_the_configured_origin_are_never_requested(string target)
    {
        var (source, handler) = Source(Endpoint, Redirect(target));
        await Assert.ThrowsAsync<ContentSourceException>(() => source.ResolveAsync(Found("https://indexer.example/dl/demo"), default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Oversize_payload_and_html_download_errors_are_reported()
    {
        var tooLarge = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        tooLarge.Content.Headers.ContentLength = 17 * 1024 * 1024;
        var (source, _) = Source(Endpoint, tooLarge, Xml("<html>sign in</html>"));
        var result = Found("https://indexer.example/dl/demo");
        await Assert.ThrowsAsync<ContentSourceException>(() => source.ResolveAsync(result, default));
        await Assert.ThrowsAsync<ContentSourceException>(() => source.ResolveAsync(result, default));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://user@indexer.example/api")]
    [InlineData("https://indexer.example/api?apikey=inline")]
    public async Task Invalid_source_configuration_never_sends_a_request(string endpoint)
    {
        var (source, handler) = Source(endpoint);
        Assert.False(source.IsConfigured);
        await Assert.ThrowsAsync<ContentSourceException>(() => source.SearchAsync("Film", null, null, null, default));
        Assert.Empty(handler.Requests);
    }

    private static FoundRelease Found(string link) => new("Film", "Tracker", null, null, null, new Uri(link));
    private static string? Param(Uri uri, string key) =>
        QueryHelpers.ParseQuery(uri.Query).TryGetValue(key, out var value) ? value.ToString() : null;

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/xml"),
    };

    private static HttpResponseMessage Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static (TorznabSource Source, FeedHandler Handler) Source(string endpoint, params HttpResponseMessage[] responses)
    {
        var handler = new FeedHandler(responses);
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TORZNAB_URL"] = endpoint,
            ["TORZNAB_API_KEY"] = "test-key",
        }).Build();
        return (new TorznabSource(new HttpClient(handler), settings), handler);
    }

    private sealed class FeedHandler(HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
