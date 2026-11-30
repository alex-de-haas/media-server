using MediaServer.Api.Diagnostics;
using MediaServer.Api.Hosty;

namespace MediaServer.Api.Tests.Diagnostics;

public sealed class RotatingDiagnosticLogTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("media-diagnostics").FullName;

    [Fact]
    public async Task Repeated_concurrent_writes_keep_two_bounded_complete_generations_in_cache()
    {
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var cache = Path.Combine(root, "cache");
        var directory = RotatingDiagnosticLog.DirectoryFor(new HostyOptions
        {
            AppId = "fixture", CoreOrigin = "http://localhost", AppDataDir = data, AppCacheDirOverride = cache,
        });
        var legacy = Path.Combine(data, "requests.log");
        await File.WriteAllTextAsync(legacy, "historical diagnostics");
        var path = Path.Combine(directory, "requests.log");
        using var log = new RotatingDiagnosticLog(path, maximumBytes: 80);
        await Task.WhenAll(Enumerable.Range(0, 80).Select(i => log.AppendAsync($"request-{i:D3}", default)));
        var generations = Directory.GetFiles(directory);
        Assert.Equal(2, generations.Length);
        foreach (var file in generations)
        {
            Assert.InRange(new FileInfo(file).Length, 1, 80);
            Assert.All(await File.ReadAllLinesAsync(file), line => Assert.Matches(@"^request-\d{3}$", line));
        }
        await log.AppendAsync(new string('a', 1000), default);
        Assert.Contains("[Oversized diagnostic record omitted]", await File.ReadAllLinesAsync(path));
        Assert.Equal("historical diagnostics", await File.ReadAllTextAsync(legacy));
    }

    [Fact]
    public void Adopts_exact_streams_from_both_historical_locations_preserving_conflicts_and_active_writers()
    {
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
        var cache = Path.Combine(root, "cache");
        var settings = new HostyOptions { AppId = "fixture", CoreOrigin = "http://localhost", AppDataDir = data, AppCacheDirOverride = cache };
        var archive = Directory.CreateDirectory(Path.Combine(cache, "diagnostics", "legacy")).FullName;
        var request = Path.Combine(data, "requests.log");
        var playback = Path.Combine(logs, "playback-diagnostics.log");
        File.WriteAllText(request, "old requests");
        File.WriteAllText(playback, "old playback");
        File.WriteAllText(Path.Combine(archive, "data-requests.log"), "foreign copy");
        File.WriteAllText(Path.Combine(logs, "unrelated.log"), "unrelated");
        void Adopt() => LegacyDiagnosticLogs.Adopt(settings, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        using (new FileStream(playback, FileMode.Open, FileAccess.Write, FileShare.None)) Adopt();
        Assert.True(File.Exists(playback));
        Assert.Equal("old requests", File.ReadAllText(request));
        Assert.Equal("foreign copy", File.ReadAllText(Path.Combine(archive, "data-requests.log")));
        File.Delete(Path.Combine(archive, "data-requests.log"));
        Adopt();
        Assert.False(File.Exists(request));
        Assert.False(File.Exists(playback));
        Assert.Equal("old requests", File.ReadAllText(Path.Combine(archive, "data-requests.log")));
        Assert.Equal("old playback", File.ReadAllText(Path.Combine(archive, "logs-playback-diagnostics.log")));
        File.WriteAllText(request, "new writer");
        Adopt();
        Assert.Equal("new writer", File.ReadAllText(request));
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(logs, "unrelated.log")));
    }

    [Fact]
    public void Interrupted_archive_resumes_only_its_exact_prefix_and_preserves_a_replacement_source()
    {
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var cache = Path.Combine(root, "cache");
        var hosty = new HostyOptions { AppId = "fixture", CoreOrigin = "http://localhost", AppDataDir = data, AppCacheDirOverride = cache };
        var source = Path.Combine(data, "requests.log");
        var bytes = "original historical stream"u8.ToArray();
        File.WriteAllBytes(source, bytes);
        void Adopt(string? stopAt = null) => LegacyDiagnosticLogs.Adopt(hosty, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            stage => { if (stage == stopAt) throw new IOException("Simulated shutdown"); });
        Adopt("receipt");
        var archive = Path.Combine(cache, "diagnostics", "legacy", "data-requests.log");
        using var receipt = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(archive + ".receipt.json"));
        var part = archive + "." + receipt.RootElement.GetProperty("Transfer").GetGuid().ToString("N") + ".part";
        File.WriteAllText(part, "unknown");
        Adopt();
        Assert.Equal("unknown", File.ReadAllText(part));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        File.WriteAllBytes(part, bytes[..4]);
        Adopt("detached");
        Assert.False(File.Exists(source));
        Assert.Equal(bytes, File.ReadAllBytes(archive));
        File.WriteAllText(source, "replacement stream");
        Adopt();
        Assert.Equal("replacement stream", File.ReadAllText(source));
        Assert.Equal(bytes, File.ReadAllBytes(archive));
        Assert.False(File.Exists(Path.Combine(data, ".hosty-legacy-requests.log")));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
