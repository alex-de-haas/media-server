using System.Security.Cryptography;
using System.Text;
using MediaServer.Api.Data;
using MediaServer.Api.Hosty;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Jellyfin;

internal sealed class ArtworkStorageInventory(MediaServerDbContext database, HostyOptions hosty)
{
    internal static Guid Key(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));
    internal static bool SafeName(string? name) => name is { Length: > 0 and <= 240 } && name.All(
        c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && !name.StartsWith('.') &&
        Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif";

    // Only the application can attribute a filename to a retained, downloadable source.
    // A local-only custom image or an unrelated file sharing the managed directory remains protected.
    internal async Task<HashSet<string>> DownloadableAsync(string[] names, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var root = JellyfinImageService.CacheDirectory(hosty);
        foreach (var batch in names.Where(SafeName).Chunk(128))
        {
            var wanted = batch.ToHashSet(StringComparer.Ordinal);
            var stems = batch.Select(Path.GetFileNameWithoutExtension).ToArray();
            var paths = batch.Select(name => Path.Combine(root, name)).ToArray();
            var protectedNames = new HashSet<string>(StringComparer.Ordinal);
            var items = await database.ImageAssets.AsNoTracking().Where(a => stems.Contains(a.Tag) || paths.Contains(a.LocalPath))
                .Select(a => new { a.Tag, a.RemotePath, a.LocalPath }).ToListAsync(ct);
            foreach (var item in items)
            {
                var name = item.Tag + JellyfinImageService.ExtensionFor(item.RemotePath);
                if (IsRemote(item.RemotePath) && wanted.Contains(name) && item.LocalPath == Path.Combine(root, name))
                    result.Add(name);
                else if (item.LocalPath is { } local && paths.Contains(local)) protectedNames.Add(Path.GetFileName(local));
            }
            var ids = batch.Select(name => name.Split('-')).Where(parts => parts.Length >= 3 && (parts[0] == "collection" || parts[0] == "person"))
                .Select(parts => Guid.TryParseExact(parts[1], "N", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
            if (ids.Length != 0)
            {
                foreach (var collection in await database.MovieCollections.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(ct))
                    foreach (var stem in JellyfinImageService.CollectionCacheNames(collection))
                    {
                        var remote = stem.Contains("-backdrop-", StringComparison.Ordinal) ? collection.BackdropUrl ?? collection.PosterUrl : collection.PosterUrl;
                        if (IsRemote(remote) && wanted.Contains(stem + JellyfinImageService.ExtensionFor(remote!)))
                            result.Add(stem + JellyfinImageService.ExtensionFor(remote!));
                    }
                foreach (var person in await database.Persons.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.ProfileUrl }).ToListAsync(ct))
                    if (IsRemote(person.ProfileUrl))
                        foreach (var stem in JellyfinImageService.PersonCacheNames(person.Id, person.ProfileUrl))
                        {
                            var name = stem + JellyfinImageService.ExtensionFor(person.ProfileUrl!);
                            if (wanted.Contains(name)) result.Add(name);
                        }
            }
            result.ExceptWith(protectedNames);
        }
        return result;
    }

    private static bool IsRemote(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
