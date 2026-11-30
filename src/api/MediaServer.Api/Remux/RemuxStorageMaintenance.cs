using System.Security.Cryptography;
using System.Text.Json;
using MediaServer.Api.Hosty;
using MediaServer.Api.Jellyfin;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MediaServer.Api.Remux;

internal sealed record RemuxStorageInput(string GroupId, string InstallationId, string Mode, string? PlanDigest, Guid RequestId);
internal sealed record RemuxStorageActor(string UserId, string PrincipalId);
internal sealed record RemuxStoragePreview(string GroupId, string PlanDigest, long EligibleBytes, int EligibleFiles);
internal sealed record RemuxStorageOutcome(string GroupId, Guid RequestId, long RemovedBytes, int RemovedFiles, int SkippedFiles);
internal sealed class RemuxStorageException(string code, string message, int status) : Exception(message)
{
    internal string Code => code;
    internal int Status => status;
}

internal sealed class RemuxStorageMaintenance(
    HostyOptions hosty, RemuxIndexStore store, RemuxIndexService indexes, IndexingProgress progress, TimeProvider clock, ArtworkStorageInventory? artwork = null)
{
    internal const string Artwork = "artwork";
    internal const string Referenced = "playback-indexes";
    internal const string Orphans = "orphan-playback-indexes";
    private const int MaximumDirectoryEntries = 32768;
    private const int MaximumTargets = 128;
    private const int MaximumJournalRows = 512;
    private const int MaximumReceiptBytes = 512 * 1024;
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ReviewBucket = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReceiptLifetime = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Binding(string GroupId, string InstallationId, string Mode, RemuxStorageActor Actor);
    private sealed record Target(Guid Key, RemuxIndexIdentity File, string State = "pending", RemuxIndexIdentity? Staged = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null);
    private sealed record Plan(Binding Binding, RemuxIndexIdentity Directory, Target[] Targets, long Bucket);
    private sealed record Receipt(string Digest, Plan Plan, RemuxStorageOutcome? Outcome = null);

    internal static bool IsGroupMode(string? group, string? mode) =>
        group == Referenced && mode == "recoverable" || (group is Orphans or Artwork) && mode is "cache" or "recoverable";

    internal async Task<RemuxStoragePreview> PreviewAsync(RemuxStorageInput input, RemuxStorageActor actor, CancellationToken ct)
    {
        using var artworkClaim = input.GroupId == Artwork ? hosty.ArtworkCache.TryMaintain() ?? throw BusyArtwork() : null;
        await EnterMaintenanceAsync(ct);
        try
        {
            var directory = Scope(input.GroupId);
            var targets = directory is { } scope ? await TargetsAsync(input.GroupId, scope, ct) : [];
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var plan = new Plan(Bind(input, actor), directory.GetValueOrDefault(), targets, now / (long)ReviewBucket.TotalMilliseconds);
            var digest = PlanDigest(plan);
            if (plan.Targets.Length != 0)
            {
                using var journal = OpenJournal();
                Collect(journal);
                if (Read<Plan>(journal, "SELECT body FROM plans WHERE id=$id", digest) is null)
                {
                    if (Count(journal, "plans") >= MaximumJournalRows) throw Budget();
                    Write(journal, "INSERT INTO plans VALUES($id,$at,$body)", digest, now, plan);
                }
            }
            return new(input.GroupId, digest, plan.Targets.Sum(target => target.File.Length), plan.Targets.Length);
        }
        finally { store.MaintenanceLock.Release(); }
    }

    internal async Task<RemuxStorageOutcome> ApplyAsync(RemuxStorageInput input, RemuxStorageActor actor,
        Func<CancellationToken, Task> requireCurrentGrant, CancellationToken ct)
    {
        if (input.RequestId == Guid.Empty || input.PlanDigest is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit))
            throw new RemuxStorageException("storage_request_invalid", "Use the reviewed digest and a non-empty request UUID.", 400);
        using var artworkClaim = input.GroupId == Artwork ? hosty.ArtworkCache.TryMaintain() ?? throw BusyArtwork() : null;
        await EnterMaintenanceAsync(ct);
        try
        {
            await requireCurrentGrant(ct);
            using var journal = OpenJournal();
            Collect(journal);
            var id = input.RequestId.ToString("D");
            var binding = Bind(input, actor);
            var receipt = Read<Receipt>(journal, "SELECT body FROM receipts WHERE id=$id", id);
            if (receipt is null)
            {
                var plan = Read<Plan>(journal, "SELECT body FROM plans WHERE id=$id", digest);
                if (plan is null || plan.Binding != binding || PlanDigest(plan) != digest) throw Stale();
                if (Count(journal, "receipts") >= MaximumJournalRows) throw Budget();
                receipt = new(digest, plan);
                using var tx = journal.BeginTransaction();
                Write(journal, "INSERT INTO receipts VALUES($id,$at,$body)", id, null, receipt, tx);
                using var consume = journal.CreateCommand();
                consume.Transaction = tx;
                consume.CommandText = "DELETE FROM plans WHERE id=$id";
                consume.Parameters.AddWithValue("$id", digest);
                consume.ExecuteNonQuery();
                tx.Commit();
            }
            if (receipt.Digest != digest || receipt.Plan.Binding != binding) throw Stale();
            ValidateTargets(receipt.Plan.Targets, input.GroupId);
            var original = receipt.Plan with
            {
                Targets = receipt.Plan.Targets.Select(target => new Target(target.Key, target.File, Name: target.Name)).ToArray(),
            };
            if (PlanDigest(original) != digest) throw Stale();
            if (receipt.Outcome is { } completed) return completed;

            if (Scope(input.GroupId) is not { } directory || !receipt.Plan.Directory.SameObject(directory))
                throw Unavailable();
            int index = 0;
            foreach (var target in receipt.Plan.Targets)
            {
                ct.ThrowIfCancellationRequested();
                if (target.State is "removed" or "skipped") { index++; continue; }

                var path = target.Name is not null ? Path.Combine(GroupDirectory(input.GroupId), target.Name) : store.PathFor(target.Key);
                var staged = Path.Combine(GroupDirectory(input.GroupId), $".storage-cleanup-{input.RequestId:N}-{target.Key:N}");
                if (Scope(input.GroupId) is not { } current || !directory.SameObject(current)) throw Unavailable();
                if (target.State == "pending")
                {
                    using var writer = input.GroupId == Artwork ? null : store.TryWrite(target.Key);
                    if (writer is null && input.GroupId != Artwork)
                    {
                        if (RemuxIndexIdentity.Read(staged) is not null) throw Unavailable();
                        Set(target with { State = "skipped" });
                        index++;
                        continue;
                    }
                    var moved = RemuxIndexIdentity.Read(staged);
                    if (moved is null && !FileNotPresent(staged)) throw Unavailable();
                    if (moved is null)
                    {
                        if (RemuxIndexIdentity.Read(path) != target.File)
                        {
                            Set(target with { State = "skipped" });
                            index++;
                            continue;
                        }
                        await requireCurrentGrant(ct);
                        var stillEligible = target.Name is { } name ? (await artwork!.DownloadableAsync([name], ct)).Contains(name) : input.GroupId == Orphans
                            ? !await indexes.HasIndexOwnerAsync(target.Key, ct)
                            : (await indexes.IndexableAsync(ct, target.Key)).Count == 1;
                        if (!stillEligible || RemuxIndexIdentity.Read(path) != target.File
                            || Scope(input.GroupId) is not { } sourceDirectory || !directory.SameObject(sourceDirectory))
                        {
                            Set(target with { State = "skipped" });
                            index++;
                            continue;
                        }
                        File.Move(path, staged);
                        moved = RemuxIndexIdentity.Read(staged);
                    }
                    if (moved is not { } verified || !target.File.MatchesRename(verified))
                        throw Unavailable();
                    if (input.GroupId != Artwork)
                    {
                        store.Forget(target.Key);
                        progress.Observe(target.Key, "waiting");
                    }
                    Set(target with { State = "detached", Staged = verified });
                }

                var detached = receipt.Plan.Targets[index];
                if (RemuxIndexIdentity.Read(staged) is { } stillThere)
                {
                    if (stillThere != detached.Staged) throw Unavailable();
                    await requireCurrentGrant(ct);
                    if (RemuxIndexIdentity.Read(staged) != detached.Staged
                        || Scope(input.GroupId) is not { } stageDirectory || !directory.SameObject(stageDirectory))
                        throw Unavailable();
                    File.Delete(staged);
                }
                else if (!FileNotPresent(staged)) throw Unavailable();
                Set(detached with { State = "removed" });
                index++;
            }

            var removed = receipt.Plan.Targets.Where(target => target.State == "removed").ToArray();
            var outcome = new RemuxStorageOutcome(input.GroupId, input.RequestId, removed.Sum(target => target.File.Length),
                removed.Length, receipt.Plan.Targets.Length - removed.Length);
            Save(journal, id, clock.GetUtcNow().ToUnixTimeMilliseconds(), receipt with { Outcome = outcome });
            return outcome;

            void Set(Target next)
            {
                receipt.Plan.Targets[index] = next;
                Save(journal, id, null, receipt);
            }
        }
        finally { store.MaintenanceLock.Release(); }
    }

    private async Task<Target[]> TargetsAsync(string group, RemuxIndexIdentity directory, CancellationToken ct)
    {
        if (group == Artwork)
        {
            if (artwork is null) throw Unavailable();
            var artTargets = new List<Target>();
            var examined = 0;
            foreach (var batch in Directory.EnumerateFiles(GroupDirectory(group)).Chunk(128))
            {
                ct.ThrowIfCancellationRequested();
                examined += batch.Length;
                if (examined > MaximumDirectoryEntries)
                {
                    if (artTargets.Count == 0) throw Budget();
                    break;
                }
                var downloadable = await artwork.DownloadableAsync(batch.Select(Path.GetFileName).OfType<string>().ToArray(), ct);
                foreach (var name in downloadable.Order(StringComparer.Ordinal))
                {
                    var version = RemuxIndexIdentity.Read(Path.Combine(GroupDirectory(group), name));
                    if (version is { OwnedFile: true } file && directory.SameFileSystem(file))
                        artTargets.Add(new(ArtworkStorageInventory.Key(name), file, Name: name));
                    if (artTargets.Count == MaximumTargets) break;
                }
                if (artTargets.Count == MaximumTargets) break;
            }
            if (Scope(group) is not { } checkedScope || !directory.SameObject(checkedScope)) throw Unavailable();
            return artTargets.OrderBy(target => target.Name, StringComparer.Ordinal).ToArray();
        }
        var eligible = await EligibleKeysAsync(group, ct);
        var names = Directory.EnumerateFiles(store.DirectoryPath, "*.idx").Take(MaximumDirectoryEntries + 1).ToArray();
        if (names.Length > MaximumDirectoryEntries) throw Budget();
        var targets = new List<Target>();
        foreach (var file in names.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var key) || key == Guid.Empty
                || file != store.PathFor(key)
                || !Eligible(key, group, eligible)) continue;
            using var writer = store.TryWrite(key);
            if (writer is null || RemuxIndexIdentity.Read(file) is not { OwnedFile: true } version
                || !directory.SameFileSystem(version) || !RemuxIndexIdentity.HasIndexHeader(file, version)) continue;
            targets.Add(new(key, version));
            if (targets.Count == MaximumTargets) break;
        }
        if (Scope(group) is not { } current || !directory.SameObject(current)) throw Unavailable();
        return targets.ToArray();
    }

    private sealed record EligibleIndexes(HashSet<Guid>? Owners, Dictionary<Guid, string>? Rebuildable);
    private async Task<EligibleIndexes> EligibleKeysAsync(string group, CancellationToken ct) => group == Orphans
        ? new(await indexes.OwnedIndexKeysAsync(ct), null)
        : new(null, (await indexes.IndexableAsync(ct)).GroupBy(candidate => candidate.Key)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().AbsolutePath));

    private static bool Eligible(Guid key, string group, EligibleIndexes eligible) => group == Orphans
        ? !eligible.Owners!.Contains(key)
        : eligible.Rebuildable!.TryGetValue(key, out var source) && File.Exists(source);

    private string GroupDirectory(string group) => group == Artwork ? JellyfinImageService.CacheDirectory(hosty) : store.DirectoryPath;
    private static RemuxStorageException BusyArtwork() => new("storage_owner_busy", "Artwork is in use by a request, download or sweep.", 409);
    private RemuxIndexIdentity? Scope(string group)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!RemuxIndexIdentity.IsSupported || string.IsNullOrWhiteSpace(hosty.AppCacheDirOverride)
            || string.Equals(Path.GetFullPath(hosty.AppCacheDir), Path.GetFullPath(hosty.AppDataDir), comparison)
            || RemuxIndexIdentity.Read(hosty.AppCacheDir) is not { Directory: true } parent)
            throw Unavailable();
        var current = RemuxIndexIdentity.Read(GroupDirectory(group));
        if (current is null && FileNotPresent(GroupDirectory(group))) return null;
        if (current is not { Directory: true } directory || !parent.SameFileSystem(directory)) throw Unavailable();
        return directory;
    }

    private async Task EnterMaintenanceAsync(CancellationToken ct)
    {
        if (!await store.MaintenanceLock.WaitAsync(0, ct))
            throw new RemuxStorageException("storage_owner_busy", "Another playback-index review or cleanup is in progress.", 429);
    }

    private SqliteConnection OpenJournal()
    {
        // Receipts are scoped to derived files. They live beside the index directory in
        // cache, outside both the scoped group and the catalog's backup boundary.
        if (RemuxIndexIdentity.Read(hosty.AppCacheDir) is not { Directory: true } root) throw Unavailable();
        var path = Path.Combine(hosty.AppCacheDir, "remux-storage-cleanup.sqlite");
        foreach (var member in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
        {
            if (!FileNotPresent(member) && (RemuxIndexIdentity.Read(member) is not { SingleFile: true } file || !root.SameFileSystem(file)))
                throw Unavailable();
        }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=DELETE;
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS plans(id TEXT PRIMARY KEY, at INTEGER NOT NULL, body TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS receipts(id TEXT PRIMARY KEY, at INTEGER, body TEXT NOT NULL);
                """;
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private void Collect(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM plans WHERE at < $plan; DELETE FROM receipts WHERE at < $receipt;";
        command.Parameters.AddWithValue("$plan", (clock.GetUtcNow() - ReviewLifetime).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$receipt", (clock.GetUtcNow() - ReceiptLifetime).ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    private static int Count(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = table == "plans" ? "SELECT count(*) FROM plans" : "SELECT count(*) FROM receipts";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static T? Read<T>(SqliteConnection connection, string sql, string id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteScalar() is not string body) return default;
        if (body.Length > MaximumReceiptBytes) throw Unavailable();
        return JsonSerializer.Deserialize<T>(body, Json);
    }

    private static void Write<T>(SqliteConnection connection, string sql, string id, long? at, T record, SqliteTransaction? tx = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$at", (object?)at ?? DBNull.Value);
        command.Parameters.AddWithValue("$body", JsonSerializer.Serialize(record, Json));
        command.ExecuteNonQuery();
    }

    private static void Save(SqliteConnection journal, string id, long? at, Receipt receipt)
        => Write(journal, "UPDATE receipts SET at=$at, body=$body WHERE id=$id", id, at, receipt);

    private static string PlanDigest(Plan plan) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan, Json)));

    private static void ValidateTargets(Target[] targets, string group)
    {
        if (targets is not { Length: > 0 and <= MaximumTargets } ||
            targets.Any(target => target is null || target.Key == Guid.Empty || !target.File.OwnedFile
                || (group == Artwork ? !ArtworkStorageInventory.SafeName(target.Name) || ArtworkStorageInventory.Key(target.Name!) != target.Key : target.Name is not null)
                || target.State is not ("pending" or "detached" or "removed" or "skipped")
                || target.State is ("detached" or "removed") && (target.Staged is not { } staged || !target.File.MatchesRename(staged))))
            throw Unavailable();
    }

    private static Binding Bind(RemuxStorageInput input, RemuxStorageActor actor)
    {
        if (!IsGroupMode(input.GroupId, input.Mode))
            throw new RemuxStorageException("storage_group_protected", "Choose an available media cache cleanup mode.", 409);
        return new(input.GroupId, input.InstallationId, input.Mode, actor);
    }

    private static bool FileNotPresent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    private static RemuxStorageException Stale()
        => new("storage_preview_changed", "The media cache review expired or changed. Preview again.", 409);
    private static RemuxStorageException Unavailable()
        => new("storage_owner_unavailable", "The managed media cache or cleanup receipt cannot be verified.", 503);
    private static RemuxStorageException Budget()
        => new("storage_budget_exceeded", "The media cache review limit was reached. Retry later.", 429);
}
