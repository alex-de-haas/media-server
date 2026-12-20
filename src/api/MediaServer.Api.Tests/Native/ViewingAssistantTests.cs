using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MediaServer.Api.Catalogs;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Hosty;
using MediaServer.Api.Native;
using MediaServer.Api.Native.Playback;
using MediaServer.Api.Remux;
using MediaServer.Api.Tests.Jellyfin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests.Native;

public sealed class ViewingAssistantTests
{
    [Fact]
    public async Task Public_route_requires_a_viewer_and_has_a_separate_budget()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddScoped<MediaServerDbContext>();
        builder.Services.AddScoped<ViewingContextReader>();
        builder.Services.AddScoped<ViewingAssistantClient>();
        builder.Services.AddSingleton(new MediaServerSettings());
        await using var app = builder.Build();
        app.MapGroup(NativeEndpoints.RoutePrefix).AllowPublic().MapViewingAssistant();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToArray();
        Assert.Equal(2, routes.Length);
        Assert.All(routes, route =>
        {
            Assert.NotEmpty(route.Metadata.GetOrderedMetadata<IAuthorizeData>());
            Assert.NotNull(route.Metadata.GetMetadata<PublicSurfaceAttribute>());
            Assert.Equal(ViewingAssistantEndpoints.RatePolicy, route.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
        });
    }

    [Fact]
    public async Task Only_earlier_watched_episodes_of_this_profile_and_series_reach_the_provider()
    {
        using var sample = new Sample();
        var db = sample.Db;
        var series = sample.Item(MediaKind.Series, "Harbour");
        var first = sample.Season(series, 1);
        var second = sample.Season(series, 2);
        var current = sample.Episode(second, 3, "ENDING", watched: true);
        sample.Episode(first, 1, "The captain hid the letter.");
        sample.Episode(second, 1, "The letter was found.");
        sample.Episode(first, 2, "SKIPPED", watched: false);
        sample.Episode(first, 3, "OTHER VIEWER", viewer: sample.Other);
        sample.Episode(second, 4, "LATER");
        sample.Episode(second, 2, "OVERLAP").IndexNumberEnd = 3;
        sample.Episode(first, 4, "REMOVED").RemovedAt = DateTimeOffset.UtcNow;
        sample.Episode(first, 5, "PRIVATE").PublicId = null;
        sample.Episode(sample.Season(series, 0), 1, "SPECIAL");
        sample.Episode(sample.Season(sample.Item(MediaKind.Series, "Another show"), 1), 1, "UNRELATED");
        var source = sample.Source(current);
        await db.SaveChangesAsync();

        var provider = new Provider("S01E01", "S02E01");
        var request = sample.Question(source) with { PreviousQuestion = "Who hid it?", PreviousAnswer = "The captain." };
        var answer = Assert.IsType<Ok<ViewingAnswer>>(await sample.Ask(request, provider)).Value!;
        Assert.Equal(["S01E01", "S02E01"], answer.Sources);
        var data = provider.Input;
        Assert.Equal("Who hid it?", data.GetProperty("previousQuestion").GetString());
        var context = data.GetProperty("context");
        Assert.Equal("Harbour", context.GetProperty("title").GetString());
        Assert.Equal(["The captain hid the letter.", "The letter was found."],
            context.GetProperty("sources").EnumerateArray().Select(e => e.GetProperty("text").GetString()));
        Assert.DoesNotContain("ENDING", data.GetRawText());
        Assert.DoesNotContain("viewer", data.GetRawText());
        Assert.DoesNotContain(source.Path, data.GetRawText());
        Assert.False(db.ChangeTracker.HasChanges());

        Assert.IsType<UnprocessableEntity>(await sample.Ask(request, new Provider("S02E04")));
        Assert.IsType<UnprocessableEntity>(await sample.Ask(request, new Provider()));
    }

    [Fact]
    public async Task Movie_reads_only_the_selected_sidecar_up_to_the_pause_and_rechecks_after_rewind()
    {
        using var sample = new Sample();
        var movie = sample.Item(MediaKind.Movie, "Island");
        sample.Summary(movie, "ENDING");
        var source = sample.Source(movie);
        sample.Subtitle(source, 1, "default.srt");
        var chosen = sample.Subtitle(source, 2, "selected.srt");
        File.WriteAllText(Path.Combine(sample.Root, "default.srt"), "1\n00:00:02,000 --> 00:00:03,000\nWRONG");
        File.WriteAllText(Path.Combine(sample.Root, "selected.srt"),
            "1\n00:00:02,000 --> 00:00:03,000\nПривет\n\n2\n00:00:04,000 --> 00:00:06,000\nTOO LATE");
        await sample.Db.SaveChangesAsync();
        var request = sample.Question(source) with { SubtitleStreamId = chosen.Id };
        var provider = new Provider("00:00:05");
        Assert.IsType<Ok<ViewingAnswer>>(await sample.Ask(request, provider));
        var scene = Assert.Single(provider.Input.GetProperty("context").GetProperty("sources").EnumerateArray());
        Assert.Equal("Привет", scene.GetProperty("text").GetString());
        Assert.DoesNotContain("ENDING", provider.Input.GetRawText());
        Assert.IsType<UnprocessableEntity>(await sample.Ask(request with { PositionTicks = 1 }, provider));
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Embedded_Matroska_cues_use_track_ordinal_and_timestamp_scale()
    {
        using var sample = new Sample();
        var source = sample.Source(sample.Item(MediaKind.Movie, "Island"));
        sample.Subtitle(source, 3, null);
        await sample.Db.SaveChangesAsync();
        var videoPath = Path.Combine(sample.Root, source.Path);
        File.WriteAllBytes(videoPath, [1]);
        var index = new MatroskaIndex { TimestampScale = 2_000_000, SourceLength = 1 };
        index.Tracks.Add(new IndexedTrack
        {
            Number = 7, Ordinal = 3, Kind = IndexedTrackKind.Subtitle, CodecId = "S_TEXT/UTF8",
            SampleDurations = [500, 500], CueText = ["Already shown", "Not yet"],
            Samples = { new(2000, 0, 1, true), new(2500, 1, 1, true) }
        });
        sample.Indexes.Save(source.Id, videoPath, index);
        var provider = new Provider("00:00:05");
        var request = sample.Question(source);
        Assert.IsType<Ok<ViewingAnswer>>(await sample.Ask(request, provider));
        Assert.Contains("Already shown", provider.Input.GetRawText());
        Assert.DoesNotContain("Not yet", provider.Input.GetRawText());

        var changed = new Provider { ChangedBinding = true };
        Assert.Equal(503, ((IStatusCodeHttpResult)await sample.Ask(request, changed)).StatusCode);
        Assert.Equal(0, changed.Calls);
        var failed = new Provider { Status = HttpStatusCode.BadGateway };
        Assert.Equal(503, ((IStatusCodeHttpResult)await sample.Ask(request, failed)).StatusCode);
        var missing = request with { MediaSourceId = Guid.NewGuid() };
        Assert.IsType<NotFound>(await sample.Ask(missing, failed));
        Assert.Equal(1, failed.Calls);
    }

    [Fact]
    public async Task No_provider_calls_for_disabled_invalid_unavailable_or_unknown_viewer()
    {
        using var sample = new Sample();
        var source = sample.Source(sample.Item(MediaKind.Movie, "Island"));
        await sample.Db.SaveChangesAsync();
        var question = sample.Question(source);
        var provider = new Provider();
        Assert.IsType<NotFound>(await sample.Ask(question, provider, enabled: false));
        Assert.IsType<UnauthorizedHttpResult>(await sample.Ask(question, provider, viewer: "unknown"));
        Assert.IsType<BadRequest>(await sample.Ask(question with { Question = " " }, provider));
        Assert.IsType<BadRequest>(await sample.Ask(question with { PositionTicks = -1 }, provider));
        Assert.IsType<BadRequest>(await sample.Ask(question with { Question = new string('a', 501) }, provider));
        Assert.IsType<NotFound>(await sample.Ask(question with { PositionTicks = long.MaxValue }, provider));
        Assert.IsType<NotFound>(await sample.Ask(question with { ItemId = Guid.NewGuid() }, provider));
        Assert.IsType<UnprocessableEntity>(await sample.Ask(question, provider));
        Assert.Equal(0, provider.Calls);
    }

    private sealed class Provider(params string[] labels) : HttpMessageHandler
    {
        internal bool ChangedBinding { get; init; }
        internal JsonElement Input { get; private set; }
        internal int Calls { get; private set; }
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var descriptor = new
            {
                appId = "test.provider", key = "default", implementationId = "connection", installationId = "install",
                kind = "live", version = 1, capabilities = new[] { "grounded-text" }, available = true,
                url = "http://127.0.0.1:3010/api/live/v1"
            };
            const string root = "http://core/api/internal/apps/media/providers/live";
            if (request.RequestUri!.Host == "core")
            {
                Assert.Equal("Bearer private-service", request.Headers.Authorization?.ToString());
                if (request.Method == HttpMethod.Get)
                {
                    Assert.Equal(root + "?named=true", request.RequestUri.AbsoluteUri);
                    return new HttpResponseMessage { Content = JsonContent.Create(new { providers = new[] { descriptor } }) };
                }
                Assert.Equal(root + "/token", request.RequestUri.AbsoluteUri);
                var selection = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal("install", selection.GetProperty("installationId").GetString());
                Assert.Equal("connection", selection.GetProperty("implementationId").GetString());
                Assert.False(selection.TryGetProperty("input", out _));
                var provider = ChangedBinding ? descriptor with { implementationId = "other" } : descriptor;
                return new HttpResponseMessage { Content = JsonContent.Create(new { token = "scoped", provider }) };
            }
            Calls++;
            Assert.Equal("http://host.docker.internal:3010/api/live/v1/answers", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer scoped", request.Headers.Authorization?.ToString());
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.NotEmpty(payload.GetProperty("sourceLabels").EnumerateArray());
            Input = JsonSerializer.Deserialize<JsonElement>(payload.GetProperty("input").GetString()!);
            return new HttpResponseMessage(Status)
            {
                Content = JsonContent.Create(new { answer = "The captain.", sources = labels })
            };
        }
    }

    private sealed class Sample : IDisposable
    {
        private readonly JellyfinDatabase database = new();
        internal MediaServerDbContext Db => database.Context;
        internal string Root { get; } = Directory.CreateTempSubdirectory().FullName;
        internal RemuxIndexStore Indexes { get; }
        private readonly Catalog catalog;
        private readonly AppUser viewer = new() { HostUserId = "viewer", DisplayName = "Viewer" };
        internal AppUser Other { get; } = new() { HostUserId = "other", DisplayName = "Other" };

        internal Sample()
        {
            catalog = new Catalog { Id = Guid.NewGuid(), Name = "TV", Root = Root, Type = CatalogType.Series };
            Db.Catalogs.Add(catalog);
            Db.AppUsers.AddRange(viewer, Other);
            Db.SaveChanges();
            Indexes = new RemuxIndexStore(Root, NullLogger<RemuxIndexStore>.Instance);
        }

        internal MediaItem Item(MediaKind kind, string title)
        {
            var item = new MediaItem { Id = Guid.NewGuid(), Kind = kind, Title = title,
                PublicId = Guid.NewGuid().ToString("N"), CatalogId = catalog.Id };
            Db.MediaItems.Add(item);
            return item;
        }

        internal MediaItem Season(MediaItem series, int number)
        {
            var season = Item(MediaKind.Season, "Season");
            season.SeriesId = series.Id;
            season.IndexNumber = number;
            return season;
        }

        internal MediaItem Episode(MediaItem season, int number, string overview, bool watched = true, AppUser? viewer = null)
        {
            var item = Item(MediaKind.Episode, overview);
            item.SeriesId = season.SeriesId;
            item.SeasonId = season.Id;
            item.ParentIndexNumber = season.IndexNumber;
            item.IndexNumber = number;
            Summary(item, overview);
            Db.UserItemData.Add(new UserItemData { AppUserId = (viewer ?? this.viewer).Id, MediaItemId = item.Id, Played = watched });
            return item;
        }

        internal void Summary(MediaItem item, string overview) =>
            Db.MetadataRecords.Add(new MetadataRecord { Id = Guid.NewGuid(), MediaItemId = item.Id,
                Language = "en-US", Provider = "tmdb", Overview = overview });

        internal MediaSource Source(MediaItem item)
        {
            var source = new MediaSource { Id = Guid.NewGuid(), MediaItemId = item.Id, Path = "secret.mkv",
                Container = "mkv", DurationTicks = TimeSpan.FromHours(1).Ticks };
            Db.MediaSources.Add(source);
            return source;
        }

        internal MediaStream Subtitle(MediaSource source, int index, string? path)
        {
            var track = new MediaStream { Id = Guid.NewGuid(), StreamType = StreamType.Subtitle,
                Index = index, MediaSourceId = source.Id, IsExternal = path is not null, ExternalPath = path };
            Db.MediaStreams.Add(track);
            return track;
        }

        internal ViewingQuestion Question(MediaSource source) =>
            new(source.MediaItemId, source.Id, TimeSpan.FromSeconds(5).Ticks, "Who?");

        internal async Task<IResult> Ask(ViewingQuestion question, Provider provider, string viewer = "viewer", bool enabled = true)
        {
            var settings = new MediaServerSettings { ViewingAssistantEnabled = enabled };
            using var http = new HttpClient(provider, disposeHandler: false);
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, viewer)]));
            return await ViewingAssistantEndpoints.AskAsync(question, principal, Db, settings,
                new ViewingContextReader(Db, settings, new CatalogPathSandbox(), Indexes),
                new ViewingAssistantClient(http, new HostyOptions
                {
                    AppId = "media", ServiceToken = "private-service", CoreOrigin = "http://core",
                    AppDataDir = Root, RunningInContainer = true
                }), CancellationToken.None);
        }

        public void Dispose()
        {
            database.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
