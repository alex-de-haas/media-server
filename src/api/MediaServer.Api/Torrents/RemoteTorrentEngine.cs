using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaServer.Api.Configuration;
using MediaServer.Api.Realtime;

namespace MediaServer.Api.Torrents;

/// <summary>
/// <see cref="ITorrentEngine"/> backed by the external <c>torrent-engine</c> app over its HTTP control
/// API + SSE stream. Downloading runs in that (VPN-isolated) app; this client mirrors its live state
/// into local caches from the event stream and re-raises the engine events the coordinator consumes.
/// Parsing (<see cref="Inspect"/>) stays local — it needs no network and yields the info hash before a
/// download row is created. Selected only when <c>TorrentEngineUrl</c> is configured.
/// </summary>
public sealed class RemoteTorrentEngine : ITorrentEngine, IHostedService, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Short timeout for control calls. The shared HttpClient has no timeout (the SSE stream is
    // long-lived), so each non-streaming request gets its own deadline to avoid hanging the
    // coordinator/pipeline if the engine becomes unresponsive.
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly MediaServerSettings _settings;
    private readonly ILogger<RemoteTorrentEngine> _logger;
    private readonly TorrentRoster _roster = new();
    private readonly EngineEventStream _events;

    // Latest VPN tunnel status: seeded from GET /vpn on connect, kept live by the `vpn` SSE event.
    private volatile VpnStatus? _vpn;

    // Latest DHT health, seeded and kept live the same way from /dht and the `dht` event. Stays null
    // against a torrent-engine older than 0.7.0, which has neither — the UI then hides the indicator.
    private volatile DhtStatus? _dht;

    public RemoteTorrentEngine(HttpClient http, MediaServerSettings settings, ILogger<RemoteTorrentEngine> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
        _events = new EngineEventStream(http, logger, OnConnectedAsync, HandleEventAsync);
    }

    public event EventHandler<string>? MetadataReceived;
    public event EventHandler<string>? DownloadCompleted;
    public event EventHandler<string>? DownloadErrored;
    public event EventHandler<VpnStatus>? VpnStatusChanged;
    public event EventHandler<DhtStatus>? DhtStatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await RefreshDownloadsAsync(recover: false, cancellationToken);
        await SeedVpnAsync(cancellationToken);
        await SeedDhtAsync(cancellationToken);
        _events.Start();
        _logger.LogInformation("Remote torrent engine bound to {Url}.", _settings.TorrentEngineUrl);
    }

    public Task StopAsync(CancellationToken cancellationToken) => _events.StopAsync(cancellationToken);

    private async Task OnConnectedAsync(CancellationToken ct)
    {
        await RefreshDownloadsAsync(recover: true, ct);
        await SeedVpnAsync(ct);
        await SeedDhtAsync(ct);
    }

    private async Task RefreshDownloadsAsync(bool recover, CancellationToken ct)
    {
        try
        {
            var revision = _roster.Revision;
            using var timeout = ControlCts(ct);
            var snapshots = await _http.GetFromJsonAsync<List<TorrentSnapshot>>("/downloads", Json, timeout.Token)
                ?? throw new InvalidDataException("Empty download list response.");
            var completed = _roster.Reconcile(snapshots, revision);
            if (recover)
                foreach (var entry in completed) await CompleteAsync(entry, timeout.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not refresh torrent state from {Url}.", _settings.TorrentEngineUrl);
        }
    }

    public TorrentDescriptor Inspect(TorrentSource source) => LocalTorrentInspector.Inspect(source);

    public async Task<TorrentDescriptor> AddAsync(
        TorrentSource source, string saveDirectory, bool autoStart, CancellationToken cancellationToken)
    {
        var (mountLabel, savePath) = ToMountRelative(saveDirectory, _settings.CatalogMountRoots);
        // No per-download rate limits: the engine owns throttling and applies its own global
        // TORRENT_MAX_DOWNLOAD_SPEED / TORRENT_MAX_UPLOAD_SPEED when the request omits them.
        var request = new AddDownloadRequest(
            (source as TorrentSource.Magnet)?.Uri,
            source is TorrentSource.File file ? Convert.ToBase64String(file.Content) : null,
            mountLabel,
            savePath,
            autoStart);

        using var cts = ControlCts(cancellationToken);
        var revision = _roster.Revision;
        using var response = await _http.PostAsJsonAsync("/downloads", request, Json, cts.Token);

        // Surface the engine's own error (e.g. an unknown mountLabel — a downloads mount whose host path /
        // label the operator hasn't bound to match this catalog root) instead of a bare status code, so the
        // operator gets an actionable message rather than a silent off-mount download.
        if (!response.IsSuccessStatusCode)
        {
            var error = await ReadErrorBodyAsync(response, cts.Token);
            // Legacy engines use the same 409 for a duplicate and for a full roster. Even an
            // explicit duplicate can be an in-flight add that never finishes registering.
            if (response.StatusCode == HttpStatusCode.Conflict && error?.Code is null or "duplicate")
            {
                var existing = LocalTorrentInspector.Inspect(source);
                using var check = await _http.GetAsync($"/downloads/{existing.InfoHash}", cts.Token);
                if (check.IsSuccessStatusCode &&
                    await check.Content.ReadFromJsonAsync<TorrentSnapshot>(Json, cts.Token) is { } registered &&
                    string.Equals(registered.InfoHash, existing.InfoHash, StringComparison.OrdinalIgnoreCase))
                {
                    await RefreshRegisteredFilesAsync(registered, revision, cts.Token);
                    return existing;
                }
            }
            var detail = error?.Error;
            throw new InvalidOperationException(detail is null
                ? $"torrent-engine rejected the download ({(int)response.StatusCode})."
                : $"torrent-engine rejected the download: {detail}");
        }

        var descriptor = await response.Content.ReadFromJsonAsync<TorrentDescriptor>(Json, cts.Token)
            ?? throw new InvalidOperationException("torrent-engine returned an empty descriptor.");
        var initial = new TorrentSnapshot(descriptor.InfoHash, descriptor.Name, "Downloading",
            Complete: false, 0, 0, 0, 0, 0, descriptor.TotalSize ?? 0);
        await RefreshRegisteredFilesAsync(initial, revision, cts.Token);
        return descriptor;
    }

    // Best-effort read of the engine's `{ "error": "..." }` body on a non-success response.
    private static async Task<string?> ReadEngineErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        (await ReadErrorBodyAsync(response, cancellationToken))?.Error;

    private static async Task<EngineError?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<EngineError>(Json, cancellationToken);
            return body is not null && string.IsNullOrWhiteSpace(body.Error) ? body with { Error = null } : body;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public Task PauseAsync(string infoHash, CancellationToken cancellationToken) => PostAsync($"/downloads/{infoHash}/pause", cancellationToken);

    public Task ResumeAsync(string infoHash, CancellationToken cancellationToken) => PostAsync($"/downloads/{infoHash}/resume", cancellationToken);

    public Task StopAsync(string infoHash, CancellationToken cancellationToken) => PostAsync($"/downloads/{infoHash}/stop", cancellationToken);

    public async Task RemoveAsync(string infoHash, bool deleteFiles, CancellationToken cancellationToken)
    {
        using var cts = ControlCts(cancellationToken);
        using var response = await _http.DeleteAsync($"/downloads/{infoHash}?deleteFiles={deleteFiles.ToString().ToLowerInvariant()}", cts.Token);
        if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
        _roster.Remove(infoHash);
    }

    public TorrentSnapshot? GetSnapshot(string infoHash) => _roster.Get(infoHash);

    public IReadOnlyList<TorrentSnapshot> GetAllSnapshots() => _roster.All();

    public IReadOnlyList<TorrentFileInfo> GetFiles(string infoHash) => _roster.Files(infoHash);

    public VpnStatus? GetVpnStatus() => _vpn;

    public DhtStatus? GetDhtStatus() => _dht;

    public async Task<VpnProfiles?> GetVpnProfilesAsync(CancellationToken cancellationToken)
    {
        using var cts = ControlCts(cancellationToken);
        using var response = await _http.GetAsync("/vpn/profiles", cts.Token);
        // An engine older than 0.8.0 has no such route: that is "nothing to pick from", not a failure.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var detail = await ReadEngineErrorAsync(response, cts.Token);
            throw new EngineRequestException(response.StatusCode,
                detail ?? $"torrent-engine could not list VPN profiles ({(int)response.StatusCode}).");
        }

        return await response.Content.ReadFromJsonAsync<VpnProfiles>(Json, cts.Token);
    }

    public async Task<VpnStatus> SelectVpnProfileAsync(string id, CancellationToken cancellationToken)
    {
        using var cts = ControlCts(cancellationToken);
        using var response = await _http.PutAsJsonAsync("/vpn/profile", new SelectVpnProfileRequest(id), Json, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            // The engine's 400/404 carry its own operator-facing message (an unknown id lists the known ones).
            // A bare 404 with no such body is the route missing altogether: an engine older than 0.8.0.
            var detail = await ReadEngineErrorAsync(response, cts.Token);
            if (detail is null && response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new EngineRequestException(HttpStatusCode.NotFound,
                    "torrent-engine has no VPN profile switching (0.8.0 or newer is required).");
            }

            throw new EngineRequestException(response.StatusCode,
                detail ?? $"torrent-engine refused the VPN profile switch ({(int)response.StatusCode}).");
        }

        // 202 with the status the engine runs *now*, i.e. from before the switch it has just accepted. It is
        // returned to the caller as an acknowledgement only — never applied to the cache: the `vpn` event
        // carrying the pending or even completed switch can arrive before this response is processed, and
        // applying the snapshot would then roll the cache (and the UI) back to the old profile.
        return await response.Content.ReadFromJsonAsync<VpnStatus>(Json, cts.Token)
            ?? throw new InvalidOperationException("torrent-engine returned an empty VPN status.");
    }

    private async Task PostAsync(string path, CancellationToken cancellationToken)
    {
        using var cts = ControlCts(cancellationToken);
        using var response = await _http.PostAsync(path, content: null, cts.Token);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    private async Task RefreshRegisteredFilesAsync(TorrentSnapshot initial, long revision, CancellationToken ct)
    {
        // Only /files describes the manager's physical layout. Refresh and re-notify even
        // after a confirmed duplicate, without overwriting a newer event with the descriptor.
        if (_roster.Register(initial, revision) is not { } entry) return;
        await CacheFilesAsync(entry, ct);
        if (_roster.HasFiles(entry)) MetadataReceived?.Invoke(this, entry.Hash);
    }

    /// <summary>Translates the absolute local save directory (<c>{catalogRoot}/.incoming/{id}</c>) into the
    /// matching catalog mount's <c>Label</c> plus a path relative to that mount root. The engine resolves the
    /// relative path against its own downloads root with the same label (the same host path), so the
    /// post-download move stays on one filesystem. When no mount matches (standalone runs with no injected
    /// mounts) the label is <c>null</c> and the relative path falls back to the trailing
    /// <c>.incoming/{id}</c> segments — the engine then uses its single/default root.</summary>
    internal static (string? Label, string Relative) ToMountRelative(string saveDirectory, IReadOnlyList<CatalogMount> mounts)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.GetFullPath(saveDirectory);
        foreach (var mount in mounts)
        {
            var rootFull = Path.GetFullPath(mount.Path);
            if (string.Equals(full, rootFull, comparison) ||
                full.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison))
            {
                // Normalize a blank label to null (the "no label / single root" case) so a malformed mount
                // entry never sends the engine an empty mountLabel, which is neither valid nor "no label".
                var label = string.IsNullOrEmpty(mount.Label) ? null : mount.Label;
                return (label, Path.GetRelativePath(rootFull, full).Replace('\\', '/'));
            }
        }

        var parent = Path.GetFileName(Path.GetDirectoryName(full)) ?? string.Empty;
        return (null, $"{parent}/{Path.GetFileName(full)}".TrimStart('/'));
    }

    // Links the caller's token with a per-request deadline for control (non-streaming) calls.
    private static CancellationTokenSource ControlCts(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ControlTimeout);
        return cts;
    }

    private async Task HandleEventAsync(string data, CancellationToken cancellationToken)
    {
        RemoteEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<RemoteEvent>(data, Json);
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Could not parse a torrent event: {Data}", data);
            return;
        }

        if (evt is null)
        {
            return;
        }

        // Engine-wide event with no info hash — handle before the per-torrent guard below.
        if (evt.Type == "vpn")
        {
            if (evt.Vpn is not null)
            {
                ApplyVpn(evt.Vpn);
            }

            return;
        }

        if (evt.Type == "dht")
        {
            if (evt.Dht is not null)
            {
                ApplyDht(evt.Dht);
            }

            return;
        }

        if (string.IsNullOrEmpty(evt.InfoHash))
        {
            return;
        }

        var entry = _roster.Observe(evt.InfoHash, evt.Snapshot);
        if (entry is null)
        {
            // Some engines report errors without a snapshot.
            if (evt.Type == "errored" && evt.Snapshot is null && !_roster.WasRemoved(evt.InfoHash))
                DownloadErrored?.Invoke(this, evt.InfoHash);
            return;
        }

        switch (evt.Type)
        {
            case "metadata-received":
                if (await CacheFilesAsync(entry, cancellationToken)) MetadataReceived?.Invoke(this, evt.InfoHash);
                break;
            case "completed":
                await CompleteAsync(entry, cancellationToken);
                break;
            case "errored":
                DownloadErrored?.Invoke(this, evt.InfoHash);
                break;
            case "progress" when entry.Snapshot.Complete:
                await CompleteAsync(entry, cancellationToken);
                break;
        }
    }

    private async Task CompleteAsync(TorrentRoster.Registration entry, CancellationToken ct)
    {
        // The coordinator reads files synchronously. A failed lookup can retry on the next
        // complete progress frame, without sending duplicate completion notifications.
        if (entry.CompletionSent) return;
        if (!_roster.HasFiles(entry) && !await CacheFilesAsync(entry, ct)) return;
        if (_roster.TryComplete(entry)) DownloadCompleted?.Invoke(this, entry.Hash);
    }

    private async Task<bool> CacheFilesAsync(TorrentRoster.Registration entry, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = ControlCts(cancellationToken);
            var files = await _http.GetFromJsonAsync<List<TorrentFileInfo>>($"/downloads/{entry.Hash}/files", Json, cts.Token);
            return files is { Count: > 0 } && _roster.StoreFiles(entry, files);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not fetch files for {InfoHash}.", entry.Hash);
            return false;
        }
    }

    private async Task SeedVpnAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = ControlCts(cancellationToken);
            // Body is `null` when the engine reports no VPN — leave the cache untouched in that case.
            var status = await _http.GetFromJsonAsync<VpnStatus>("/vpn", Json, cts.Token);
            if (status is not null)
            {
                ApplyVpn(status);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(exception, "Could not read VPN status from {Url}.", _settings.TorrentEngineUrl);
        }
    }

    private async Task SeedDhtAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = ControlCts(cancellationToken);
            var status = await _http.GetFromJsonAsync<DhtStatus>("/dht", Json, cts.Token);
            if (status is not null)
            {
                ApplyDht(status);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Expected against an engine older than 0.7.0: no /dht route, so the status stays null and the
            // UI hides the indicator rather than reporting a DHT problem that is really a version gap.
            _logger.LogDebug(exception, "Could not read DHT status from {Url}.", _settings.TorrentEngineUrl);
        }
    }

    private void ApplyDht(DhtStatus status)
    {
        var previous = _dht;
        _dht = status;
        if (IsReportableDhtChange(previous, status))
        {
            DhtStatusChanged?.Invoke(this, status);
        }
    }

    /// <summary>Whether a DHT status differs from the previous one in a way worth pushing to the UI.
    /// <c>NodeCount</c> churns as the routing table grows, so it counts only when it crosses into or out of
    /// empty — an empty table while running is exactly what "enabled but not working" looks like.</summary>
    internal static bool IsReportableDhtChange(DhtStatus? previous, DhtStatus current) =>
        previous is null
        || previous.Enabled != current.Enabled
        || previous.Running != current.Running
        || previous.State != current.State
        || (previous.NodeCount == 0) != (current.NodeCount == 0);

    private void ApplyVpn(VpnStatus status)
    {
        var previous = _vpn;
        _vpn = status;
        if (IsReportableVpnChange(previous, status))
        {
            VpnStatusChanged?.Invoke(this, status);
        }
    }

    /// <summary>Whether a VPN status differs from the previous one in a way worth pushing to the UI: connectivity,
    /// the tunnel identity, the exit IP/country, or the profile trio — a switch starting (<c>PendingProfile</c>),
    /// landing (<c>Profile</c>), or failing (<c>LastError</c>). Never <c>CheckedAt</c> alone, which ticks on every
    /// engine poll.</summary>
    internal static bool IsReportableVpnChange(VpnStatus? previous, VpnStatus current) =>
        previous is null
        || previous.Connected != current.Connected
        || previous.TunnelInterface != current.TunnelInterface
        || previous.TunnelAddress != current.TunnelAddress
        || previous.ExitIp != current.ExitIp
        || previous.ExitCountry != current.ExitCountry
        || previous.Profile != current.Profile
        || previous.PendingProfile != current.PendingProfile
        || previous.LastError != current.LastError;

    public void Dispose()
    {
        _events.Dispose();
        _http.Dispose(); // Owned: created per-instance in Program.cs.
    }

    private sealed record AddDownloadRequest(
        string? Magnet, string? TorrentBase64, string? MountLabel, string? SavePath, bool AutoStart);

    private sealed record EngineError(string? Error, string? Code = null);

    private sealed record RemoteEvent(
        string Type, string InfoHash, TorrentSnapshot? Snapshot, VpnStatus? Vpn, DhtStatus? Dht);
}
