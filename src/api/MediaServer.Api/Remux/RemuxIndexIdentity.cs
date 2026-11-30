using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MediaServer.Api.Remux;

// These are the filesystem's own identity and write/version stamps, so review does not
// read every sample table. Linux mount IDs also distinguish same-device bind mounts.
internal readonly record struct RemuxIndexIdentity(
    ulong Device, ulong Mount, ulong Inode, uint Kind, uint Links, long Length,
    long Modified, long ModifiedNs, long Changed, long ChangedNs, ulong InodeHigh = 0)
{
    internal bool Directory => Kind == 0x4000;
    internal bool SingleFile => Kind == 0x8000 && Links == 1;
    internal bool OwnedFile => SingleFile && Length > 0;
    internal bool SameFileSystem(RemuxIndexIdentity other) => Device == other.Device && Mount == other.Mount;
    internal bool SameObject(RemuxIndexIdentity other) => SameFileSystem(other)
        && Inode == other.Inode && InodeHigh == other.InodeHigh && Kind == other.Kind;
    internal bool MatchesRename(RemuxIndexIdentity other) => SameObject(other) && Links == other.Links
        && Length == other.Length && Modified == other.Modified && ModifiedNs == other.ModifiedNs;

    internal static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    internal static RemuxIndexIdentity? Read(string path)
    {
        if (!OperatingSystem.IsWindows()) return ReadAt(OperatingSystem.IsMacOS() ? -2 : -100, path);
        using var handle = OpenWindows(path, 0x80, 7);
        return ReadWindows(handle, path);
    }

    internal static bool HasIndexHeader(string path, RemuxIndexIdentity expected)
    {
        if (OperatingSystem.IsWindows())
        {
            using var native = OpenWindows(path, 0x81, 1);
            if (ReadWindows(native, path) != expected) return false;
            using var stream = new FileStream(native, FileAccess.Read);
            return HasValidStamp(stream) && ReadWindows(native, path) == expected;
        }

        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var flags = OperatingSystem.IsMacOS() ? 0x100 | 0x1000000 | 4
            : (arm ? 0x8000 : 0x20000) | 0x80000 | 0x800;
        using var handle = new SafeFileHandle((IntPtr)Open(path, flags), ownsHandle: true);
        if (handle.IsInvalid || ReadAt((int)handle.DangerousGetHandle(), "") != expected) return false;
        using var file = new FileStream(handle, FileAccess.Read);
        return HasValidStamp(file) && ReadAt((int)handle.DangerousGetHandle(), "") == expected;
    }

    private static bool HasValidStamp(Stream file)
    {
        try
        {
            // The stamp plus the fixed timing fields and track count precede sample data.
            return file.Length > 42 && RemuxIndexFormat.ReadStamp(file) is { SourceLength: > 0 };
        }
        catch (Exception error) when (error is IOException or ArgumentOutOfRangeException) { return false; }
    }

    private static RemuxIndexIdentity? ReadAt(int fd, string name)
    {
        if (OperatingSystem.IsLinux())
        {
            const uint required = 0x13c5; // TYPE | NLINK | MTIME | CTIME | INO | SIZE | MNT_ID
            try
            {
                if (Statx(fd, name, 0x100 | (name.Length == 0 ? 0x1000 : 0), required, out var s) != 0
                    || (s.Mask & required) != required || s.Size < 0) return null;
                return new(((ulong)s.DeviceMajor << 32) | s.DeviceMinor, s.InodeMount, s.Inode, (uint)(s.Mode & 0xf000),
                    s.Links, s.Size, s.Modified, s.ModifiedNs, s.Changed, s.ChangedNs);
            }
            catch (EntryPointNotFoundException) { return null; }
        }
        if (!OperatingSystem.IsMacOS()) return null;
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        DarwinStat d;
        var status = name.Length == 0 ? x64 ? FStat64(fd, out d) : FStat(fd, out d)
            : x64 ? LStat64(name, out d) : LStat(name, out d);
        return status == 0 && d.Size >= 0
            ? new((uint)d.Device, 0, d.Inode, (uint)(d.Mode & 0xf000), d.Links, d.Size,
                d.Modified, d.ModifiedNs, d.Changed, d.ChangedNs) : null;
    }

    private static SafeFileHandle OpenWindows(string path, uint access, uint share)
        => CreateFileW(Path.GetFullPath(path), access, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);

    private static RemuxIndexIdentity? ReadWindows(SafeFileHandle handle, string path)
    {
        if (handle.IsInvalid || !WindowsAttributes(handle, 9, out var attributes, 8) || (attributes.Flags & 0x400) != 0
            || !WindowsIdentity(handle, 18, out var identity, 24) || !WindowsStandard(handle, 1, out var standard, 24)
            || !WindowsBasic(handle, 0, out var basic, 40) || standard.Length < 0) return null;
        var actual = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0);
        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (length == 0 || length >= actual.Capacity ||
            !string.Equals(Path.TrimEndingDirectorySeparator(actual.ToString()), @"\\?\" + expected, StringComparison.OrdinalIgnoreCase))
            return null;
        return new(identity.Volume, 0, identity.IdLow, standard.Directory == 0 ? 0x8000u : 0x4000u, standard.Links,
            standard.Length, basic.Modified, 0, basic.Changed, 0, identity.IdHigh);
    }

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    private struct FileAttributesInfo
    {
        [FieldOffset(0)] internal uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileIdentityInfo
    {
        [FieldOffset(0)] internal ulong Volume;
        [FieldOffset(8)] internal ulong IdLow;
        [FieldOffset(16)] internal ulong IdHigh;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileStandardInfo
    {
        [FieldOffset(8)] internal long Length;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(21)] internal byte Directory;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct FileBasicInfo
    {
        [FieldOffset(16)] internal long Modified;
        [FieldOffset(24)] internal long Changed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsAttributes(SafeFileHandle handle, int kind, out FileAttributesInfo output, uint length);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsIdentity(SafeFileHandle handle, int kind, out FileIdentityInfo output, uint length);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsStandard(SafeFileHandle handle, int kind, out FileStandardInfo output, uint length);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsBasic(SafeFileHandle handle, int kind, out FileBasicInfo output, uint length);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal long Size;
        [FieldOffset(96)] internal long Changed;
        [FieldOffset(104)] internal uint ChangedNs;
        [FieldOffset(112)] internal long Modified;
        [FieldOffset(120)] internal uint ModifiedNs;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong InodeMount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] internal int Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(6)] internal ushort Links;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(48)] internal long Modified;
        [FieldOffset(56)] internal long ModifiedNs;
        [FieldOffset(64)] internal long Changed;
        [FieldOffset(72)] internal long ChangedNs;
        [FieldOffset(96)] internal long Size;
    }

    [DllImport("libc", EntryPoint = "statx")] private static extern int Statx(int fd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStatx stat);
    [DllImport("libc", EntryPoint = "open")] private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat")] private static extern int LStat(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64")] private static extern int LStat64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat")] private static extern int FStat(int fd, out DarwinStat stat);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat$INODE64")] private static extern int FStat64(int fd, out DarwinStat stat);
}
