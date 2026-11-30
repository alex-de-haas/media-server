using System.Text;
using MediaServer.Api.Hosty;

namespace MediaServer.Api.Diagnostics;

/// <summary>One active file and its preceding generation for a single app-owned diagnostic stream.</summary>
internal sealed class RotatingDiagnosticLog(string path, int maximumBytes = 4 * 1024 * 1024) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    internal static string DirectoryFor(HostyOptions options) => Path.Combine(options.AppCacheDir, "diagnostics");

    public async Task AppendAsync(string line, CancellationToken cancellationToken)
    {
        var terminated = line + Environment.NewLine;
        if (Utf8.GetByteCount(terminated) > maximumBytes)
            terminated = "[Oversized diagnostic record omitted]" + Environment.NewLine;
        var bytes = Utf8.GetBytes(terminated);
        if (bytes.Length > maximumBytes) return;

        await gate.WaitAsync(cancellationToken);
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var current = new FileInfo(path);
            var previous = new FileInfo(path + ".1");
            if (directory.LinkTarget is not null || current.LinkTarget is not null || previous.LinkTarget is not null)
                throw new IOException("Diagnostic logs require ordinary files in their app-owned directory.");
            directory.Create();
            if (current.Exists && current.Length > maximumBytes - bytes.Length)
                File.Move(current.FullName, previous.FullName, overwrite: true);

            var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write,
                Share = FileShare.Read, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var stream = new FileStream(path, options);
            await stream.WriteAsync(bytes, cancellationToken);
        }
        finally { gate.Release(); }
    }

    public void Dispose() => gate.Dispose();
}
