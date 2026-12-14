using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.WebUtilities;
using MonoTorrent;
using OpenTelemetry;

namespace MediaServer.Api.Discovery;

public interface IContentSource
{
    Task<SourceSearchResult> SearchAsync(string title, int? year, int? tmdbId, string? imdbId, CancellationToken ct);
    Task<SourceSearchResult> SearchTextAsync(string query, CancellationToken ct);
    Task<ReleasePayload> ResolveAsync(FoundRelease release, CancellationToken ct);
}

public sealed record SourceSearchResult(bool Configured, IReadOnlyList<FoundRelease> Releases, IReadOnlyList<string> FailedTrackers);
internal sealed record ReleaseOrigin(string Revision, string TrackerId);
public sealed record FoundRelease(string Title, string Source, string? Quality, long? SizeBytes, int? Seeders, Uri DownloadUri)
{
    public Uri? DetailsUri { get; init; }
    internal ReleaseOrigin? Origin { get; init; }
}
public sealed record ReleasePayload(string? Magnet, string? TorrentFileBase64);
public sealed class ContentSourceException(string message) : Exception(message);

internal static class MovieIdentity
{
    // Torznab movie search uses the digits of an IMDb title ID and preserves leading zeroes.
    internal static string? ImdbDigits(string? id)
    {
        var digits = id?.StartsWith("tt", StringComparison.Ordinal) == true ? id[2..] : id;
        return digits is { Length: >= 7 } && digits.All(char.IsAsciiDigit) && digits.Any(c => c != '0') ? digits : null;
    }
}

internal sealed partial class TorznabSource(HttpClient http, Uri? endpoint, string? apiKey)
{
    private const int MaxResults = 100;
    private const int MaxFeedBytes = 4 * 1024 * 1024;
    private const int MaxTorrentBytes = 16 * 1024 * 1024;
    public TorznabSource(HttpClient http, IConfiguration configuration)
        : this(http, ParseEndpoint(configuration["TORZNAB_URL"]), configuration["TORZNAB_API_KEY"]?.Trim()) { }

    public bool IsConfigured => endpoint != null;

    internal static Uri? ParseEndpoint(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0
            || url.Fragment.Length != 0 || url.Query.Length != 0)
        {
            return null;
        }

        // Jackett's Copy Torznab Feed gives the indexer path. Generic providers may give an
        // actual API URL such as /api or /api.php, which must be kept verbatim.
        var path = url.AbsolutePath.TrimEnd('/');
        return path.Length == 0 || path.EndsWith("/torznab", StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(url) { Path = path + "/api" }.Uri
            : url;
    }

    internal async Task<IReadOnlyList<FoundRelease>> SearchAsync(string title, int? year, int? tmdbId,
        string? imdbId, CancellationToken ct, XElement? caps = null, bool textOnly = false)
    {
        caps ??= await QueryXmlAsync(new() { ["t"] = "caps" }, ct);
        if (caps.Name.LocalName != "caps")
            throw new ContentSourceException("The Torznab source returned invalid capabilities.");

        if (textOnly)
        {
            if (!Supports(caps.Element("searching")?.Element("search"), "q"))
                throw new ContentSourceException("The Torznab source does not support text search.");
            return await SearchFeedAsync(new() { ["t"] = "search", ["q"] = title, ["limit"] = SearchLimit(caps) }, ct);
        }

        if (caps.Element("categories")?.Elements("category").Any(c => (string?)c.Attribute("id") == "2000") == true)
        {
            var matches = await SearchMovieAsync(caps, title, year, tmdbId, imdbId, category: "2000", ct);
            if (matches.Count > 0) return matches;
        }

        return await SearchMovieAsync(caps, title, year, tmdbId, imdbId, category: null, ct);
    }

    private async Task<IReadOnlyList<FoundRelease>> SearchMovieAsync(XElement caps, string title, int? year,
        int? tmdbId, string? imdbId, string? category, CancellationToken ct)
    {
        var searching = caps.Element("searching");
        var movie = searching?.Element("movie-search");
        var general = searching?.Element("search");
        var query = new Dictionary<string, string?> { ["limit"] = SearchLimit(caps) };
        if (category != null)
            query["cat"] = category;

        var movieIds = new (string Name, string? Value)[]
        {
            ("tmdbid", tmdbId is > 0 ? tmdbId.Value.ToString(CultureInfo.InvariantCulture) : null),
            ("imdbid", MovieIdentity.ImdbDigits(imdbId)),
        };
        var searchedById = false;
        foreach (var (name, value) in movieIds)
        {
            if (value == null || !Supports(movie, name))
                continue;
            searchedById = true;
            query["t"] = "movie";
            query[name] = value;
            var results = await SearchFeedAsync(query, ct);
            if (results.Count != 0) return results;
            query.Remove(name);
        }

        var movieText = Supports(movie, "q");
        if (!movieText && !Supports(general, "q"))
        {
            if (searchedById) return [];
            throw new ContentSourceException("The Torznab source does not support a search for this movie.");
        }
        query["t"] = movieText ? "movie" : "search";
        query["q"] = title;
        if (year is > 0)
        {
            if (movieText && Supports(movie, "year"))
                query["year"] = year.Value.ToString(CultureInfo.InvariantCulture);
            else
                query["q"] = $"{title} {year.Value}";
        }

        return await SearchFeedAsync(query, ct);
    }

    private static string SearchLimit(XElement caps) =>
        (int.TryParse((string?)caps.Element("limits")?.Attribute("max"), out var max) && max > 0
            ? Math.Min(max, MaxResults) : MaxResults).ToString(CultureInfo.InvariantCulture);

    private static bool Supports(XElement? mode, string parameter)
    {
        if (!string.Equals((string?)mode?.Attribute("available"), "yes", StringComparison.OrdinalIgnoreCase))
            return false;
        // Generic search by q is implicit on older indexers.
        var parameters = (string?)mode!.Attribute("supportedParams") ?? (mode.Name.LocalName == "search" ? "q" : "");
        return parameters.Split(',', StringSplitOptions.TrimEntries).Contains(parameter, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyList<FoundRelease>> SearchFeedAsync(Dictionary<string, string?> query, CancellationToken ct)
    {
        var root = await QueryXmlAsync(query, ct);
        var channel = root.Element("channel");
        if (root.Name.LocalName != "rss" || channel == null)
            throw new ContentSourceException("The Torznab source returned an invalid release feed.");

        var results = new List<FoundRelease>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in channel.Elements("item"))
        {
            var title = ((string?)item.Element("title"))?.Trim();
            var enclosure = item.Element("enclosure");
            var url = DownloadUri((string?)enclosure?.Attribute("url")) ?? DownloadUri(FeedAttribute(item, "magneturl"))
                ?? DownloadUri((string?)item.Element("link"));
            if (string.IsNullOrEmpty(title) || url == null || !seen.Add(url.AbsoluteUri))
                continue;

            var source = (string?)item.Element("jackettindexer") ?? (string?)item.Element("prowlarrindexer")
                ?? (string?)channel.Element("title");
            var size = Number((string?)item.Element("size")) ?? Number((string?)enclosure?.Attribute("length"))
                ?? Number(FeedAttribute(item, "size"));
            var seeders = Number(FeedAttribute(item, "seeders"));
            var quality = ResolutionRegex().Match(title);
            results.Add(new FoundRelease(title, string.IsNullOrWhiteSpace(source) ? endpoint!.Host : source.Trim(),
                quality.Success ? quality.Value : null, size, seeders <= int.MaxValue ? (int?)seeders : null, url)
            {
                DetailsUri = ParseDetailsUri((string?)item.Element("comments"), url),
            });
            if (results.Count >= MaxResults)
                break;
        }
        return results;
    }

    private static string? FeedAttribute(XElement item, string name) =>
        (string?)item.Elements().FirstOrDefault(e => e.Name.LocalName == "attr"
            && string.Equals((string?)e.Attribute("name"), name, StringComparison.OrdinalIgnoreCase))?.Attribute("value");

    private static long? Number(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null;

    private static Uri? ParseDetailsUri(string? value, Uri downloadUri) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme is ("http" or "https") && uri.UserInfo.Length == 0 && uri != downloadUri
            ? uri : null;

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(4320p|2160p|1440p|1080[pi]|720p|576[pi]|480[pi]|8k|4k)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResolutionRegex();

    internal async Task<XElement> QueryXmlAsync(Dictionary<string, string?> query, CancellationToken ct)
    {
        if (endpoint == null)
            throw new ContentSourceException("Configure the Torznab source URL in Hosty app settings.");
        if (!string.IsNullOrWhiteSpace(apiKey))
            query["apikey"] = apiKey;
        var uri = new Uri(QueryHelpers.AddQueryString(endpoint.AbsoluteUri, query));
        var (bytes, _) = await FetchAsync(uri, MaxFeedBytes, allowRedirect: false, ct);
        XElement root;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxFeedBytes,
            });
            root = XElement.Load(reader);
        }
        catch (XmlException)
        {
            throw new ContentSourceException("The Torznab source returned malformed XML.");
        }

        if (root.Name.LocalName == "error")
        {
            var code = (string?)root.Attribute("code");
            throw new ContentSourceException(code is "100" or "101" or "102"
                ? "The Torznab source denied access. Check the API key and indexer configuration."
                : "The Torznab source rejected the request.");
        }
        return root;
    }

    private Uri? DownloadUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || endpoint == null || !Uri.TryCreate(endpoint, value, out var uri))
            return null;
        if (uri.Scheme == "magnet")
            return MagnetLink.TryParse(uri.AbsoluteUri, out _) ? uri : null;
        // Resolve only files served by the configured source. Jackett's download endpoint
        // handles tracker authentication itself and can also redirect to a magnet.
        return uri.Scheme == endpoint.Scheme && uri.IdnHost == endpoint.IdnHost && uri.Port == endpoint.Port
            && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }

    public async Task<ReleasePayload> ResolveAsync(FoundRelease release, CancellationToken ct)
    {
        var uri = DownloadUri(release.DownloadUri.OriginalString)
            ?? throw new ContentSourceException("The selected release has an unsupported download link.");
        for (var hop = 0; hop <= 3; hop++)
        {
            if (uri.Scheme == "magnet")
                return new ReleasePayload(uri.AbsoluteUri, null);

            var (bytes, redirect) = await FetchAsync(uri, MaxTorrentBytes, allowRedirect: true, ct);
            if (redirect == null)
            {
                if (bytes.Length == 0 || bytes[0] != (byte)'d')
                    throw new ContentSourceException("The selected release did not return a torrent file.");
                return new ReleasePayload(null, Convert.ToBase64String(bytes));
            }

            if (!Uri.TryCreate(uri, redirect, out var target) || DownloadUri(target.AbsoluteUri) == null)
                throw new ContentSourceException("The selected release redirected to an unsupported location.");
            uri = target;
        }
        throw new ContentSourceException("The selected release redirected too many times.");
    }

    private async Task<(byte[] Bytes, Uri? Redirect)> FetchAsync(Uri uri, int maxBytes, bool allowRedirect, CancellationToken ct)
    {
        // Some indexers put credentials in the download path as well as in the query.
        using var suppression = SuppressInstrumentationScope.Begin();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(http.Timeout);
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (allowRedirect && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
                return ([], response.Headers.Location);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ContentSourceException("The Torznab source denied access. Check the API key and indexer configuration.");
            if (!response.IsSuccessStatusCode)
                throw new ContentSourceException($"The Torznab source returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > maxBytes)
                throw new ContentSourceException("The Torznab response exceeds the size limit.");
            await response.Content.LoadIntoBufferAsync(maxBytes, timeout.Token);
            return (await response.Content.ReadAsByteArrayAsync(timeout.Token), null);
        }
        catch (HttpRequestException)
        {
            throw new ContentSourceException("The Torznab response could not be retrieved within the configured limits.");
        }
        catch (IOException)
        {
            throw new ContentSourceException("The Torznab response could not be read.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ContentSourceException("The Torznab source timed out.");
        }
    }
}
