using System.Runtime.InteropServices;

// Steam's client leaves two 25 MB u<uid>-Shm_* segments in /dev/shm on every run, even after a clean
// `-shutdown`. A client that runs all day never notices, but one started and stopped for each game fills
// /dev/shm until the user's tmpfs quota is reached, and from then on every client start dies of SIGBUS.
public class ClientSharedMemory
{
    // Tests point this at a scratch directory, so they never touch the real segments
    internal static string DefaultDirectory = "/dev/shm";

    readonly string directory;
    readonly string procDirectory;
    readonly string prefix;

    public ClientSharedMemory(string? directory = null, string procDirectory = "/proc")
    {
        this.directory = directory ?? DefaultDirectory;
        this.procDirectory = procDirectory;
        prefix = $"u{getuid()}-Shm_";
    }

    // Removes this user's client segments that no live process has open or mapped, and returns how many.
    // A segment is matched by device and inode, so a process in another mount namespace, such as a game in
    // Steam's container, still holds its segments.
    public int RemoveOrphans()
    {
        // Listed before the scan: a segment made after it is not a candidate, one made before it is open
        // or mapped by its maker by the time the scan reads that process.
        var uid = getuid();
        var candidates = new List<(string Path, FileId Id, long Size)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                if (Stat(path, follow: false) is { } stat && stat.Uid == uid) candidates.Add((path, stat.Id, stat.Size));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (candidates.Count == 0) return 0;

        var held = HeldFiles();
        int removed = 0;
        long bytes = 0;
        foreach (var (path, id, size) in candidates)
        {
            if (held.Contains(id)) continue;
            try
            {
                File.Delete(path);
                removed++;
                bytes += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        if (removed > 0)
            Console.WriteLine($"Removed {removed} Steam client shared memory segments ({bytes / (1024 * 1024)} MB) no process holds");
        return removed;
    }

    // Files every process we can read has mapped or open. Another user's processes are unreadable, but
    // Steam, its web helper and its games all run as the user whose segments these are.
    HashSet<FileId> HeldFiles()
    {
        var held = new HashSet<FileId>();
        IEnumerable<string> processes;
        try
        {
            processes = Directory.EnumerateDirectories(procDirectory).Where(d => int.TryParse(Path.GetFileName(d), out _)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return held;
        }

        foreach (var process in processes)
        {
            try
            {
                foreach (var line in File.ReadLines(Path.Join(process, "maps")))
                {
                    if (MappedFile(line) is { } id) held.Add(id);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Join(process, "fd")))
                {
                    if (Stat(fd, follow: true) is { } stat) held.Add(stat.Id);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        return held;
    }

    // A line of /proc/<pid>/maps: address, permissions, offset, device as hex major:minor, inode, path
    internal static FileId? MappedFile(string line)
    {
        var fields = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5) return null;
        var device = fields[3].Split(':');
        if (device.Length != 2 ||
            !uint.TryParse(device[0], System.Globalization.NumberStyles.HexNumber, null, out var major) ||
            !uint.TryParse(device[1], System.Globalization.NumberStyles.HexNumber, null, out var minor) ||
            !ulong.TryParse(fields[4], out var inode) || inode == 0)
            return null;
        return new FileId(major, minor, inode);
    }

    internal readonly record struct FileId(uint Major, uint Minor, ulong Inode);

    internal readonly record struct FileStat(FileId Id, uint Uid, long Size);

    const int AT_FDCWD = -100;
    const int AT_SYMLINK_NOFOLLOW = 0x100;
    const uint STATX_UID = 0x8;
    const uint STATX_INO = 0x100;
    const uint STATX_SIZE = 0x200;

    // statx's buffer has the same layout on every architecture, unlike stat's
    internal static FileStat? Stat(string path, bool follow)
    {
        var buffer = new byte[256];
        if (statx(AT_FDCWD, path, follow ? 0 : AT_SYMLINK_NOFOLLOW, STATX_UID | STATX_INO | STATX_SIZE, buffer) != 0) return null;
        var uid = BitConverter.ToUInt32(buffer, 20);
        var inode = BitConverter.ToUInt64(buffer, 32);
        var size = BitConverter.ToInt64(buffer, 40);
        var major = BitConverter.ToUInt32(buffer, 136);
        var minor = BitConverter.ToUInt32(buffer, 140);
        return new FileStat(new FileId(major, minor, inode), uid, size);
    }

    [DllImport("libc", SetLastError = true)]
    static extern int statx(int dirfd, string pathname, int flags, uint mask, [Out] byte[] statxbuf);

    internal static uint UserId() => getuid();

    [DllImport("libc")]
    static extern uint getuid();
}
