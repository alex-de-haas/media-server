using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MediaServer.Api.Hosty;
using MediaServer.Api.Remux;
using Microsoft.Win32.SafeHandles;

namespace MediaServer.Api.Diagnostics;

/// <summary>Adopts only the two historical append-only writers before this generation starts serving.</summary>
internal static class LegacyDiagnosticLogs
{
    private sealed record Receipt(RemuxIndexIdentity Source, string Hash, Guid Transfer);
    private static readonly string[] Names = ["requests.log", "playback-diagnostics.log"];

    internal static void Adopt(HostyOptions hosty, ILogger logger, Action<string>? checkpoint = null)
    {
        if (hosty.AppCacheDirOverride is null || !RemuxIndexIdentity.IsSupported) return;
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hosty.AppDataDir));
        var cache = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hosty.AppCacheDir));
        if (data == cache) return;
        try { Directory.CreateDirectory(cache); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The diagnostic cache is unavailable. Historical logs are preserved.");
            return;
        }
        if (RemuxIndexIdentity.Read(data) is not { Directory: true } ||
            RemuxIndexIdentity.Read(cache) is not { Directory: true } cacheRoot) return;
        var parent = Path.GetDirectoryName(data);
        foreach (var (folder, label) in new[] { (data, "data"), (Path.Combine(parent ?? data, "logs"), "logs") })
        {
            if (label == "logs" && (Path.GetFileName(data) != "data" || Path.GetDirectoryName(cache) != parent || Path.GetFileName(cache) != "cache")) continue;
            if (RemuxIndexIdentity.Read(folder) is not { Directory: true } sourceDirectory) continue;
            foreach (var name in Names)
            {
                try
                {
                    var source = Path.Combine(folder, name);
                    var detached = Path.Combine(folder, ".hosty-legacy-" + name);
                    if (RemuxIndexIdentity.Read(source) is null && RemuxIndexIdentity.Read(detached) is null) continue;
                    var diagnostics = SafeDirectory(cache, "diagnostics", cacheRoot);
                    var archive = SafeDirectory(diagnostics, "legacy", cacheRoot);
                    AdoptOne(source, detached, Path.Combine(archive, label + "-" + name), sourceDirectory, cacheRoot, checkpoint);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    logger.LogWarning("Historical {Stream} in {Location} is busy or conflicts with its archive. Preserving its files.", name, label);
                }
            }
        }
    }

    private static string SafeDirectory(string parent, string name, RemuxIndexIdentity root)
    {
        var directory = Path.Combine(parent, name);
        Directory.CreateDirectory(directory);
        if (RemuxIndexIdentity.Read(directory) is not { Directory: true } info || !info.SameFileSystem(root)) throw Conflict();
        Sync(parent);
        return directory;
    }

    private static void AdoptOne(string source, string detached, string archive, RemuxIndexIdentity sourceDir, RemuxIndexIdentity cacheDir, Action<string>? checkpoint)
    {
        var sourcePath = Path.GetDirectoryName(source)!;
        var archivePath = Path.GetDirectoryName(archive)!;
        var receiptPath = archive + ".receipt.json";
        Receipt? receipt = null;
        if (RemuxIndexIdentity.Read(receiptPath) is { SingleFile: true, Length: > 0 and < 4096 } info && info.SameFileSystem(cacheDir))
            receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receiptPath)) ?? throw Conflict();
        if (receipt is null && !Absent(receiptPath)) throw Conflict();
        if (receipt is null)
        {
            if (!Absent(detached) || !Absent(archive) || RemuxIndexIdentity.Read(source) is not { SingleFile: true } version || !sourceDir.SameFileSystem(version)) throw Conflict();
            using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
            if (RemuxIndexIdentity.Read(source) != version) throw Conflict();
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (RemuxIndexIdentity.Read(source) != version) throw Conflict();
            receipt = new(version, hash, Guid.NewGuid());
            AtomicWrite(receiptPath, output => JsonSerializer.Serialize(output, receipt));
            checkpoint?.Invoke("receipt");
        }
        if (!receipt.Source.SingleFile || !sourceDir.SameFileSystem(receipt.Source) || receipt.Transfer == Guid.Empty) throw Conflict();

        if (Absent(archive))
        {
            if (RemuxIndexIdentity.Read(source) != receipt.Source) throw Conflict();
            var part = archive + "." + receipt.Transfer.ToString("N") + ".part";
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
            var existing = RemuxIndexIdentity.Read(part);
            if (existing is null && !Absent(part) || existing is { } previous && (!previous.SingleFile || !cacheDir.SameFileSystem(previous))) throw Conflict();
            var options = new FileStreamOptions { Mode = existing is null ? FileMode.CreateNew : FileMode.Open, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (existing is null && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(part, options))
            {
                // A killed cross-volume copy can have one partial staging file. Reuse only its exact source prefix.
                var left = new byte[65536];
                var right = new byte[left.Length];
                while (output.Position < output.Length)
                {
                    var count = (int)Math.Min(left.Length, output.Length - output.Position);
                    output.ReadExactly(right, 0, count);
                    input.ReadExactly(left, 0, count);
                    if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) throw Conflict();
                }
                input.CopyTo(output);
                output.Position = 0;
                if (Convert.ToHexStringLower(SHA256.HashData(output)) != receipt.Hash || RemuxIndexIdentity.Read(source) != receipt.Source) throw Conflict();
                output.Flush(flushToDisk: true);
            }
            File.Move(part, archive);
            Sync(archivePath);
        }
        if (RemuxIndexIdentity.Read(archive) is not { SingleFile: true } archived || !archived.SameFileSystem(cacheDir) ||
            archived.Length != receipt.Source.Length) throw Conflict();
        using var history = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(SHA256.HashData(history)) != receipt.Hash || RemuxIndexIdentity.Read(archive) != archived) throw Conflict();
        if (Absent(detached))
        {
            if (RemuxIndexIdentity.Read(source) != receipt.Source) throw Conflict();
            File.Move(source, detached);
            Sync(sourcePath);
            checkpoint?.Invoke("detached");
        }
        if (RemuxIndexIdentity.Read(detached) is not { SingleFile: true } actual || !receipt.Source.MatchesRename(actual)) throw Conflict();
        using var old = new FileStream(detached, FileMode.Open, FileAccess.Read, OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);
        if (Convert.ToHexStringLower(SHA256.HashData(old)) != receipt.Hash || RemuxIndexIdentity.Read(detached) != actual) throw Conflict();
        File.Delete(detached);
        Sync(sourcePath);
    }

    private static void AtomicWrite(string destination, Action<FileStream> write)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options)) { write(stream); stream.Flush(flushToDisk: true); }
            File.Move(temporary, destination);
            Sync(Path.GetDirectoryName(destination)!);
        }
        finally { File.Delete(temporary); }
    }

    private static bool Absent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static IOException Conflict() => new("Unverified historical log or archive.");
    private static void Sync(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        using var handle = new SafeFileHandle((IntPtr)Open(directory, 0), ownsHandle: true);
        if (handle.IsInvalid || Fsync((int)handle.DangerousGetHandle()) != 0) throw new IOException("Could not flush the diagnostic directory.");
    }
    [DllImport("libc", EntryPoint = "open")] private static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync")] private static extern int Fsync(int fd);
}
