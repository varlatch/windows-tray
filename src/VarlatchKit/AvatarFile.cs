using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace VarlatchKit;

/// <summary>
/// The avatar load check (ADR-0073 Amendment 2): just before loading, the
/// path is checked again without following links: its file name is exactly
/// <c>Google Profile Picture.png</c> or Edge's
/// <c>Edge Profile Picture.png</c>, and it is a regular file (not a
/// symbolic link, junction or other reparse point) of at most 1 MiB. The
/// bytes are read into memory only; neither they nor the path go to a log,
/// a temporary file or a disk cache, including in an error.
/// </summary>
public static partial class AvatarFile
{
    public const string Name = "Google Profile Picture.png";
    private const string EdgeName = "Edge Profile Picture.png";
    public const int MaxBytes = 1 << 20;

    /// <summary>
    /// A path worth keeping from <c>list --json</c>: absolute on a local
    /// drive (never a UNC or device path, which could reach the network),
    /// ending in the picture's name, with no control characters and no
    /// alternate data stream.
    /// </summary>
    public static string? PlausiblePath(string path)
    {
        if (path.Length == 0 || path.Length > 4096 || path.Any(char.IsControl)) return null;
        if (OperatingSystem.IsWindows())
        {
            if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return null;
            if (path.IndexOf(':', 2) >= 0 || path.Contains('/')) return null;
        }
        else if (!path.StartsWith('/'))
        {
            return null;
        }
        return Path.GetFileName(path) is Name or EdgeName ? path : null;
    }

    /// <summary>The picture's bytes, or null when the check fails or it cannot be read.</summary>
    public static byte[]? Load(string path)
    {
        if (PlausiblePath(path) is null) return null;
        try
        {
            // FileInfo reads the entry itself, not what a link points to.
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null) return null;
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0) return null;
            if (info.Length <= 0 || info.Length > MaxBytes) return null;
            using var handle = OpenWithoutFollowing(path);
            if (handle is null || handle.IsInvalid) return null;
            // Checked again on the open file: one swapped after the first
            // check is not read.
            if (OperatingSystem.IsWindows() && !RegularFileOnWindows(handle)) return null;
            var length = RandomAccess.GetLength(handle);
            if (length <= 0 || length > MaxBytes) return null;
            var buffer = new byte[MaxBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var n = RandomAccess.Read(handle, buffer.AsSpan(total), total);
                if (n == 0) break;
                total += n;
            }
            return total == 0 || total > MaxBytes ? null : buffer[..total];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or System.Security.SecurityException)
        {
            // Nothing about it is reported: the letter shows instead.
            return null;
        }
    }

    /// <summary>
    /// Opens for reading. On Windows, a reparse point is opened as itself
    /// (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>), so the check on the handle
    /// sees it and refuses it, rather than reading what it points to.
    /// </summary>
    private static SafeFileHandle? OpenWithoutFollowing(string path)
    {
        if (!OperatingSystem.IsWindows())
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var handle = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, IntPtr.Zero, OPEN_EXISTING,
                                 FILE_FLAG_OPEN_REPARSE_POINT | FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    private static bool RegularFileOnWindows(SafeFileHandle handle)
    {
        if (GetFileType(handle) != FILE_TYPE_DISK) return false;
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        const uint refused = (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device);
        return (info.FileAttributes & refused) == 0;
    }

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_TYPE_DISK = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition,
                                                      uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION info);
}

/// <summary>
/// The profiles hidden from the picker's full list: a display preference of
/// this app only, kept as installation and directory pairs (never a path)
/// in <c>hidden-profiles.json</c> in its state directory. The CLI's settings
/// are not touched.
/// </summary>
public sealed record HiddenProfiles
{
    public IReadOnlySet<ProfilePair> Pairs { get; }

    public HiddenProfiles(IEnumerable<ProfilePair>? pairs = null)
    {
        Pairs = (pairs ?? []).Where(p => BrowserNames.IsInstall(p.Install) && BrowserNames.IsDirectory(p.Directory)).ToHashSet();
    }

    public bool Equals(HiddenProfiles? other) => other is not null && Pairs.SetEquals(other.Pairs);

    public override int GetHashCode() => Pairs.Count;

    public HiddenProfiles Hide(ProfilePair pair) => new(Pairs.Append(pair));

    public HiddenProfiles Unhide(ProfilePair pair) => new(Pairs.Where(p => p != pair));

    /// <summary>
    /// Drops the pairs whose profile is gone, only after a <c>list</c> that
    /// succeeded: when it has that installation with a non-empty profile
    /// list that does not contain the directory. A missing installation or
    /// an empty profile list changes nothing.
    /// </summary>
    public HiddenProfiles Prune(IReadOnlyList<BrowserInstallation> list) =>
        new(Pairs.Where(pair => !list.Any(i => i.Install == pair.Install && i.Profiles.Count > 0
                                               && i.Profiles.All(p => p.Directory != pair.Directory))));

    private sealed record Entry(
        [property: JsonPropertyName("install")] string? Install,
        [property: JsonPropertyName("directory")] string? Directory);

    /// <summary>The pairs in the file; an entry of another shape is left out, an unreadable file is none.</summary>
    public static HiddenProfiles Load(string path)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind != JsonValueKind.Array) return new HiddenProfiles();
            var pairs = new List<ProfilePair>();
            foreach (var e in json.RootElement.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("install", out var i) && i.ValueKind == JsonValueKind.String
                    && e.TryGetProperty("directory", out var d) && d.ValueKind == JsonValueKind.String)
                {
                    pairs.Add(new ProfilePair(i.GetString()!, d.GetString()!));
                }
            }
            return new HiddenProfiles(pairs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new HiddenProfiles();
        }
    }

    public void Save(string path)
    {
        var list = Pairs.OrderBy(p => p.Install, StringComparer.Ordinal).ThenBy(p => p.Directory, StringComparer.Ordinal)
                        .Select(p => new Entry(p.Install, p.Directory)).ToList();
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(list) + "\n");
    }
}
