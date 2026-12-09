using System.Collections.Concurrent;
using MediaServer.Api.Data;
using MediaServer.Api.Discovery;
using MediaServer.Api.Hosty;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Configuration;

public sealed record JackettSettingsResponse(string? BaseUrl, bool HasApiKey, bool All,
    IReadOnlyList<string> SelectedIds, bool LegacyConfigured);
public sealed record DiscoverJackettRequest(string? BaseUrl, string? ApiKey);
public sealed record SaveJackettRequest(string? BaseUrl, string? ApiKey, bool All, IReadOnlyList<string>? SelectedIds);
public sealed record DiscoveredTrackers(IReadOnlyList<JackettTracker> Indexers);

internal sealed record JackettConnection(Uri BaseUrl, string ApiKey, bool All, IReadOnlyList<string> SelectedIds, string Revision);
internal sealed class InvalidJackettSettingsException(string message) : Exception(message);

public sealed class JackettSettingsService(MediaServerDbContext database, IHostyCoreSecrets secrets, JackettClient jackett,
    IConfiguration configuration, ILogger<JackettSettingsService> logger)
{
    private const string SecretPrefix = "jackett.connection.";
    // One API process owns this app's data. Revisions are unique and never reused.
    // All scoped settings services and the cleanup worker must see the same staging set.
    private static readonly ConcurrentDictionary<string, byte> Staging = new(StringComparer.Ordinal);

    private IQueryable<JackettSettings> Current => database.JackettSettings.AsNoTracking()
        .Where(settings => settings.Id == JackettSettings.SingletonId);

    internal async Task<JackettSettingsResponse> ReadAsync(CancellationToken ct)
    {
        var saved = await Current.SingleOrDefaultAsync(ct);
        var hasKey = saved is not null && await secrets.GetSecretAsync(SecretName(saved.CredentialRevision), ct) is not null;
        return Response(saved, hasKey);
    }

    internal async Task<JackettConnection?> GetConnectionAsync(CancellationToken ct)
    {
        var saved = await Current.SingleOrDefaultAsync(ct);
        if (saved is null) return null;
        // A disabled selection neither contacts Jackett nor resolves an old release.
        var key = !saved.All && saved.SelectedIds.Count == 0 ? string.Empty : await ReadKeyAsync(saved, ct);
        return new JackettConnection(new Uri(saved.BaseUrl), key, saved.All, saved.SelectedIds, saved.CredentialRevision);
    }

    internal async Task<DiscoveredTrackers> DiscoverAsync(DiscoverJackettRequest request, CancellationToken ct)
    {
        var address = Address(request.BaseUrl);
        var key = NewKey(request.ApiKey);
        if (key is null)
            key = await ReadKeyAsync(RequireSameServer(await Current.SingleOrDefaultAsync(ct), address), ct);
        return new(await jackett.ListTrackersAsync(address, key, ct));
    }

    internal async Task<JackettSettingsResponse> SaveAsync(SaveJackettRequest request, CancellationToken ct)
    {
        var address = Address(request.BaseUrl);
        var key = NewKey(request.ApiKey);
        var ids = request.SelectedIds ?? [];
        if (ids.Count > 1024 || ids.Any(id => !JackettClient.IsTrackerId(id)))
            throw new InvalidJackettSettingsException("Supply valid Jackett tracker IDs.");
        var selection = request.All ? [] : ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Never hold SQLite's database-wide write lock across a request to Jackett or Hosty.
        string? retainedRevision = null;
        string? newRevision = null;
        if (key is not null)
        {
            await jackett.ListTrackersAsync(address, key, ct);
            newRevision = Guid.NewGuid().ToString("N");
        }
        else
        {
            var current = RequireSameServer(await Current.SingleOrDefaultAsync(ct), address);
            await ReadKeyAsync(current, ct);
            retainedRevision = current.CredentialRevision;
        }

        JackettSettings saved;
        string? oldRevision;
        bool committing = false;
        if (newRevision is not null) Staging.TryAdd(SecretName(newRevision), 0);
        try
        {
            // Staging a new secret under a fresh name preserves the old connection on failure.
            if (newRevision is not null) await secrets.SetSecretAsync(SecretName(newRevision), key!, ct);
            await using var tx = await database.Database.BeginTransactionAsync(ct);
            var current = await database.JackettSettings.SingleOrDefaultAsync(s => s.Id == JackettSettings.SingletonId, ct);
            oldRevision = current?.CredentialRevision;
            if (newRevision is null && oldRevision != retainedRevision)
                throw new InvalidJackettSettingsException("The saved Jackett connection changed. Reload the settings and try again.");
            saved = current ?? new JackettSettings { BaseUrl = address.AbsoluteUri, CredentialRevision = newRevision! };
            if (current is null) database.JackettSettings.Add(saved);
            if (newRevision is not null)
            {
                saved.BaseUrl = address.AbsoluteUri;
                saved.CredentialRevision = newRevision;
            }
            saved.All = request.All;
            saved.SelectedIds = selection;
            await database.SaveChangesAsync(ct);
            // A lost local commit acknowledgement must never delete a potentially active key.
            committing = true;
            await tx.CommitAsync(CancellationToken.None);
        }
        catch when (!committing && newRevision is not null)
        {
            await TryDeleteKeyAsync(newRevision);
            throw;
        }
        finally
        {
            if (newRevision is not null) Staging.TryRemove(SecretName(newRevision), out _);
        }
        if (newRevision is not null && oldRevision is not null) await TryDeleteKeyAsync(oldRevision);
        return Response(saved, hasKey: true);
    }

    private JackettSettingsResponse Response(JackettSettings? saved, bool hasKey) => new(
        saved?.BaseUrl, hasKey, saved?.All ?? true, saved?.SelectedIds ?? [],
        TorznabSource.ParseEndpoint(configuration["TORZNAB_URL"]) is not null);

    private static Uri Address(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 2048
            || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(address.Host) || address.UserInfo.Length != 0 || address.Fragment.Length != 0
            || address.Query.Length != 0 || input.Contains('\\') || input.Any(char.IsControl))
            throw new InvalidJackettSettingsException("Enter a Jackett HTTP or HTTPS base address without credentials, a query, or a fragment.");
        return new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri;
    }

    private static string? NewKey(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        if (input.Length > 512 || input.Any(char.IsControl))
            throw new InvalidJackettSettingsException("Enter a valid Jackett API key.");
        return input.Trim();
    }

    private static JackettSettings RequireSameServer(JackettSettings? saved, Uri address) =>
        saved is not null && string.Equals(saved.BaseUrl, address.AbsoluteUri, StringComparison.Ordinal)
            ? saved : throw new InvalidJackettSettingsException("Enter the API key for this Jackett server.");

    private static string SecretName(string revision) => SecretPrefix + revision;

    internal async Task ReconcileCredentialsAsync(CancellationToken ct)
    {
        // Order matters: once Core has listed a revision, it must already have been staged.
        // Exclude ongoing saves before reading SQLite. Every remaining candidate has either
        // failed, committed, or survived a previous process's exit.
        var names = await secrets.ListSecretKeysAsync(ct);
        var candidates = names.Where(name => name.Length == SecretPrefix.Length + 32
            && name.StartsWith(SecretPrefix, StringComparison.Ordinal)
            && name.AsSpan(SecretPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0
            && !Staging.ContainsKey(name)).ToArray();
        if (candidates.Length == 0) return;
        var activeRevision = await Current.Select(settings => settings.CredentialRevision).SingleOrDefaultAsync(ct);
        var activeKey = activeRevision is null ? null : SecretName(activeRevision);
        foreach (var name in candidates)
            if (name != activeKey) await secrets.DeleteSecretAsync(name, ct);
    }

    private async Task<string> ReadKeyAsync(JackettSettings saved, CancellationToken ct) =>
        await secrets.GetSecretAsync(SecretName(saved.CredentialRevision), ct)
            ?? throw new CoreSecretsUnavailableException("The saved Jackett API key is missing. Enter it again in Indexers settings.");

    private async Task TryDeleteKeyAsync(string revision)
    {
        try { await secrets.DeleteSecretAsync(SecretName(revision), CancellationToken.None); }
        catch (CoreSecretsUnavailableException)
        {
            logger.LogWarning("A superseded Jackett credential could not be removed from Hosty Core.");
        }
    }
}
